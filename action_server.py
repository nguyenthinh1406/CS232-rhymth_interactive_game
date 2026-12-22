"""
Action Server (MediaPipe Pose) - gửi dữ liệu sang Unity mỗi frame qua UDP (JSON):
  1. kpts   : 12 khớp 3D (mét, gốc ở hông) để PoseRetargeter dựng dáng người.
  2. pos_x/pos_z : VỊ TRÍ TUYỆT ĐỐI của người chơi so với camera (mét, ước lượng từ vị trí + kích thước vai
     trên ảnh). Unity tự căn mốc rồi đặt nhân vật theo độ lệch so với mốc -> không bị trôi.
     (move_dx/move_dz: độ dịch từng frame, giữ lại cho chế độ cộng dồn cũ.)
  3. events : jump/punch/kick - sự kiện rời rạc (bắn 1 lần, có cooldown).
  4. crouch : trạng thái liên tục (đang cúi hay không).

Giao thức gói tin GIỮ NGUYÊN so với bản cũ nên không cần sửa phía Unity.

Điểm khác so với bản cũ (xem thêm báo cáo tối ưu):
  - Camera đọc ở thread riêng, luôn lấy frame MỚI NHẤT -> giảm độ trễ (quan trọng với game nhịp điệu).
  - Nhận diện cúi / đấm / đá dùng hình học đúng hơn (xem EventClassifier).
  - Nhận diện nhảy dựa trên THỜI GIAN (không phụ thuộc FPS) và không bắt nhầm lúc đứng dậy sau khi cúi.
  - Timestamp gửi cho MediaPipe luôn tăng nghiêm ngặt; reset bộ theo dõi khi mất người.

QUAN TRỌNG: MediaPipe chưa hỗ trợ Python 3.13. Chạy trong venv Python 3.11/3.12.

Cài đặt:
    pip install -r requirements.txt

Chạy:
    python action_server.py --cam 0 --host 127.0.0.1 --port 5065 --variant full
    python action_server.py --show        # hiện cửa sổ debug + các chỉ số cúi/đấm/đá để chỉnh ngưỡng
"""

import argparse
import json
import math
import os
import socket
import sys
import threading
import time
import urllib.request
from collections import deque

import cv2
import mediapipe as mp
from mediapipe.tasks import python as mp_python
from mediapipe.tasks.python import vision as mp_vision

# Ép UTF-8 cho stdout/stderr trên Windows (tránh lỗi in tiếng Việt khi chạy trực tiếp hoặc qua pipe)
for _s in (sys.stdout, sys.stderr):
    try:
        _s.reconfigure(encoding="utf-8")
    except Exception:
        pass

MODEL_URLS = {
    "lite": "https://storage.googleapis.com/mediapipe-models/pose_landmarker/pose_landmarker_lite/float16/latest/pose_landmarker_lite.task",
    "full": "https://storage.googleapis.com/mediapipe-models/pose_landmarker/pose_landmarker_full/float16/latest/pose_landmarker_full.task",
    "heavy": "https://storage.googleapis.com/mediapipe-models/pose_landmarker/pose_landmarker_heavy/float16/latest/pose_landmarker_heavy.task",
}

# ------- Chỉ số landmark của MediaPipe Pose (33 điểm) -------
L_SHOULDER, R_SHOULDER = 11, 12
L_ELBOW, R_ELBOW = 13, 14
L_WRIST, R_WRIST = 15, 16
L_HIP, R_HIP = 23, 24
L_KNEE, R_KNEE = 25, 26
L_ANKLE, R_ANKLE = 27, 28

# Thứ tự 12 khớp gửi sang Unity để dựng dáng người (PHẢI khớp PoseRetargeter.cs)
RETARGET_ORDER = [
    L_SHOULDER, R_SHOULDER, L_ELBOW, R_ELBOW, L_WRIST, R_WRIST,
    L_HIP, R_HIP, L_KNEE, R_KNEE, L_ANKLE, R_ANKLE,
]

ASSUMED_SHOULDER_WIDTH_M = 0.40  # bề rộng vai trung bình 1 người trưởng thành, dùng để quy đổi mét
ASSUMED_FOCAL_NORM = 0.85        # tiêu cự chuẩn hoá fx/W cho webcam phổ thông (~60° HFOV: 1/(2*tan(30°)) ≈ 0.866)
POSE_LOST_RESET_S = 0.3          # mất người quá lâu thì reset bộ theo dõi (tránh nhảy vọt khi bắt lại)


def stage(msg):
    """Báo tiến trình cho Unity (ActionServerLauncher hiển thị dòng [STAGE] trên màn hình)."""
    print(f"[STAGE] {msg}", flush=True)


def fail(msg, code=3):
    """Báo lỗi cho Unity (dòng [ERROR] được hiển thị cho người chơi) rồi thoát."""
    print(f"[ERROR] {msg}", file=sys.stderr, flush=True)
    return code


def _model_dirs():
    """Các thư mục có thể chứa file model .task: cạnh script (chạy python thường), trong gói exe
    (PyInstaller: sys._MEIPASS và thư mục chứa exe), và thư mục dữ liệu của game (tải về lần đầu)."""
    dirs = [os.path.dirname(os.path.abspath(__file__))]
    if getattr(sys, "frozen", False):
        dirs += [getattr(sys, "_MEIPASS", ""), os.path.dirname(sys.executable)]
    data_dir = os.environ.get("CRG_DATA_DIR")
    if data_dir:
        dirs.append(data_dir)
    return [d for d in dirs if d]


def ensure_model(variant):
    name = f"pose_landmarker_{variant}.task"
    for d in _model_dirs():
        path = os.path.join(d, name)
        if os.path.exists(path):
            return path
    # Chưa có: tải về thư mục ghi được (thư mục dữ liệu của game nếu có, không thì cạnh script)
    target_dir = os.environ.get("CRG_DATA_DIR") or os.path.dirname(os.path.abspath(__file__))
    os.makedirs(target_dir, exist_ok=True)
    path = os.path.join(target_dir, name)
    stage(f"Tải mô hình MediaPipe Pose ({variant}) lần đầu...")
    tmp = path + ".part"  # tải ra file tạm rồi đổi tên: ngắt giữa chừng không để lại model hỏng
    try:
        with urllib.request.urlopen(MODEL_URLS[variant], timeout=30) as resp, open(tmp, "wb") as out:
            while True:
                chunk = resp.read(65536)
                if not chunk:
                    break
                out.write(chunk)
        os.replace(tmp, path)
    except Exception:
        if os.path.exists(tmp):
            try:
                os.remove(tmp)
            except OSError:
                pass
        raise
    print("Tải xong.", flush=True)
    return path


class OneEuroFilter:
    """Lọc rung thời gian thực: đứng yên thì mượt, chuyển động nhanh thì không bị trễ."""

    def __init__(self, mincutoff=1.0, beta=0.4, dcutoff=1.0):
        self.mincutoff, self.beta, self.dcutoff = mincutoff, beta, dcutoff
        self.reset()

    def reset(self):
        self.x_prev, self.dx_prev, self.t_prev = None, 0.0, None

    @staticmethod
    def _alpha(cutoff, dt):
        tau = 1.0 / (2 * math.pi * cutoff)
        return 1.0 / (1.0 + tau / dt)

    def __call__(self, x, t):
        if self.t_prev is None:
            self.t_prev, self.x_prev = t, x
            return x
        dt = max(t - self.t_prev, 1e-3)
        dx = (x - self.x_prev) / dt
        a_d = self._alpha(self.dcutoff, dt)
        dx_hat = a_d * dx + (1 - a_d) * self.dx_prev
        cutoff = self.mincutoff + self.beta * abs(dx_hat)
        a = self._alpha(cutoff, dt)
        x_hat = a * x + (1 - a) * self.x_prev
        self.x_prev, self.dx_prev, self.t_prev = x_hat, dx_hat, t
        return x_hat


class FrameGrabber(threading.Thread):
    """
    Đọc camera liên tục ở thread riêng và chỉ giữ frame MỚI NHẤT.
    Bản cũ đọc + suy luận trong cùng vòng lặp: khi suy luận chậm hơn camera, frame bị xếp hàng
    trong buffer của driver nên hình người chơi thấy luôn trễ hơn thực tế (hại nhất với game nhịp điệu).
    """

    def __init__(self, cap, max_failures=60):
        super().__init__(daemon=True)
        self.cap = cap
        self.max_failures = max_failures
        self.alive = True
        self._cond = threading.Condition()
        self._frame, self._t, self._seq = None, 0.0, 0

    def run(self):
        failures = 0
        while self.alive:
            ok, frame = self.cap.read()
            if not ok:
                failures += 1
                if failures > self.max_failures:
                    break
                time.sleep(0.01)
                continue
            failures = 0
            t = time.monotonic()
            with self._cond:
                self._frame, self._t, self._seq = frame, t, self._seq + 1
                self._cond.notify_all()
        with self._cond:
            self.alive = False
            self._cond.notify_all()

    def latest(self, last_seq, timeout=1.0):
        """Chờ frame mới hơn last_seq. Trả về (frame, thời_điểm_chụp, seq); frame None nếu hết hạn/camera chết."""
        with self._cond:
            self._cond.wait_for(lambda: self._seq != last_seq or not self.alive, timeout)
            if self._seq == last_seq:
                return None, 0.0, last_seq
            return self._frame, self._t, self._seq

    def stop(self):
        with self._cond:
            self.alive = False
            self._cond.notify_all()


class MotionTracker:
    """
    Suy ra độ dịch chuyển thực (mét) của cơ thể trong frame này từ toạ độ ẢNH:
    - Trái/phải: độ thay đổi vị trí ngang của tâm vai.
    - Tiến/lùi : độ thay đổi "kích thước biểu kiến" của vai (vai to ra = lại gần camera).
    Đây là ước lượng gần đúng, đủ dùng để nhân vật đi theo đúng nhịp bước của người chơi.
    """

    def __init__(self, scale=1.0, deadzone=0.0015, max_step=0.06):
        self.scale = scale
        self.deadzone = deadzone
        self.max_step = max_step
        self.reset()

    def reset(self):
        self.prev_center_x = None
        self.prev_width = None

    @staticmethod
    def absolute(center_x_norm, shoulder_width_norm):
        """Vị trí tuyệt đối ước lượng (mét) so với trục camera: x ngang (dương = bên phải ảnh),
        z = khoảng cách tới camera (lớn = xa; có nhân tiêu cự chuẩn hoá để đúng thang mét)."""
        w = max(shoulder_width_norm, 0.05)
        return (center_x_norm - 0.5) * ASSUMED_SHOULDER_WIDTH_M / w, ASSUMED_FOCAL_NORM * ASSUMED_SHOULDER_WIDTH_M / w

    def update(self, center_x_norm, shoulder_width_norm):
        shoulder_width_norm = max(shoulder_width_norm, 0.05)
        scale_x = ASSUMED_SHOULDER_WIDTH_M / shoulder_width_norm

        dx_m, dz_m = 0.0, 0.0
        if self.prev_center_x is not None:
            dx_m = (center_x_norm - self.prev_center_x) * scale_x
            inv_now = 1.0 / shoulder_width_norm
            inv_prev = 1.0 / max(self.prev_width, 0.05)
            dz_m = -ASSUMED_FOCAL_NORM * ASSUMED_SHOULDER_WIDTH_M * (inv_now - inv_prev)

        self.prev_center_x = center_x_norm
        self.prev_width = shoulder_width_norm

        # Vùng chết: bỏ qua rung nhiễu cực nhỏ khi đứng yên để không trôi dần
        if abs(dx_m) < self.deadzone:
            dx_m = 0.0
        if abs(dz_m) < self.deadzone:
            dz_m = 0.0

        # Giới hạn mỗi frame để tránh "nhảy vọt" khi mất dấu/bắt lại người
        dx_m = max(-self.max_step, min(self.max_step, dx_m)) * self.scale
        dz_m = max(-self.max_step, min(self.max_step, dz_m)) * self.scale
        return dx_m, dz_m


class EventClassifier:
    """
    Sự kiện rời rạc (bắn 1 lần + cooldown): jump, punch, kick. Crouch là trạng thái liên tục.

    Tất cả chỉ số chuẩn hoá theo chiều dài thân (torso) nên không phụ thuộc người cao/thấp hay đứng xa/gần.
    Toạ độ world của MediaPipe: gốc ở giữa hông, x sang phải, y HƯỚNG XUỐNG, z âm = gần camera hơn.

    Lưu ý hình học (lý do viết lại so với bản cũ): xương có chiều dài gần như KHÔNG đổi, nên đo
    khoảng cách 3D giữa 2 khớp của cùng 1 chi (đùi: hông-gối, tay: vai-cổ tay) gần như là hằng số dù
    chi đó co hay duỗi -> không phân biệt được cúi/đứng hay đấm/thả tay. Phải đo HƯỚNG của chi:
      - Cúi : khoảng cách DỌC (y) giữa hông và gối thu nhỏ lại khi gập gối.
      - Đấm : cổ tay vươn về phía camera (độ chênh z so với vai) và ngang tầm vai.
      - Đá  : một mắt cá chân nhấc cao hơn mắt cá còn lại.
    """

    def __init__(self, cooldown=0.35,
                 crouch_enter=0.55, crouch_exit=0.65,
                 punch_forward=0.75, punch_rearm=0.45, punch_height=0.70,
                 kick_lift=0.60, kick_rearm=0.30,
                 jump_speed=2.2, jump_window=0.25):
        self.cooldown = cooldown
        self.crouch_enter, self.crouch_exit = crouch_enter, crouch_exit
        self.punch_forward, self.punch_rearm, self.punch_height = punch_forward, punch_rearm, punch_height
        self.kick_lift, self.kick_rearm = kick_lift, kick_rearm
        self.jump_speed, self.jump_window = jump_speed, jump_window
        self.metrics = {}
        self.reset()

    def reset(self):
        self.last_time = {"jump": -999.0, "punch": -999.0, "kick": -999.0}
        self._hip_hist = deque()          # (thời_điểm, y_hông_ảnh)
        self._crouching = False
        self._last_crouch_t = -999.0
        self._armed = {"L_punch": True, "R_punch": True, "L_kick": True, "R_kick": True}
        # Mốc vai & thân khi đứng thẳng (toạ độ ảnh) dùng dự phòng nhận diện cúi khi đầu gối khuất khỏi webcam
        self._stand_shoulder_y = None
        self._stand_torso_img = None
        # Bộ lọc nhanh cho các chỉ số hình học: triệt nhiễu 1 frame (nhất là trục Z) nhưng gần như không trễ
        self._crouch_f = OneEuroFilter(mincutoff=2.5, beta=3.0)
        self._shoulder_drop_f = OneEuroFilter(mincutoff=2.5, beta=3.0)
        self._punch_f = {"L": OneEuroFilter(mincutoff=2.5, beta=3.0), "R": OneEuroFilter(mincutoff=2.5, beta=3.0)}
        self._kick_f = {"L": OneEuroFilter(mincutoff=2.5, beta=3.0), "R": OneEuroFilter(mincutoff=2.5, beta=3.0)}

    @staticmethod
    def _dist(a, b):
        return math.sqrt(sum((x - y) ** 2 for x, y in zip(a, b)))

    def update(self, img_lm, world_lm, now):
        events = []
        P = lambda i: (world_lm[i].x, world_lm[i].y, world_lm[i].z)
        V = lambda i: world_lm[i].visibility
        IV = lambda i: getattr(img_lm[i], "visibility", 1.0)
        mid = lambda a, b: tuple((p + q) / 2 for p, q in zip(a, b))

        shoulder_c = mid(P(L_SHOULDER), P(R_SHOULDER))
        hip_c = mid(P(L_HIP), P(R_HIP))
        torso_len = max(self._dist(shoulder_c, hip_c), 1e-3)

        # ---- CROUCH: trạng thái liên tục (có trễ hysteresis để không nhấp nháy) ----
        crouch_ratio = None
        sh_img_vis = min(IV(L_SHOULDER), IV(R_SHOULDER)) > 0.5
        hip_img_vis = min(IV(L_HIP), IV(R_HIP)) > 0.5
        sh_img_y = (img_lm[L_SHOULDER].y + img_lm[R_SHOULDER].y) / 2
        hip_img_y = (img_lm[L_HIP].y + img_lm[R_HIP].y) / 2
        torso_img_cur = max(abs(hip_img_y - sh_img_y), 1e-3)

        if min(V(L_HIP), V(R_HIP), V(L_KNEE), V(R_KNEE)) > 0.5:
            knee_c = mid(P(L_KNEE), P(R_KNEE))
            raw_crouch = (knee_c[1] - hip_c[1]) / torso_len   # đứng ~0.8, gập gối sâu -> về ~0
            crouch_ratio = self._crouch_f(raw_crouch, now)
            if self._crouching:
                self._crouching = crouch_ratio < self.crouch_exit
            else:
                self._crouching = crouch_ratio < self.crouch_enter
            # Học dần mốc vai khi đứng thẳng để dự phòng khi đầu gối khuất khỏi khung hình
            if not self._crouching and crouch_ratio > 0.72 and sh_img_vis and hip_img_vis:
                if self._stand_shoulder_y is None:
                    self._stand_shoulder_y = sh_img_y
                    self._stand_torso_img = torso_img_cur
                else:
                    self._stand_shoulder_y = 0.95 * self._stand_shoulder_y + 0.05 * sh_img_y
                    self._stand_torso_img = 0.95 * self._stand_torso_img + 0.05 * torso_img_cur
        elif sh_img_vis and self._stand_shoulder_y is not None and self._stand_torso_img is not None:
            # Dự phòng khi không thấy rõ đầu gối: đo độ hạ vai theo đơn vị thân người (có trễ hysteresis)
            raw_drop = (sh_img_y - self._stand_shoulder_y) / max(self._stand_torso_img, 1e-3)
            drop = self._shoulder_drop_f(raw_drop, now)
            if self._crouching:
                self._crouching = drop > 0.30
            else:
                self._crouching = drop > 0.45
        elif (self._crouching and min(V(L_HIP), V(R_HIP)) > 0.5
              and (img_lm[L_KNEE].y > 0.88 or img_lm[R_KNEE].y > 0.88)):
            # Chưa có mốc vai mà đang cúi sâu khiến đầu gối tụt sát mép dưới khung hình -> giữ trạng thái cúi
            pass
        else:
            self._crouching = False
        if self._crouching:
            self._last_crouch_t = now

        # ---- PUNCH: cổ tay vươn về phía camera so với vai, ngang tầm vai; phải thu tay về mới đấm tiếp ----
        punch_fwd = {}
        for tag, wrist, shoulder in (("L", L_WRIST, L_SHOULDER), ("R", R_WRIST, R_SHOULDER)):
            if V(wrist) <= 0.5 or V(shoulder) <= 0.5:
                continue
            w, s = P(wrist), P(shoulder)
            fwd = self._punch_f[tag]((s[2] - w[2]) / torso_len, now)
            level = abs(w[1] - s[1]) / torso_len
            punch_fwd[tag] = fwd
            key = f"{tag}_punch"
            if fwd < self.punch_rearm:
                self._armed[key] = True
            elif self._armed[key] and fwd > self.punch_forward and level < self.punch_height:
                # Luôn hạ cờ armed khi đã vươn tay (kể cả lúc đang cooldown) để tay kia không tự nổ đấm ảo sau 0,35s
                self._armed[key] = False
                if (now - self.last_time["punch"]) > self.cooldown:
                    self.last_time["punch"] = now
                    events.append("punch")

        # ---- KICK: một mắt cá nhấc cao hơn mắt cá còn lại ----
        kick_lift = None
        if V(L_ANKLE) > 0.5 and V(R_ANKLE) > 0.5:
            ly, ry = P(L_ANKLE)[1], P(R_ANKLE)[1]
            for tag, raw_lift in (("L", (ry - ly) / torso_len), ("R", (ly - ry) / torso_len)):
                lift = self._kick_f[tag](raw_lift, now)
                kick_lift = lift if kick_lift is None else max(kick_lift, lift)
                key = f"{tag}_kick"
                if lift < self.kick_rearm:
                    self._armed[key] = True
                elif self._armed[key] and lift > self.kick_lift:
                    self._armed[key] = False
                    if (now - self.last_time["kick"]) > self.cooldown:
                        self.last_time["kick"] = now
                        events.append("kick")

        # ---- JUMP: hông (toạ độ ẢNH) dịch lên nhanh, tính theo THỜI GIAN (đơn vị: thân/giây) ----
        jump_speed = 0.0
        if min(IV(L_HIP), IV(R_HIP), IV(L_SHOULDER), IV(R_SHOULDER)) > 0.5:
            hip_y = (img_lm[L_HIP].y + img_lm[R_HIP].y) / 2
            torso_img = max(abs(hip_y - (img_lm[L_SHOULDER].y + img_lm[R_SHOULDER].y) / 2), 1e-3)
            self._hip_hist.append((now, hip_y))
            while self._hip_hist and now - self._hip_hist[0][0] > self.jump_window:
                self._hip_hist.popleft()

            if len(self._hip_hist) >= 3:
                # Lấy vận tốc đi lên lớn nhất so với mọi mốc trước đó >= 80ms trong cửa sổ -> bắt tốt cả khi chùng gối lấy đà
                for t0, y0 in self._hip_hist:
                    dt = now - t0
                    if dt >= 0.08:
                        v = (y0 - hip_y) / torso_img / dt
                        if v > jump_speed:
                            jump_speed = v
        else:
            self._hip_hist.clear()
        # Đứng dậy sau khi cúi cũng làm hông đi lên nhanh -> không tính là nhảy
        recently_crouched = (now - self._last_crouch_t) < 0.5
        if (jump_speed > self.jump_speed and not recently_crouched
                and (now - self.last_time["jump"]) > self.cooldown):
            self.last_time["jump"] = now
            self._hip_hist.clear()
            events.append("jump")

        self.metrics = {
            "crouch": crouch_ratio, "punch": max(punch_fwd.values()) if punch_fwd else None,
            "kick": kick_lift, "jump": jump_speed,
        }
        return events, self._crouching


def open_camera(args):
    backend_map = {"dshow": cv2.CAP_DSHOW, "msmf": cv2.CAP_MSMF, "auto": cv2.CAP_ANY}
    cap = cv2.VideoCapture(args.cam, backend_map[args.backend])
    if not cap.isOpened():
        return None
    if args.mjpg:
        cap.set(cv2.CAP_PROP_FOURCC, cv2.VideoWriter_fourcc(*"MJPG"))  # webcam xuất MJPG thường đạt FPS cao hơn
    if args.width > 0:
        cap.set(cv2.CAP_PROP_FRAME_WIDTH, args.width)
    if args.height > 0:
        cap.set(cv2.CAP_PROP_FRAME_HEIGHT, args.height)
    if args.fps > 0:
        cap.set(cv2.CAP_PROP_FPS, args.fps)
    cap.set(cv2.CAP_PROP_BUFFERSIZE, 1)  # một số driver bỏ qua, nhưng nếu nhận thì giảm độ trễ
    return cap


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--cam", type=int, default=0)
    parser.add_argument("--host", type=str, default="127.0.0.1")
    parser.add_argument("--port", type=int, default=5065)
    parser.add_argument("--variant", type=str, default="full", choices=["lite", "full", "heavy"])
    parser.add_argument("--backend", type=str, default="auto", choices=["auto", "dshow", "msmf"])
    parser.add_argument("--width", type=int, default=640, help="Độ rộng ảnh camera (0 = để mặc định)")
    parser.add_argument("--height", type=int, default=480, help="Độ cao ảnh camera (0 = để mặc định)")
    parser.add_argument("--fps", type=int, default=30, help="FPS camera yêu cầu (0 = để mặc định)")
    parser.add_argument("--mjpg", action="store_true", help="Yêu cầu camera xuất MJPG (thường nhanh hơn ở độ phân giải cao)")
    parser.add_argument("--mincutoff", type=float, default=0.8)
    parser.add_argument("--beta", type=float, default=0.4)
    parser.add_argument(
        "--move-scale", type=float, default=1.0,
        help="Hệ số nhân độ dịch chuyển (>1 = đi nhanh hơn thực tế, <1 = chậm hơn)",
    )
    parser.add_argument("--show", action="store_true", help="Hiện cửa sổ debug xem pose + chỉ số nhận diện")
    parser.add_argument("--parent-pid", type=int, default=0,
                        help="PID của game: game tắt (kể cả bị crash) thì script tự thoát theo")
    args, _unknown = parser.parse_known_args()

    stop_evt = threading.Event()
    if args.parent_pid > 0:
        threading.Thread(target=_watch_parent, args=(args.parent_pid, stop_evt), daemon=True).start()

    stage("Nạp mô hình nhận dạng tư thế")
    try:
        model_path = ensure_model(args.variant)
    except Exception as e:
        return fail(f"Không tải được mô hình nhận dạng tư thế ({type(e).__name__}). Kiểm tra mạng hoặc chép file "
                    f"pose_landmarker_{args.variant}.task vào cạnh chương trình.")
    base_options = mp_python.BaseOptions(model_asset_path=model_path)
    options = mp_vision.PoseLandmarkerOptions(
        base_options=base_options,
        running_mode=mp_vision.RunningMode.VIDEO,
        num_poses=1,
        min_pose_detection_confidence=0.5,
        min_tracking_confidence=0.5,
    )
    landmarker = mp_vision.PoseLandmarker.create_from_options(options)

    stage(f"Mở camera số {args.cam}")
    cap = open_camera(args)
    if cap is None:
        landmarker.close()
        return fail(f"Không mở được camera số {args.cam}. Kiểm tra camera có đang bị ứng dụng khác dùng không, "
                    f"hoặc bấm 'Đổi camera'.")

    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    dest = (args.host, args.port)

    retarget_filters = [OneEuroFilter(args.mincutoff, args.beta) for _ in range(len(RETARGET_ORDER) * 3)]
    center_x_filter = OneEuroFilter(args.mincutoff, args.beta)
    width_filter = OneEuroFilter(args.mincutoff, args.beta)
    tracker = MotionTracker(scale=args.move_scale)
    events_clf = EventClassifier()

    grabber = FrameGrabber(cap)
    grabber.start()

    start_time = time.monotonic()
    print(f"Đang gửi dữ liệu tới {args.host}:{args.port} (model={args.variant}, Ctrl+C để dừng)", flush=True)
    stage("Đang chờ hình đầu tiên từ camera")
    ready_sent = False
    exit_code = 0

    last_seq, last_ts_ms = -1, -1
    last_pose_t = -999.0
    stat_t0, stat_n, stat_infer = time.monotonic(), 0, 0.0

    try:
        while not stop_evt.is_set():
            frame, now, seq = grabber.latest(last_seq, timeout=1.0)
            if frame is None:
                if not grabber.alive:
                    exit_code = fail("Camera liên tục không đọc được hình, dừng nhận dạng.", 4)
                    break
                continue
            last_seq = seq

            rgb = cv2.cvtColor(frame, cv2.COLOR_BGR2RGB)
            mp_image = mp.Image(image_format=mp.ImageFormat.SRGB, data=rgb)
            # MediaPipe yêu cầu timestamp TĂNG NGHIÊM NGẶT, nếu 2 frame rơi vào cùng 1 ms sẽ báo lỗi
            ts_ms = max(int((now - start_time) * 1000), last_ts_ms + 1)
            last_ts_ms = ts_ms
            t_inf = time.monotonic()
            result = landmarker.detect_for_video(mp_image, ts_ms)
            stat_infer += time.monotonic() - t_inf
            stat_n += 1
            if not ready_sent:
                print("[READY]", flush=True)
                ready_sent = True

            kpts_flat = []
            move_dx, move_dz = 0.0, 0.0
            pos_x, pos_z = 0.0, 0.0
            crouch = False
            events = []

            if result.pose_world_landmarks and result.pose_landmarks:
                if now - last_pose_t > POSE_LOST_RESET_S:
                    # Vừa bắt lại người sau khi mất dấu: reset cả bộ lọc lẫn tracker/events để không nhảy vọt giả
                    for f in retarget_filters:
                        f.reset()
                    center_x_filter.reset()
                    width_filter.reset()
                    tracker.reset()
                    events_clf.reset()
                last_pose_t = now

                world_lm = result.pose_world_landmarks[0]
                img_lm = result.pose_landmarks[0]

                for i, idx in enumerate(RETARGET_ORDER):
                    lm = world_lm[idx]
                    fx = retarget_filters[i * 3 + 0](lm.x, now)
                    fy = retarget_filters[i * 3 + 1](lm.y, now)
                    fz = retarget_filters[i * 3 + 2](lm.z, now)
                    kpts_flat.extend([round(fx, 4), round(fy, 4), round(fz, 4), round(float(lm.visibility), 3)])

                center_x_raw = (img_lm[L_SHOULDER].x + img_lm[R_SHOULDER].x) / 2
                width_raw = math.hypot(
                    img_lm[R_SHOULDER].x - img_lm[L_SHOULDER].x,
                    img_lm[R_SHOULDER].y - img_lm[L_SHOULDER].y,
                )
                center_x = center_x_filter(center_x_raw, now)
                width = width_filter(width_raw, now)
                move_dx, move_dz = tracker.update(center_x, width)
                pos_x, pos_z = MotionTracker.absolute(center_x, width)

                events, crouch = events_clf.update(img_lm, world_lm, now)

            # Gửi mốc thời gian thực (epoch) gần nhất với lúc chụp ảnh từ webcam
            pkt_ts = time.time() - max(0.0, time.monotonic() - now)
            payload = json.dumps(
                {
                    "ts": pkt_ts,
                    "kpts": kpts_flat,
                    "move_dx": round(move_dx, 5),
                    "move_dz": round(move_dz, 5),
                    "pos_x": round(pos_x, 4),
                    "pos_z": round(pos_z, 4),
                    "crouch": crouch,
                    "events": events,
                },
                separators=(",", ":"),
            ).encode("utf-8")
            try:
                sock.sendto(payload, dest)
            except OSError:
                # Windows có thể báo lỗi (WinError 10054...) khi Unity chưa mở cổng / vừa tắt Play -> bỏ qua, gửi tiếp frame sau
                pass

            t_now = time.monotonic()
            if t_now - stat_t0 >= 5.0:
                dur = t_now - stat_t0
                print(f"[stat] {stat_n / dur:.1f} FPS xử lý, suy luận trung bình {1000 * stat_infer / max(stat_n, 1):.1f} ms", flush=True)
                stat_t0, stat_n, stat_infer = t_now, 0, 0.0

            if args.show:
                annotated = frame.copy()
                if result.pose_landmarks:
                    h, w = frame.shape[:2]
                    for lm in result.pose_landmarks[0]:
                        cv2.circle(annotated, (int(lm.x * w), int(lm.y * h)), 4, (0, 255, 0), -1)
                m = events_clf.metrics
                fmt = lambda v: "  -  " if v is None else f"{v:+.2f}"
                label1 = f"dx={move_dx:+.3f} dz={move_dz:+.3f} crouch={crouch} {events}"
                label2 = (f"cui={fmt(m.get('crouch'))}(<{events_clf.crouch_enter}) dam={fmt(m.get('punch'))}(>{events_clf.punch_forward}) "
                          f"da={fmt(m.get('kick'))}(>{events_clf.kick_lift}) nhay={fmt(m.get('jump'))}(>{events_clf.jump_speed})")
                cv2.putText(annotated, label1, (10, 25), cv2.FONT_HERSHEY_SIMPLEX, 0.6, (0, 255, 0), 2)
                cv2.putText(annotated, label2, (10, 50), cv2.FONT_HERSHEY_SIMPLEX, 0.5, (0, 255, 255), 1)
                cv2.imshow("Action Server Debug", annotated)
                if cv2.waitKey(1) & 0xFF == ord("q"):
                    break
    except KeyboardInterrupt:
        pass
    finally:
        grabber.stop()
        grabber.join(timeout=1.0)
        cap.release()
        cv2.destroyAllWindows()
        sock.close()
        landmarker.close()
    return exit_code


def _parent_alive(pid):
    """Tiến trình pid còn chạy không. Windows: KHÔNG dùng os.kill(pid, 0) vì trên Windows lệnh đó gửi Ctrl+C."""
    if os.name == "nt":
        import ctypes
        kernel32 = ctypes.windll.kernel32
        SYNCHRONIZE, PROCESS_QUERY_LIMITED_INFORMATION, WAIT_TIMEOUT = 0x00100000, 0x1000, 0x102
        h = kernel32.OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, False, pid)
        if not h:
            return False
        try:
            return kernel32.WaitForSingleObject(h, 0) == WAIT_TIMEOUT
        finally:
            kernel32.CloseHandle(h)
    try:
        os.kill(pid, 0)
        return True
    except PermissionError:
        return True
    except OSError:
        return False


def _watch_parent(pid, stop_evt):
    while not stop_evt.is_set():
        if not _parent_alive(pid):
            print("Game đã tắt -> dừng nhận dạng.", flush=True)
            stop_evt.set()
            return
        time.sleep(1.0)


if __name__ == "__main__":
    sys.exit(main() or 0)
