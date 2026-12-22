# Game né chướng ngại vật theo nhịp nhạc, điều khiển bằng chuyển động cơ thể

Đồ án môn **Tính toán đa phương tiện** (CS232). Người chơi đứng trước webcam; nhân vật trong game bắt chước toàn bộ chuyển động của người chơi theo thời gian thực. Chướng ngại vật được **sinh tự động từ bất kỳ file nhạc nào** người chơi chọn, xếp thành các mẫu chuyển động theo từng đoạn bài (kiểu osu!), và chạm người chơi đúng vào nhịp. Mỗi lần né được chấm **PERFECT / GREAT / GOOD / MISS** theo độ chính xác thời gian.

Game chạy như **một ứng dụng duy nhất**: Unity tự khởi động ngầm phần Python (nhận dạng tư thế, tách nhịp) và tự tắt nó khi thoát. Bản build phát hành kèm sẵn phần Python đã đóng gói, máy người chơi không cần cài Python.

---

## Mục lục

1. [Giới thiệu và luật chơi](#1-giới-thiệu-và-luật-chơi)
2. [Kiến trúc tổng thể](#2-kiến-trúc-tổng-thể)
3. [Phần A - Xử lý video và ước lượng tư thế](#3-phần-a---xử-lý-video-và-ước-lượng-tư-thế)
4. [Phần B - Truyền dữ liệu thời gian thực và quản lý tiến trình](#4-phần-b---truyền-dữ-liệu-thời-gian-thực-và-quản-lý-tiến-trình)
5. [Phần C - Xử lý âm thanh và sinh beatmap](#5-phần-c---xử-lý-âm-thanh-và-sinh-beatmap)
6. [Phần D - Đồng bộ âm thanh, hình ảnh và hiệu chỉnh độ trễ](#6-phần-d---đồng-bộ-âm-thanh-hình-ảnh-và-hiệu-chỉnh-độ-trễ)
7. [Phần E - Chấm điểm, phản hồi âm thanh và chỉ dẫn trực quan](#7-phần-e---chấm-điểm-phản-hồi-âm-thanh-và-chỉ-dẫn-trực-quan)
8. [Giao diện và kho nhạc lưu trữ](#8-giao-diện-và-kho-nhạc-lưu-trữ)
9. [Cài đặt, chạy và đóng gói](#9-cài-đặt-chạy-và-đóng-gói)
10. [Bảng tham số tinh chỉnh](#10-bảng-tham-số-tinh-chỉnh)
11. [Kết quả kiểm thử](#11-kết-quả-kiểm-thử)
12. [Hạn chế đã biết](#12-hạn-chế-đã-biết)
13. [Tài liệu tham khảo](#13-tài-liệu-tham-khảo)

---

## 1. Giới thiệu và luật chơi

Vật cản bay từ phía trước về phía người chơi. Mỗi vật cản đòi hỏi **một động tác thật**, làm đúng lúc vật chạm.

| Vật cản | Hành động | Cách chấm |
|---|---|---|
| `Jump` (vật thấp dưới đất) | Nhảy | Theo **độ lệch thời gian** của cú nhảy so với thời điểm lý tưởng |
| `Crouch` (thanh chắn ngang đầu) | Cúi xuống | Đang cúi lúc vật tới: PERFECT; vừa đứng dậy trong 0,15 s: GOOD |
| `DodgeLeft` | Bước sang trái | Lệch trái ≥ 0,5 m: GREAT; ≥ 0,7 m: PERFECT |
| `DodgeRight` | Bước sang phải | Lệch phải ≥ 0,5 m: GREAT; ≥ 0,7 m: PERFECT |
| `PunchWall` (bức tường) | Đấm thẳng ra trước | Theo **độ lệch thời gian** của cú đấm; đấm trúng thì tường vỡ |

- Động tác dứt khoát (nhảy, đấm): lệch ≤ 120 ms là **PERFECT**, ≤ 250 ms là **GREAT**, còn trong cửa sổ là **GOOD**, ngoài cửa sổ là **MISS**. Chữ kết quả hiện giữa màn hình, kèm "sớm/muộn xx ms" hoặc lý do bị trúng (ví dụ "lệch +0,21 m, cần 0,50 m").
- Điểm kiểu osu!: 300 / 100 / 50 / 0, nhân hệ số combo; có **độ chính xác %**, **hạng SS/S/A/B/C/D** và **kỷ lục** riêng cho từng bài và độ khó.
- Nhân vật còn **bắt chước toàn bộ tư thế** (tay, chân, thân, xoay người) và **đứng đúng vị trí** của người chơi trong phòng, kèm **vạch chỉ dẫn ngưỡng né trên sàn** và **âm thanh phản hồi (SFX)** tổng hợp trực tiếp.
- Nhạc: chọn từ **kho nhạc lưu trữ (`Songs`)** hoặc thêm file bất kỳ (`.wav`, `.mp3`, `.ogg`). Hệ thống tự tách nhịp, chia đoạn bài, sinh vật cản và **nén beatmap bằng định dạng nhị phân `CBM1` (`.cbm`, giảm ~95–97% dung lượng)** kèm bộ nhớ đệm cache để chơi lại tức thì. Điệp khúc có "riff" vật cản riêng và lặp lại khi điệp khúc quay lại; trước đoạn cao trào có nhịp nghỉ rồi một cú "drop".

---

## 2. Kiến trúc tổng thể

Ước lượng tư thế và phân tích nhạc chạy tốt nhất trong Python, còn game chạy trong Unity (C#). Unity **tự chạy** phần Python như tiến trình con và giao tiếp qua UDP cục bộ và pipe.

```
                   ┌──────────────────────────── Unity (1 ứng dụng) ───────────────────────────┐
                   │ ActionServerLauncher ── chạy ngầm ──► GameTools pose  (= action_server.py) │
  Webcam ─────────►│                                        MediaPipe Pose ─► One Euro Filter   │
  (~30 fps)        │                                        ─► vị trí + sự kiện + mốc chụp ts   │
                   │                                               │ UDP 127.0.0.1:5065, JSON   │
                   │ UdpActionReceiver (thread nền, bù trễ ts) ◄───┘                            │
                   │    ├─► PoseRetargeter        : xoay xương Humanoid theo tư thế 3D          │
                   │    └─► PlayerActionController: vị trí tuyệt đối, nhảy, cúi, đấm, đá        │
                   │                                                                            │
  Kho Songs /  ───►│ SongSelector (kho nhạc + cache .cbm) ─► GameTools beatmap (librosa + CBM1) │
  File nhạc        │      │ nạp nhạc (WebRequest)             │ BeatmapCodec (giải mã .cbm/.json)│
                   │      ▼                                   ▼                                 │
                   │ RhythmConductor (đồng hồ dspTime) ─► ObstacleSpawner (+ vạch sàn) ─► Obstacle
                   │                                                         └─► ScoreManager (+ SFX)
                   │ LatencyCalibrator: đo độ trễ tổng bằng metronome ─► judgeLatency           │
                   └────────────────────────────────────────────────────────────────────────────┘
```

`GameTools` là cách gọi chung: trong Unity Editor là `venv_mediapipe\Scripts\python.exe <script>.py`, trong bản build là `GameTools\GameTools.exe pose|beatmap` (đóng gói bằng PyInstaller, xem mục 9.4). Lớp `GameTools.cs` chọn cách phù hợp.

**Các kỹ thuật đa phương tiện và vị trí trong mã nguồn**

| Chủ đề | Nội dung | File |
|---|---|---|
| Xử lý video / thị giác máy tính | Ước lượng tư thế người từ ảnh, đọc camera ở thread riêng | `action_server.py` |
| Xử lý tín hiệu thời gian thực | Lọc nhiễu One Euro (tư thế + sự kiện), nhận diện động tác theo hình học + dự phòng độ hạ vai | `action_server.py` |
| Truyền dữ liệu / streaming | UDP, JSON kèm mốc chụp `ts`, bù trễ động, quản lý tiến trình con | `action_server.py`, `UdpActionReceiver.cs`, `ActionServerLauncher.cs` |
| Đồ hoạ 3D | Dựng dáng người bằng Quaternion (retargeting), vạch chỉ dẫn sàn trực quan | `PoseRetargeter.cs`, `ObstacleSpawner.cs` |
| Xử lý âm thanh & tổng hợp số | STFT, onset, dò nhịp, MFCC, phân đoạn bài; tổng hợp SFX & metronome | `beatmap_generator.py`, `ScoreManager.cs`, `LatencyCalibrator.cs` |
| Sinh nội dung theo dữ liệu | Beatmap kiểu osu!: mẫu nhịp không thiên lệch, motif thích nghi `min_gap`, drop | `beatmap_generator.py` |
| Nén dữ liệu đa phương tiện | Chuẩn nhị phân `CBM1`: Delta Encoding + Varint + Lượng tử hoá + SoA + GZip | `beatmap_generator.py`, `BeatmapCodec.cs` |
| Đồng bộ audio - visual | Đồng hồ bài nhạc `dspTime`, bù trễ 2 tầng (`packetAge` + `LatencyCalibrator`) | `RhythmConductor.cs`, `Obstacle.cs`, `LatencyCalibrator.cs` |
| Tương tác người - máy & quản lý kho | Điều khiển cơ thể, chấm điểm osu!, kho nhạc lưu trữ + cache | `Obstacle.cs`, `ScoreManager.cs`, `SongSelector.cs` |

---

## 3. Phần A - Xử lý video và ước lượng tư thế

### A.1 Đọc camera và ước lượng tư thế bằng MediaPipe Pose Landmarker

Camera được mở ở 640×480, 30 fps (chỉnh bằng `--width/--height/--fps`, `--mjpg`), và **đọc ở một thread riêng** (`FrameGrabber`) luôn giữ khung hình **mới nhất**. Nếu đọc và suy luận trong cùng một vòng lặp, khi suy luận chậm hơn camera thì khung hình xếp hàng trong bộ đệm của driver, làm hình người chơi thấy luôn trễ hơn thực tế; với game nhịp điệu đây là lỗi nặng.

Mỗi khung hình được đưa vào **MediaPipe Pose Landmarker** (kiến trúc BlazePose), cho ra **33 điểm mốc** ở hai hệ toạ độ:

| Loại | Ý nghĩa | Dùng cho |
|---|---|---|
| **Toạ độ ảnh** (`pose_landmarks`) | $(x, y)$ chuẩn hoá về $[0,1]$, gốc ở góc trên trái | Vị trí người trong khung (di chuyển, nhảy) |
| **Toạ độ thế giới** (`pose_world_landmarks`) | $(x, y, z)$ tính bằng **mét**, gốc ở **trung điểm hai hông**, $y$ hướng xuống, $z$ âm là gần camera | Hướng các chi, nhận diện đấm/đá/cúi, dựng dáng nhân vật |

Hệ thống dùng 12 điểm: hai vai (11, 12), khuỷu (13, 14), cổ tay (15, 16), hông (23, 24), gối (25, 26), mắt cá chân (27, 28). Model chạy chế độ `VIDEO`, `num_poses = 1`, ngưỡng phát hiện và bám 0,5; có 3 biến thể `lite`, `full` (mặc định), `heavy`. Timestamp đưa vào MediaPipe được ép **tăng nghiêm ngặt** (hai khung rơi vào cùng 1 ms sẽ gây lỗi).

> Toạ độ thế giới lấy hông làm gốc nên **hông luôn ở $(0,0,0)$**: nó cho biết hình dáng cơ thể chứ không cho biết người đứng ở đâu. Vị trí phải lấy từ toạ độ ảnh (mục A.3).

### A.2 Làm mượt bằng One Euro Filter

Toạ độ bị rung giữa các khung hình. Dùng bộ lọc thông thấp có tần số cắt **thay đổi theo tốc độ**: đứng yên lọc mạnh, chuyển động nhanh lọc nhẹ. Với mẫu $x_t$, $\Delta t = t - t_{\text{prev}}$:

$$\alpha(f_c) = \frac{1}{1 + \dfrac{\tau}{\Delta t}}, \qquad \tau = \frac{1}{2\pi f_c}$$

$$\dot{x}_t = \frac{x_t - \hat{x}_{t-1}}{\Delta t}, \qquad \hat{\dot{x}}_t = \alpha(f_d)\,\dot{x}_t + \bigl(1-\alpha(f_d)\bigr)\,\hat{\dot{x}}_{t-1}$$

$$f_c = f_{\min} + \beta \,\bigl|\hat{\dot{x}}_t\bigr|, \qquad \hat{x}_t = \alpha(f_c)\,x_t + \bigl(1-\alpha(f_c)\bigr)\,\hat{x}_{t-1}$$

Tham số: $f_{\min} = 0{,}8$ Hz, $\beta = 0{,}4$, $f_d = 1{,}0$ Hz, áp cho 38 kênh (12 khớp × 3 trục, cộng tâm vai và bề rộng vai). Thời điểm dùng cho bộ lọc là **lúc chụp khung hình** theo đồng hồ đơn điệu (`time.monotonic()`, không bị giật nếu đồng hồ hệ thống đổi giờ). Khi mất dấu người quá 0,3 s, **toàn bộ** bộ lọc One Euro cũng được `reset()` cùng tracker để không sinh nhảy vọt giả khi bắt lại người.

### A.3 Vị trí người chơi từ camera đơn (vị trí tuyệt đối)

Gọi $c_t$ là trung điểm hai vai theo trục ngang và $w_t = \sqrt{(x_R - x_L)^2 + (y_R - y_L)^2}$ là bề rộng hai vai (toạ độ ảnh, đã lọc — dùng `hypot` để không bị co khi nghiêng vai). Lấy bề rộng vai thật $W = 0{,}40$ m và tiêu cự chuẩn hoá $f_{\text{norm}} = 0{,}85$ (webcam phổ thông ~60° HFOV) làm thước đo. Theo mô hình lỗ kim:

$$x^{\text{pos}}_t = (c_t - 0{,}5)\cdot\frac{W}{w_t} \ \ \text{(mét, so với trục camera)}, \qquad z^{\text{pos}}_t = f_{\text{norm}}\cdot\frac{W}{w_t} \ \ \text{(khoảng cách tới camera)}$$

Phía Unity (`PlayerActionController`), **căn mốc** bằng trung bình $\bar{x}^{\text{pos}}, \bar{z}^{\text{pos}}$ trong 0,5 s (ít nhất 5 gói), rồi đặt nhân vật ở (đảo dấu $x$ mặc định vì ảnh webcam chưa lật gương, bước sang phải ngoài đời làm $x$ ảnh giảm):

$$x^{\ast} = x_0 - g_x\,s_x\,(x^{\text{pos}} - \bar{x}^{\text{pos}}), \qquad z^{\ast} = z_0 - g_z\,s_z\,(z^{\text{pos}} - \bar{z}^{\text{pos}})$$

với $(x_0, z_0)$ là vị trí xuất phát, $g$ là hệ số (`Lateral Gain` mặc định 1, `Depth Gain` mặc định 0 để nhân vật giữ đúng mặt phẳng chấm điểm $Z$ của vật cản), $s = \pm1$ theo cờ `Flip X/Z`. Kẹp trong $\pm1{,}5$ m ngang và $\pm1{,}0$ m sâu, rồi bám mượt độc lập FPS: $p \leftarrow p + (p^{\ast} - p)\,(1 - e^{-18\,\Delta t})$.

Căn mốc chạy tự động ở những gói đầu tiên, **đầu mỗi bài** (lúc "Chuẩn bị") và khi bấm **"Căn lại vị trí đứng"** (đồng thời căn lại hướng xoay thân ở `PoseRetargeter`).

> Bản đầu cộng dồn **độ dịch** từng khung ($\Delta x, \Delta z$); sai số và gói mất tích luỹ làm vị trí **trôi dần**. Vị trí tuyệt đối không trôi: đứng về chỗ cũ là nhân vật về tâm. Độ dịch `move_dx/move_dz` vẫn được gửi để dùng chế độ cũ (`Use Absolute Position = false`).

Trục dọc dùng vật lý riêng, $g = -18$ m/s², cú nhảy đặt $v_y = 6$ m/s, và `CharacterController.Move` nhận **độ dịch** $v_y\,\Delta t$:

$$v_y \leftarrow v_y + g\,\Delta t,\qquad p_y \leftarrow p_y + v_y\,\Delta t \quad\Rightarrow\quad h = \frac{v^2}{2|g|} = 1{,}0\ \text{m},\quad t_{\text{air}} = \frac{2v}{|g|} \approx 0{,}67\ \text{s}$$

### A.4 Nhận diện động tác (cúi, đấm, đá, nhảy)

Mọi chỉ số chuẩn hoá theo **chiều dài thân** $L = \lVert \mathbf{M}_S - \mathbf{M}_H \rVert$ ($\mathbf{M}_S$, $\mathbf{M}_H$: trung điểm hai vai, hai hông; toạ độ thế giới), chỉ xét khớp có visibility > 0,5. Các chỉ số cúi/đấm/đá đi qua thêm một **bộ lọc One Euro nhanh** ($f_{\min} = 2{,}5$ Hz, $\beta = 3{,}0$) để triệt nhiễu đột biến 1 khung hình (đặc biệt trên trục $z$) mà gần như không tăng độ trễ.

**Nguyên tắc:** xương có chiều dài gần như **không đổi**, nên khoảng cách 3D giữa hai khớp của cùng một chi (đùi: hông–gối, tay: vai–cổ tay, chân: hông–mắt cá) gần như là hằng số dù chi co hay duỗi; không dùng được để phân biệt động tác. Phải đo **hướng** của chi:

| Động tác | Chỉ số | Ngưỡng | Loại |
|---|---|---|---|
| **Cúi** | $r = (y_{\mathbf{K}} - y_{\mathbf{H}})/L$ (khoảng cách **dọc** hông–gối; đứng ≈ 0,8). **Dự phòng khi khuất gối:** độ hạ vai $(y_S - y_{S,\text{đứng}})/L_{\text{img}}$ | chính: vào $< 0{,}55$, ra $> 0{,}65$; dự phòng: vào $> 0{,}45$, ra $< 0{,}30$ (hysteresis) | Trạng thái |
| **Đấm** | $f = (z_{\mathbf{S}} - z_{\mathbf{W}})/L$ (cổ tay vươn về phía camera) và $\lvert y_{\mathbf{W}} - y_{\mathbf{S}}\rvert / L$ (ngang tầm vai) | $f > 0{,}75$ và $< 0{,}70$; hạ cờ `_armed` ngay cả khi đang cooldown để đấm 2 tay không nổ đấm ảo; thu tay $< 0{,}45$ mới đấm tiếp | Sự kiện, cooldown 0,35 s |
| **Đá** | $(y_{\mathbf{A}}^{\text{chân kia}} - y_{\mathbf{A}})/L$ (một mắt cá nhấc cao hơn mắt cá kia) | $> 0{,}60$; hạ chân $< 0{,}30$ mới đá tiếp | Sự kiện, cooldown 0,35 s |
| **Nhảy** | $v = \max_{t - t_0 \ge 0{,}08}\dfrac{y^{H}_{t_0} - y^{H}_{t}}{L_{\text{img}}\,(t - t_0)}$ (vận tốc đi lên cực đại của hông trên **ảnh**, cửa sổ ≤ 0,25 s, yêu cầu visibility > 0,5) | $> 2{,}2$ thân/giây | Sự kiện, cooldown 0,35 s |

- Nhảy tính theo **thời gian thật** và lấy vận tốc cực đại trong cửa sổ nên vừa không phụ thuộc FPS vừa bắt tốt cả khi người chơi chùng gối lấy đà. Đứng dậy sau khi cúi cũng làm hông đi lên nhanh, nên không tính nhảy trong 0,5 s sau khi cúi.
- Hệ thống tự học dần mốc vai đứng thẳng để vẫn nhận diện cúi vào/ra ổn định ngay cả khi camera đặt hẹp khiến đầu gối khuất khỏi mép dưới ảnh.
- Mất người quá 0,3 s rồi bắt lại thì reset toàn bộ bộ lọc One Euro, bộ theo dõi và bộ nhận diện (không sinh dịch chuyển/sự kiện giả).
- `--show` hiện cửa sổ camera có vẽ khung xương và **các chỉ số trên kèm ngưỡng**, để chỉnh ngưỡng cho từng người/camera.

### A.5 Dựng dáng nhân vật (retargeting)

Nhân vật là mô hình **Humanoid**. Với mỗi xương (ví dụ cánh tay trên = vai → khuỷu) tính hướng chi người thật rồi xoay xương nhân vật cùng hướng. Gọi $\mathbf{d}$ là vector từ khớp đầu đến khớp cuối; đổi từ hệ thuận tay phải của MediaPipe sang hệ thuận tay trái của Unity (nhân vật quay mặt `+Z`): $(x,y,z) \to (-d_x, -d_y, -d_z)$ (cờ `flipX/Y/Z` để đảo). Lúc khởi động ghi **tư thế nghỉ** của từng xương: hướng $\hat{\mathbf{r}}$ và góc xoay $R_{\text{rest}}$ (trong hệ nhân vật). Mỗi khung hình:

$$\Delta R = \operatorname{FromToRotation}\bigl(\hat{\mathbf{r}},\ \hat{\mathbf{d}}_{\text{local}}\bigr), \qquad R^{\ast} = R_{\text{root}} \cdot \Delta R \cdot R_{\text{rest}}, \qquad R_t = \operatorname{Slerp}\bigl(R_{t-1},\ R^{\ast},\ 1 - e^{-14\,\Delta t}\bigr)$$

Góc đã làm mượt $R_t$ được lưu riêng trên từng khớp (tránh bị `Animator` ghi đè trước `LateUpdate`). Đúng cho mọi tư thế nghỉ (T-pose hay A-pose). Xử lý theo thứ tự cha trước con: Spine, cánh tay trên, cẳng tay, đùi, cẳng chân; bỏ qua khớp visibility < 0,5 hoặc chi ngắn hơn 2 cm.

**Xoay thân (yaw).** $\mathbf{r} = \operatorname{proj}_{xz}(\mathbf{p}_{R} - \mathbf{p}_{L})$, $\mathbf{f} = \hat{\mathbf{r}} \times \hat{\mathbf{y}}$. Hướng chuẩn $\mathbf{f}_0$ được lấy **trung bình trong 0,5 s** (tự căn lại mỗi khi gọi `Recalibrate()`), về sau xoay thuần quanh trục $Y$ bằng góc có dấu: $\theta = \operatorname{SignedAngle}(\mathbf{f}_0, \mathbf{f}, \hat{\mathbf{y}})$, $R_{\text{root}} = \operatorname{AngleAxis}(\theta, \hat{\mathbf{y}}) \cdot R_{\text{root}}^{(0)}$ (không bao giờ bị lộn ngược khi quay ~180°), làm mượt với $k = 8$, tính **trước** các chi trong cùng khung hình.

---

## 4. Phần B - Truyền dữ liệu thời gian thực và quản lý tiến trình

### B.1 Vì sao chọn UDP

| Tiêu chí | UDP (đang dùng) | TCP |
|---|---|---|
| Độ trễ | Thấp, gửi là đi | Cao hơn (bắt tay, gửi lại, chặn đầu hàng đợi) |
| Gói bị mất | Bỏ qua, gói sau thay thế | Chờ gửi lại làm trễ cả các gói sau |
| Phù hợp | Dữ liệu "trạng thái mới nhất" | Dữ liệu bắt buộc đủ và đúng thứ tự |

Tư thế và vị trí là dữ liệu "càng mới càng đúng" (vị trí giờ là **tuyệt đối**, mất một gói không làm lệch). Dùng `127.0.0.1:5065`. Lỗi gửi trên Windows (vd. WinError 10054 khi Unity chưa mở cổng) được bỏ qua, gửi tiếp khung sau.

### B.2 Định dạng gói tin

Mỗi khung hình một gói JSON (UTF-8, dạng gọn không khoảng trắng):

```jsonc
{
  "ts": 1760000000.123,
  "kpts": [x0,y0,z0,vis0, ... ],   // 12 khớp x 4 số = 48 số, mét, gốc ở hông
  "move_dx": 0.00312,              // mét, độ dịch ngang trong khung này (chế độ cũ)
  "move_dz": -0.00041,             // mét, độ dịch sâu trong khung này (chế độ cũ)
  "pos_x": -0.214,                 // mét, vị trí ngang tuyệt đối so với trục camera
  "pos_z": 1.962,                  // khoảng cách tương đối tới camera (chỉ dùng hiệu so với mốc)
  "crouch": false,                 // trạng thái liên tục
  "events": ["punch"]              // "jump" | "punch" | "kick" (thường rỗng)
}
```

Thứ tự 12 khớp: vai T, vai P, khuỷu T, khuỷu P, cổ tay T, cổ tay P, hông T, hông P, gối T, gối P, mắt cá T, mắt cá P. `kpts` **rỗng** nghĩa là không thấy người; Unity giữ tư thế và vị trí cuối. Khoảng **0,5 KB/gói**, ~30 gói/s ≈ 15 KB/s.

### B.3 Nhận dữ liệu bên Unity

```
Thread nền:  UdpClient.Receive() ─► JsonUtility.FromJson ─► ConcurrentQueue<QueuedPacket> (tối đa 8 gói)
Main thread: Update() tính packetAge từ ts ─► lọc sự kiện quá cũ (> 0,35 s) ─► OnActionReceived
```

- Nhận ở thread nền để không chặn vòng lặp game; xử lý ở main thread vì API Unity chỉ gọi được từ đó. Hàng đợi chỉ giữ tối đa **8 gói mới nhất** (~0,25 s) và tự bỏ sự kiện rời rạc cũ hơn **0,35 s** để khi main thread bị khựng không phát lại loạt hành động cũ.
- Trường `ts` (mốc chụp ảnh webcam từ Python) được dùng để tính độ trễ xử lý thực của từng khung hình (`packetAge`, trung bình hiển thị trên HUD qua `PipelineLatencyMs`) nhằm bù trễ động.
- `SecondsSinceLastPacket` cho biết tín hiệu còn sống không. Quá 0,5 s không có gói thì huỷ trạng thái "đang cúi" bị kẹt.

### B.4 Quản lý tiến trình con

| Tiến trình | Ai chạy | Khi nào | Giao tiếp |
|---|---|---|---|
| `pose` (`action_server.py`) | `ActionServerLauncher` | Mở game | UDP (dữ liệu) + pipe (trạng thái) |
| `beatmap` (`beatmap_generator.py`) | `SongSelector` | Chọn bài (khi chưa có beatmap sẵn / cache) | pipe + file nén `.cbm` trong thư mục tạm |

- Script in `[STAGE] <bước đang làm>`, `[READY]` (camera chạy) và `[ERROR] <lý do tiếng Việt>` (stderr); Unity đọc **bất đồng bộ và liên tục** stdout/stderr (không đọc thì bộ đệm pipe đầy và Python bị treo khi in log), hiện trạng thái ở góc màn hình.
- `ActionServerLauncher` coi là "sẵn sàng" khi **thật sự nhận được gói UDP**; quá 40 s thì **tự tắt tiến trình bị treo** (tránh tiến trình zombie giữ khoá camera) rồi báo lỗi kèm nút "Thử lại", "Đổi camera". Nếu đã có `action_server.py` chạy sẵn (`Status.External`) thì không chạy thêm tiến trình thứ hai.
- Unity truyền `--parent-pid`; script kiểm tra mỗi giây tiến trình game còn sống không (Windows: `OpenProcess` + `WaitForSingleObject`, **không** dùng `os.kill(pid, 0)` vì trên Windows lệnh đó gửi Ctrl+C), game crash thì Python cũng tự thoát, không giữ camera.
- Mã hoá ép UTF-8 hai phía (`reconfigure(encoding="utf-8")` ở cả `action_server.py` và `beatmap_generator.py`) để tiếng Việt không vỡ trên Windows.

---

## 5. Phần C - Xử lý âm thanh và sinh beatmap

Phân tích nhạc chạy **offline** bằng `librosa` (mỗi lần chọn bài, trước khi chơi).

```
File nhạc ─► mono 22,05 kHz ─► STFT (1 lần) ─┬─► Mel ─► onset strength ─► dò nhịp (DP) ─► chọn pha + canh theo bass
                                              ├─► Mel dB ─► MFCC ─► phân đoạn bài (verse/chorus...) + gom nhãn
                                              ├─► dải < 150 Hz ─► bass onset ─► pha ô nhịp (downbeat)
                                              └─► centroid, RMS ─► đường cong cường độ
           ─► mỗi ô nhịp: chọn mẫu nhịp điệu ─► canh vào onset ─► chọn motif khớp min_gap ─► nén CBM1 (.cbm)
```

### C.1 Tiền xử lý

Đọc file, đổi về **mono**, lấy mẫu lại **22 050 Hz**. STFT cửa sổ 2048, bước nhảy **256 mẫu** (≈ 11,6 ms). Phổ biên độ $|X|$ được tính **một lần** và dùng chung cho onset, bass, centroid và MFCC (bản đầu tính 3 lần; kết quả giống hệt, nhanh hơn).

### C.2 Onset strength

Phổ Mel $S(m,t)$ đổi sang dB, lấy phần tăng dương giữa hai khung, trung bình các dải:

$$O(t) = \frac{1}{M}\sum_{m=1}^{M} \max\bigl(0,\ S_{\text{dB}}(m,t) - S_{\text{dB}}(m,t-1)\bigr)$$

Ngoài ra dò các **đỉnh onset** (`onset_detect`) kèm độ mạnh chuẩn hoá $\in[0,1]$, dùng để canh vật cản vào đúng tiếng đập, kể cả giữa hai beat.

### C.3 Dò nhịp bằng quy hoạch động

Tempo từ **tự tương quan** của $O(t)$, $\text{BPM} = 60\cdot sr/(hop\cdot \ell)$. Chuỗi beat $\{t_i\}$ cực đại hoá (Ellis, 2007):

$$C(\{t_i\}) = \sum_{i} O(t_i) \;-\; \lambda \sum_{i\ge2} \Bigl(\ln\frac{t_i - t_{i-1}}{\tau}\Bigr)^2, \qquad \tau = \frac{60}{\text{BPM}},\ \lambda = 100$$

giải bằng quy hoạch động $C^*(t) = O(t) + \max_{t'}\bigl[C^*(t') - \lambda(\ln\tfrac{t-t'}{\tau})^2\bigr]$ rồi truy ngược. Tắt `trim` để giữ beat ở đoạn intro nhỏ.

**Vì sao `hop = 256`:** với $hop = 512$ ở 120 BPM, hai giá trị tempo gần nhất là 123,0 và 117,4 BPM; ước lượng 117,4 cho khoảng beat 0,511 s thay vì 0,500 s nên beat **trôi dần**. Hop nhỏ phân giải mịn hơn, và BPM cuối được tinh chỉnh từ chính các beat: $\text{BPM}_{\text{final}} = 60/\operatorname{median}(t_i - t_{i-1})$.

### C.4 Chọn đúng pha và canh beat theo trống bass

$$L(t) = \sum_{f < 150\,\text{Hz}} |X(f,t)|, \qquad b(t) = \max\bigl(0,\ L(t) - L(t-1)\bigr)$$

Gọi $G(T)$ là trung bình $b$ tại các beat (đỉnh trong ±50 ms). Nếu $G(T + P/2) > 1{,}3\cdot G(T)$ thì dời lưới nửa nhịp (sửa lỗi bám hi-hat trái nhịp). Rồi canh từng beat vào đỉnh bass gần nhất trong $\pm\min(60\ \text{ms},\ 0{,}2P)$ nếu đỉnh đó vượt $0{,}2\cdot P_{95}(b)$ (dùng phân vị 95 thay vì cực đại tuyệt đối để một tiếng nổ lớn không làm hỏng ngưỡng canh của cả bài).

### C.5 Đường cong cường độ

Tại beat $t_i$: $A_i$ = RMS trung bình, $B_i$ = onset trung bình trong $[t_i-1, t_i+1]$ s. Chuẩn hoá theo bài (phân vị 10/90), co biên độ khi bài ít thay đổi:

$$z = \operatorname{clip}\Bigl(\frac{x - P_{10}}{P_{90} - P_{10}},0,1\Bigr),\quad c = \operatorname{clip}\Bigl(\frac{(P_{90}-P_{10})/(P_{90}+P_{10})}{0{,}30}, 0{,}35, 1\Bigr),\quad N(x) = 0{,}5 + (z - 0{,}5)\,c$$

$$I = \bigl(0{,}55\,N(A) + 0{,}45\,N(B)\bigr) * h_9 \quad (h_9:\ \text{cửa sổ Hann 9 beat})$$

### C.6 Cấu trúc bài: đoạn và ô nhịp

**Phân đoạn bài.** MFCC 13 hệ số (từ Mel dB) được lấy trung bình theo từng beat, chuẩn hoá z-score theo từng hệ số, rồi phân cụm phân cấp có ràng buộc thời gian (`librosa.segment.agglomerative`) thành $k = \operatorname{clip}(\operatorname{round}(\text{thời lượng}/20\,\text{s}),\,1,\,8)$ đoạn. Các đoạn có vector đặc trưng trung bình gần nhau ($\lVert \mathbf{m}_i - \mathbf{m}_j\rVert/\sqrt{13} < 0{,}6$) nhận **cùng nhãn** (vd. hai lần điệp khúc). Mỗi đoạn được xếp lớp **êm / vừa / dồn dập** theo cường độ trung bình so với phân vị 35% và 65% của cả bài.

**Pha ô nhịp (downbeat).** Giả định nhịp 4/4. Với mỗi pha $p\in\{0,1,2,3\}$, điểm của pha là trung bình $0{,}6\,\text{rank}(\text{bass}) + 0{,}4\,\text{rank}(\text{onset})$ tại các beat $i \equiv p \pmod 4$; pha cao nhất là beat 1 của ô nhịp.

### C.7 Sinh vật cản kiểu osu!

**Bước 1 - nhịp điệu từng ô nhịp.** Số vật mong muốn trong ô nhịp dài $T_{\text{bar}}$:

$$n = \frac{T_{\text{bar}}}{g(I)}\cdot\text{pace}, \qquad g(I) = g_{\max} - (g_{\max} - g_{\min})\,I_{\text{bar}}$$

(giữ mật độ trung bình như bản trước). Chọn một **mẫu nhịp điệu** (vị trí vật trong ô, đơn vị beat, $x{,}5$ = nốt lệch nửa nhịp), ví dụ `[0]`, `[0, 2.5]`, `[0, 1.5, 3]`, `[0, 0.5, 2, 3]`... với trọng số

$$w = \frac{1}{|\mathcal{T}_{\text{mức}}|}\exp\Bigl(-\tfrac12\bigl(\tfrac{|\text{mẫu}| - n}{0{,}9}\bigr)^2\Bigr)\cdot(0{,}4 + \bar{o})^{1{,}3}\cdot(0{,}45 \text{ nếu trùng mẫu ô trước})$$

trong đó $|\mathcal{T}_{\text{mức}}|$ là số mẫu hợp lệ ở cùng mức mật độ (chia đều để không bị thiên lệch về mức có nhiều mẫu), và $\bar{o}$ là độ mạnh onset trung bình tại các vị trí của mẫu: **mẫu trùng tiếng đập thật được ưu tiên**. Độ dài ô nhịp cuối được nội suy đủ 4 beat qua `beat_pos_time`. Loại mẫu có hai vật gần hơn sàn $f$, mẫu có nốt lệch nhịp ở mức Dễ, và mẫu quá số vật tối đa của độ khó. Bộ sinh ngẫu nhiên được gieo theo **(seed, nhãn đoạn, vị trí ô nhịp mod 4)**, nên các đoạn cùng nhãn cho cùng "riff". Mỗi vật được canh vào **đỉnh onset** gần nhất trong $\pm\min(90\ \text{ms},\ 25\%\ \text{beat})$ nếu đủ mạnh (≥ 0,2).

- **Nhịp nghỉ:** ô nhịp ngay trước một đoạn có lớp cường độ cao hơn được để trống (xác suất 0,6).
- **Drop:** ô nhịp đầu tiên của đoạn cao trào hơn bắt buộc có vật ở beat 1 và ít nhất 2 vật; vật ở beat 1 là **tường đấm**.

**Bước 2 - loại vật cản theo motif (tối ưu theo `min_gap`).** Mỗi nhãn đoạn được gán 3 **motif** (chọn theo lớp cường độ trung bình của nhãn đoạn, gieo theo nhãn), bắt đầu lại ở đầu mỗi đoạn. Mỗi khi khởi đầu một motif mới, bộ sinh **nhìn trước các khoảng thời gian sắp tới** (`pick_fitting_motif`) để chọn trong 3 motif của đoạn đó motif nào ít vi phạm `min_gap` và trần tỉ lệ nhất (khi hoà vẫn giữ đúng thứ tự gốc để bảo toàn tính lặp riff), giúp giảm mạnh tỉ lệ phải phá motif (`fix`):

| Motif | Chuỗi | Hợp với đoạn |
|---|---|---|
| `sway` | Trái, Trái, Phải, Phải | êm, vừa |
| `limbo` | Cúi, Cúi, Trái, Nhảy | êm, vừa |
| `hop` | Nhảy, Nhảy, Nhảy, Cúi | êm, vừa |
| `stairs` | Cúi, Trái, Nhảy, Phải | mọi đoạn |
| `zigzag` | Trái, Phải, Trái, Phải | vừa, dồn dập |
| `pogo` | Nhảy, Cúi, Nhảy, Cúi | vừa, dồn dập |
| `mirror` | Trái, Nhảy, Phải, Nhảy | vừa, dồn dập |
| `weave` | Trái, Cúi, Phải, Cúi | vừa, dồn dập |
| `jab` | Đấm, Đấm, Nhảy | dồn dập |
| `combo_a` / `combo_b` | Đấm, Nhảy, Cúi, Trái / Phải, Nhảy, Đấm, Cúi | vừa, dồn dập |
| `heavy` | Đấm, Cúi, Phải, Đấm | dồn dập |

Ưu tiên khi chọn loại cho từng vật:

1. **Drop** → tường đấm.
2. **Nhấn mạnh:** beat 1 có độ to và bass ở top 20% → tường đấm (xác suất 0,4); âm rất chói và dứt khoát → nhảy (0,3).
3. **Cân bằng:** sau 8 vật, nếu có loại chiếm dưới 14% → chen loại ít nhất vào (0,35).
4. **Biến tấu** (xác suất 8% / 12% / 15% theo độ khó): né trái ↔ phải, hoặc loại hợp âm sắc nhất.
5. Còn lại: loại tiếp theo của motif.

**Ràng buộc khả thi.** Hai vật liên tiếp $a \to b$ phải cách nhau ít nhất

$$\Delta t \ge \max\Bigl(f,\ \frac{G(a,b)\cdot s_{\text{gap}}}{\sqrt{\text{pace}}}\Bigr)$$

với $G$ là thời gian tối thiểu ở mức Vừa để làm xong động tác $a$ rồi làm $b$:

| Cặp | $G$ (s) |
|---|---|
| Đổi bên né (trái ↔ phải, phải bước ~1 m) | 0,95 |
| Nhảy ↔ cúi (tiếp đất / đứng dậy) | 0,90 |
| Nhảy → nhảy | 0,80 |
| Cặp có nhảy (còn lại) | 0,70 |
| Cùng loại: cúi, né cùng bên / đấm | 0,55 / 0,50 |
| Các cặp còn lại | 0,65 |

Ngoài ra: không quá 3 vật cùng loại liên tiếp, không loại nào quá 30% bài, tường đấm không quá tỉ lệ tối đa. Nếu loại mong muốn vi phạm thì thử loại khác: né sang bên kia không kịp thì **giữ nguyên bên đang đứng**, rồi đến loại hợp âm sắc nhất (đánh dấu `fix`); không loại nào hợp lệ thì bỏ vật đó.

| Độ khó | $g_{\min}$ / $g_{\max}$ (s) | Sàn $f$ (s) | $s_{\text{gap}}$ | Nốt lệch nhịp | Vật tối đa / ô nhịp | Biến tấu | Tường tối đa |
|---|---|---|---|---|---|---|---|
| `easy` | 1,8 / 4,2 | 0,90 | 1,35 | không | 2 | 8% | 18% |
| `normal` | 1,2 / 3,4 | 0,55 | 1,00 | có | 3 | 12% | 22% |
| `hard` | 0,85 / 2,2 | 0,42 | 0,80 | có | 5 | 15% | 25% |

Đặc trưng âm thanh dùng để chọn loại (lấy quanh mỗi vật rồi đổi sang thứ hạng phần trăm giữa các vật): độ to $\ell$ (RMS ±0,2 s), độ chói $b$ (centroid ±0,2 s), độ dứt khoát $a$ (onset max ±0,08 s), bass (±0,06 s). Mức "hợp": $A_{\text{Punch}} = 0{,}55\ell + 0{,}45a$, $A_{\text{Jump}} = 0{,}55b + 0{,}45a$, $A_{\text{Crouch}} = 0{,}6(1-\ell) + 0{,}4(1-b)$, $A_{\text{Dodge}} \approx 1 - 2|b - 0{,}5|$.

Vật đầu tiên không sớm hơn 4 s; không sinh vật trong 2 s cuối. **Tốc độ bay** theo cường độ: $m = 0{,}85 + 0{,}40\,I$; vật nhanh sinh ở xa hơn nên **vẫn chạm đúng giờ**. Cùng bài + cùng `--seed` cho cùng kết quả.

> Bộ sinh cũ (khoảng cách co giãn liên tục + chọn loại theo điểm âm sắc có phạt lặp) vẫn dùng được với `--legacy`.

### C.8 Định dạng & Nén Beatmap (`CBM1` `.cbm` và tương thích JSON)

Beatmap có thể lưu ở dạng JSON thuần (`--format json`) để kiểm tra bằng mắt:

```json
{
  "audio_file": "bai_hat.mp3", "bpm": 110.0, "duration": 100.0, "difficulty": "normal",
  "analysis_seconds": 2.8, "seed": 157625507, "pace": 1.0,
  "beats": [0.62, 1.17, 1.71, ...],
  "obstacles": [
    {"time": 4.226, "type": "Crouch", "energy": 0.12, "brightness": 0.31,
     "intensity": 0.085, "speed_mult": 0.884, "section": 0, "pattern": "limbo"},
    ...
  ]
}
```

`time` là giây trong bài mà vật phải chạm người chơi; `section` là nhãn đoạn; `pattern` là motif đã sinh ra vật (`drop`, `accent`, `balance`, `fix`, hoặc tên motif, `~` = biến tấu).

**Định dạng nén nhị phân `CBM1` (`.cbm`, mặc định):** Do JSON lặp lại nhiều tên trường và lưu mảng thời gian tăng dần dạng text, hệ thống mặc định nén beatmap bằng chuẩn nhị phân 5 lớp (giảm **95–97%** dung lượng so với JSON thuần, không cần thư viện ngoài):

1. **Header 5 byte không nén (`"CBM1"` + 1 byte mã độ khó):** Giúp Unity nhận diện định dạng và kiểm tra độ khó tức thì mà không cần giải nén toàn file.
2. **Delta Encoding + Varint (unsigned LEB128)** cho mảng `beats` và `obstacles[].time` (mã hoá sai phân mili-giây $\Delta t_i = t_i - t_{i-1}$): **không mất mát độ chính xác nhịp (sai số 0,0 ms)**.
3. **Mã hoá từ điển 1 byte** cho 5 loại vật cản (`0..4`).
4. **Lượng tử hoá (Quantization):** `energy`, `brightness`, `intensity` ($0..1 \to \text{uint8}$, sai số $\le 0{,}002$) và `speed_mult` ($\to \text{uint8}$ bước $0{,}01$, sai số $\le 0{,}005$).
5. **Bố cục Structure-of-Arrays (SoA) + GZip (Deflate = LZ77 + Huffman + CRC32):** Gom liên tiếp từng mảng thuộc tính để thuật toán nén bắt tối đa motif lặp lại và đường cong cường độ mượt.

Phía Unity, `BeatmapCodec.cs` tự nhận diện header để đọc cả **`.cbm` (CBM1)**, **`.json.gz`** lẫn **`.json`** thuần (tương thích ngược hoàn toàn).

---

## 6. Phần D - Đồng bộ âm thanh, hình ảnh và hiệu chỉnh độ trễ

### D.1 Đồng hồ bài nhạc

Gốc thời gian là `AudioSettings.dspTime` (đồng hồ bộ xử lý âm thanh). Nhạc được lên lịch phát ở $t_0 = \text{dspTime}_{\text{now}} + \text{leadTime} + 0{,}5$ để vật đầu tiên kịp bay tới. $t_{\text{dsp}} = \text{dspTime} - t_0 - \delta_{\text{audio}}$ cập nhật theo bước bộ đệm nên được làm mượt **độc lập FPS**:

$$\tilde{t}_f = \tilde{t}_{f-1} + \Delta t_f + k_f\bigl(t_{\text{dsp}} - (\tilde{t}_{f-1} + \Delta t_f)\bigr), \qquad k_f = 1 - e^{-13\,\Delta t_f}\ (\approx 0{,}2 \text{ ở 60 FPS})$$

Game được đặt **chạy tiếp khi mất focus** (`Application.runInBackground`), vì nếu đứng hình trong khi nhạc vẫn phát thì sẽ lệch nhịp.

### D.2 Vị trí vật cản tính từ đồng hồ

$$z_i(\tilde{t}) = z_{\text{player}} + v_i\,\bigl(t_{\text{hit},i} - \tilde{t}\bigr), \qquad v_i = v_0\,m_i,\ v_0 = 6\ \text{m/s}$$

Tính lại mỗi khung từ đồng hồ (không cộng dồn `deltaTime`), nên đúng $t_{\text{hit}}$ vật nằm chính xác tại người chơi. Vật được sinh khi $\tilde{t} \ge t_{\text{hit}} - \text{leadTime}$ (3 s).

### D.3 Bù trễ 2 tầng & Hiệu chỉnh độ trễ (`LatencyCalibrator`)

Từ lúc người chơi cử động đến lúc Unity biết có hai phần độ trễ: (1) độ trễ xử lý suy luận MediaPipe + hàng đợi UDP (biến thiên theo từng khung hình) và (2) độ trễ phần cứng webcam + âm thanh + thói quen phản ứng của người chơi. Hệ thống bù theo **2 tầng**:

- **Tầng 1 — Bù trễ động từng frame (`packetAge`):** `action_server.py` gửi kèm mốc chụp ảnh webcam `ts`. `UdpActionReceiver` tính `packetAge` của từng gói và trung bình `PipelineLatencyMs`. Với sự kiện rời rạc (`Jump`, `PunchWall`), `PlayerActionController` lùi thời điểm sự kiện về `Time.time - packetAge`; với động tác trạng thái (`Crouch`, `Dodge`), `Obstacle` chấm tại $T^{\ast}_{\text{state}} = t_{\text{hit}} + \text{judgeLatency} + \text{PipelineLatencySeconds}$ để hai nhóm khớp nhau tuyệt đối.
- **Tầng 2 — Hiệu chỉnh tổng thể (`LatencyCalibrator`):** Đo phần độ trễ còn lại làm `judgeLatency` bằng màn metronome:
  1. Phát 12 tiếng tích-tắc cách nhau **1,0 s**, lên lịch bằng `dspTime` (cùng đồng hồ với bài nhạc).
  2. Người chơi đấm hoặc nhảy đúng lúc nghe tiếng; 3 nhịp đầu để làm quen.
  3. Mỗi sự kiện được trừ `packetAge` trước khi so với nhịp gần nhất trong cửa sổ dịch dương $[-0{,}20\ \text{s},\ +0{,}80\ \text{s}]$ (để máy trễ 400–750 ms không bị làm tròn vòng sang nhịp kế tiếp thành số âm).
  4. $\text{judgeLatency} = \operatorname{clip}(\operatorname{median}(e_k) - \delta_{\text{audio}},\ 0,\ 0{,}75)$ khi có ≥ 5 mẫu (đồng nhất với `RhythmConductor.audioOffset`, tránh bù đúp); cảnh báo nếu độ lệch chuẩn > 120 ms. Lưu vào `PlayerPrefs`, `ObstacleSpawner` tự nạp lại lần sau.

Dùng **median** để vài lần sai nhịp không kéo lệch kết quả.

---

## 7. Phần E - Chấm điểm, phản hồi âm thanh và chỉ dẫn trực quan

Không dùng Collider/vật lý; chấm bằng logic trên trạng thái do `PlayerActionController` ghi lại (`IsGrounded`, `IsCrouching`, thời điểm nhảy/đấm/cúi gần nhất, vị trí).

### E.1 Kết quả từng vật

| Loại | Cửa sổ / thời điểm chấm | Kết quả |
|---|---|---|
| `Jump` | Cú nhảy trong $[T^{\ast} - 0{,}5,\ T^{\ast} + 0{,}15]$ | Theo độ lệch $e = t_{\text{nhảy}} - T^{\ast}$; hết cửa sổ mà vẫn đang trên không (và cú nhảy chưa bị vật trước dùng): GOOD |
| `PunchWall` | Cú đấm trong $[T^{\ast} - 0{,}5,\ T^{\ast} + 0{,}15]$ (0,5 = thời gian tường đi hết tầm đấm 1,5 m ở tốc độ gốc + 0,25) | Theo độ lệch; đấm trúng thì tường vỡ ngay |
| `Crouch` | Tại $T^{\ast} + \text{PipelineLatency}$ | Đang cúi: PERFECT; vừa cúi trong 0,15 s (`crouchGrace`): GOOD |
| `DodgeLeft/Right` | Tại $T^{\ast} + \text{PipelineLatency}$ | Lệch đúng phía $\ge 0{,}5$ m: GREAT; $\ge 0{,}7$ m: PERFECT |

$$\text{grade}(e) = \begin{cases} \text{PERFECT} & |e| \le 0{,}12\ \text{s} \\ \text{GREAT} & |e| \le 0{,}25\ \text{s} \\ \text{GOOD} & \text{còn lại trong cửa sổ} \end{cases}$$

- **Hàng đợi vật cản chưa chấm (`IsEarliestUnjudged`):** Chỉ vật cản có `hitTime` nhỏ nhất chưa chấm cùng loại mới được tiêu thụ sự kiện nhảy/đấm, tránh vật phía sau "cướp" cú đấm/nhảy của vật phía trước khi hai vật ở gần nhau.
- Mỗi vật chỉ bị xoá khỏi scene **sau khi đã chấm**, và `RhythmConductor` chỉ kết thúc bài + lưu kỷ lục sau khi toàn bộ vật cản đã chấm xong. Vật đổi màu theo kết quả: xanh lam (PERFECT), xanh lá (GREAT), vàng (GOOD), đỏ (MISS).

### E.2 Điểm, độ chính xác, hạng

$$\text{điểm} \mathrel{+}= \frac{B(\text{grade})\cdot\bigl(25 + \min(\text{combo}, 100)\bigr)}{25}, \qquad B = 300 / 100 / 50 / 0$$

(dùng phép tính số nguyên chính xác vì 300, 100, 50 đều chia hết cho 25, tránh sai số float32 cắt hụt điểm).

$$\text{accuracy} = \frac{300\,N_P + 100\,N_{Gr} + 50\,N_{Go}}{300\,N}$$

| Hạng | SS | S | A | B | C | D |
|---|---|---|---|---|---|---|
| Điều kiện | Không có GREAT/GOOD/MISS | ≥ 95% | ≥ 90% | ≥ 80% | ≥ 70% | < 70% |

Hết bài hiện hạng, điểm, accuracy, combo cao nhất, số PERFECT/GREAT/GOOD/MISS và **kỷ lục** (lưu theo `tên file|độ khó` trong `PlayerPrefs`).

### E.3 Âm thanh phản hồi (SFX) & Vạch chỉ dẫn trên sàn

- **Tổng hợp SFX (`ScoreManager`):** Tự tạo 5 `AudioClip` trực tiếp bằng toán học (không cần file âm thanh ngoài): âm hài đôi cho PERFECT, nốt sáng cho GREAT/GOOD, âm trầm trượt xuống cho MISS, và tiếng va đập + nhiễu Xorshift khi đấm vỡ `PunchWall`.
- **Vạch chỉ dẫn sàn (`ObstacleSpawner`):** Tự dựng vạch ngang tại mặt phẳng chấm điểm $Z$, vạch tâm, hai vạch ngưỡng né trái/phải ($\pm\text{dodgeThreshold}$, màu cam/tím khớp với `DodgeLeft`/`DodgeRight`), và **con trỏ vị trí người chơi** trượt theo trục $X$ tự đổi màu xanh lá (GREAT) / xanh lam (PERFECT) khi bước qua ngưỡng.

---

## 8. Giao diện và kho nhạc lưu trữ

| Màn / vùng | Nội dung |
|---|---|
| **Kho nhạc & Chọn bài** | Độ khó Dễ/Vừa/Khó; thanh **Tìm** bài; danh sách bài trong kho `Songs` kèm định dạng `(MP3/WAV/OGG)`, nhãn **`[Sẵn]`** / **`[Cache]`** và **kỷ lục `★`** theo độ khó; nút **`＋ Thêm bài...`** (mở hộp thoại chọn file Windows), **`Mở thư mục`**, **`Làm mới`**, xoá bài xác nhận 2 bước (`✕` → `Xoá?`); ô dán đường dẫn + nút **`Lưu vào kho`** / **`Chơi ngay`**; tuỳ chọn **Bỏ qua cache** / **Xoá cache**; nút **Căn lại vị trí đứng**, **Hiệu chỉnh độ trễ (… ms)**, **Đổi camera**, **Xem camera** |
| **Đang phân tích** | Bước đang làm (từ dòng `[STAGE]`) + thời gian; nút Huỷ; quá 300 s tự huỷ |
| **Đang chơi** | Góc trên trái: điểm, accuracy, combo, số từng loại kết quả; giữa: chữ PERFECT/MISS; góc trên phải: BPM, thời gian bài, ô nháy theo nhịp; nút **Chọn bài khác**, **Căn lại vị trí** |
| **Hết bài** | Bảng kết quả + **Chơi lại** / **Chọn bài khác** |
| **Gỡ lỗi** (góc dưới trái) | Số gói UDP/giây kèm độ trễ pipeline (`~xx ms`), có thấy người không, trạng thái căn mốc, độ lệch ngang, đang cúi/trên không, sự kiện gần nhất. Tắt bằng `Show Debug Hud` |
| **Camera** (góc dưới phải) | Trạng thái khởi động / lỗi + nút **Thử lại**, **Đổi camera** |

- **Thứ tự ưu tiên nạp beatmap:** (1) beatmap dựng sẵn nằm cạnh file nhạc hoặc trong `Songs/Beatmaps/` (`<tên>_<độ_khó>.cbm/.json`, `<tên>_beatmap.cbm/.json`) $\rightarrow$ (2) beatmap nén `.cbm` đã lưu trong `BeatmapCache/` (khoá SHA-256 theo tên + kích thước + mtime + độ khó; tự xoá nếu file hỏng) $\rightarrow$ (3) tự chạy Python tách nhịp rồi lưu cache `.cbm`.
- Nhạc được nạp bằng `UnityWebRequestMultimedia` (chuẩn hoá đường dẫn tuyệt đối + mã hoá URI nên chịu được đường dẫn tương đối, khoảng trắng và tiếng Việt; tự `Destroy` clip cũ khi đổi bài tránh rò rỉ bộ nhớ). Khi có màn chọn bài, chế độ tự sinh vật cản ngẫu nhiên (`autoSpawn`) tự tắt. Camera đã chọn và tuỳ chọn "Xem camera" được ghi nhớ.

---

## 9. Cài đặt, chạy và đóng gói

### 9.1 Môi trường Python (máy phát triển)

> **MediaPipe yêu cầu Python 3.11 hoặc 3.12** trên Windows. Tạo venv tên `venv_mediapipe` ngay trong thư mục dự án (Unity tự tìm theo tên này).

```bash
py -3.11 -m venv venv_mediapipe          # hoặc py -3.12
venv_mediapipe\Scripts\activate
pip install -r requirements.txt
```

### 9.2 Chạy trong Unity Editor (Unity 6)

1. Mở thư mục `Unity/` bằng Unity Hub, mở scene `Assets/Scenes/SampleScene`.
2. Bấm **Play**. Game tự chạy `action_server.py` bằng python trong `venv_mediapipe` (góc dưới phải hiện trạng thái camera, lần đầu ~10–20 s).
3. Màn **CHỌN BÀI HÁT**: bấm **Hiệu chỉnh độ trễ** một lần, rồi chọn bài và độ khó. Đợi phân tích, nhạc bắt đầu sau ~3,5 s chuẩn bị; lúc "Chuẩn bị" hãy đứng yên giữa khung hình để căn mốc vị trí.

Vẫn có thể tự chạy `python action_server.py --show` trước khi bấm Play (để xem chỉ số nhận diện); game nhận ra và không chạy thêm. Tuỳ chọn: `--cam 1`, `--backend dshow` (lỗi `grabFrame` trên Windows), `--variant lite` (máy yếu), `--width/--height/--fps/--mjpg`, `--mincutoff`, `--beta`, `--move-scale`.

### 9.3 Các component trong scene

| GameObject | Component | Ghi chú |
|---|---|---|
| Nhân vật (Humanoid + Animator) | `CharacterController`, `PlayerActionController`, `PoseRetargeter` | Kéo `NetworkManager` vào ô **Receiver**; Rig phải là **Humanoid**; `CharacterController.Center = (0, 1, 0)` khớp mặt sàn |
| `NetworkManager` | `UdpActionReceiver` | Cổng 5065 |
| `GameManager` | `ObstacleSpawner`, `ScoreManager`, `RhythmConductor`, `SongSelector` | `ObstacleSpawner`: kéo nhân vật vào **Player**; `RhythmConductor`: kéo `GameManager` vào **Spawner** |
| (tự thêm khi chạy) | `ActionServerLauncher`, `LatencyCalibrator` | `SongSelector` tự thêm nếu scene chưa có; gắn tay vào scene nếu muốn chỉnh tham số trong Inspector |
| Mặt sàn | Plane/Terrain có Collider | Để nhân vật không rơi |

Không cần điền đường dẫn Python: `GameTools.cs` tự tìm `venv_mediapipe` và các file `.py` ở thư mục dự án (ô **Python Exe**, **Script Path** chỉ cần khi để ở chỗ khác). Để **trống** ô Music và Beatmap Json trên `RhythmConductor` (nếu điền, nó tự chạy bài đó thay vì hiện màn chọn bài). Nếu nút trên màn hình không bấm được, vào *Project Settings → Player → Active Input Handling* chọn **Both**.

### 9.4 Đóng gói thành một ứng dụng

Xem chi tiết trong [`HUONG_DAN_DONG_GOI.md`](HUONG_DAN_DONG_GOI.md). Tóm tắt:

1. Bấm đúp **`build_tools.bat`**: đóng gói `tools_main.py` (+ `action_server.py`, `beatmap_generator.py`, 2 model pose) bằng PyInstaller theo `game_tools.spec` thành `dist\GameTools\GameTools.exe` (~750 MB). Chạy lại khi sửa file `.py`.
2. Unity: *File → Build Profiles → Windows → Build*. `Assets/Editor/CopyGameToolsPostBuild.cs` tự chép `GameTools\` và toàn bộ kho nhạc mẫu từ `Unity\Songs\` (kèm beatmap dựng sẵn `.cbm`/`.json` nếu có) vào cạnh file `.exe`.
3. Nén cả thư mục build để gửi. Người chơi bấm đúp file `.exe`, chơi ngay bài có sẵn hoặc bấm **`＋ Thêm bài...`** trong game.

Dữ liệu ghi được (model tải thêm, cache numba giúp lần tách nhịp sau nhanh hơn) nằm ở `%LOCALAPPDATA%\CameraRhythmGame`; cache beatmap nén `.cbm` lưu tại `Application.persistentDataPath/BeatmapCache`. Nên đổi *Project Settings → Player → Product Name* (đang là "My project (1)") **trước** lần chơi đầu tiên, vì `PlayerPrefs` (độ trễ đã đo, kỷ lục) lưu theo tên này.

### 9.5 Tạo beatmap thủ công (không cần Unity)

```bash
python beatmap_generator.py bai_hat.wav --difficulty normal --plot phan_tich.png
python beatmap_generator.py bai_hat.wav -o bai_hat_normal.cbm --difficulty normal   # xuất nén CBM1 (mặc định)
python beatmap_generator.py bai_hat.wav -o bai_hat_normal.json --format json        # xuất JSON thuần
python beatmap_generator.py bai_hat.wav --pace 1.3 --seed 7                         # dày hơn, kiểu sắp xếp khác
python beatmap_generator.py bai_hat.wav --legacy                                    # bộ sinh cũ để so sánh
```

`--plot` xuất biểu đồ dạng sóng, onset, beat, vị trí vật cản, đường cường độ và **ranh giới các đoạn** (vạch đứt), tiện đưa vào báo cáo. Cuối mỗi lần chạy in thống kê: số vật từng loại, dung lượng trước/sau nén CBM1, khoảng cách min/trung bình/max, số lần dùng từng motif.

### 9.6 Cấu trúc thư mục

```
CS232-rhymth_interactive_game/
├── README.md
├── HUONG_DAN_DONG_GOI.md          # các bước build thành 1 ứng dụng
├── action_server.py               # webcam -> MediaPipe -> lọc -> nhận diện -> UDP (kèm ts)
├── beatmap_generator.py           # nhạc -> beat, đoạn bài -> beatmap kiểu osu! + nén CBM1 (.cbm)
├── tools_main.py                  # điểm vào chung: "pose" | "beatmap" (để đóng gói)
├── game_tools.spec                # cấu hình PyInstaller
├── build_tools.bat                # đóng gói -> dist/GameTools/GameTools.exe
├── requirements.txt
├── pose_landmarker_full.task      # model MediaPipe Pose (đi kèm bản build)
├── pose_landmarker_lite.task
├── venv_mediapipe/                # (không đưa lên git) môi trường Python
├── dist/, build/                  # (không đưa lên git) kết quả đóng gói
└── Unity/
    ├── Songs/                     # kho nhạc lưu trữ (tự chép vào bản build)
    └── Assets/
        ├── Scenes/SampleScene.unity
        ├── Player_control/
        │   ├── UdpActionReceiver.cs      # nhận UDP (thread nền, bù trễ động theo ts)
        │   ├── ActionServerLauncher.cs   # tự chạy/tắt phần nhận dạng tư thế, trạng thái camera
        │   ├── GameTools.cs              # chọn python (Editor) hay GameTools.exe (bản build)
        │   ├── PoseRetargeter.cs         # xoay xương Humanoid 3D, xoay thân (yaw)
        │   └── PlayerActionController.cs # vị trí tuyệt đối, nhảy, cúi, đấm, đá, HUD gỡ lỗi
        ├── Spawner/
        │   ├── RhythmConductor.cs        # đồng hồ bài nhạc dspTime, sinh vật cản, bảng kết quả
        │   ├── ObstacleSpawner.cs        # sinh vật cản, hàng đợi chưa chấm, vạch chỉ dẫn sàn
        │   ├── Obstacle.cs               # chuyển động + chấm PERFECT/GREAT/GOOD/MISS
        │   ├── ObstacleType.cs           # 5 loại vật cản
        │   ├── BeatmapCodec.cs           # mã hoá/giải mã beatmap nén CBM1 (.cbm) & JSON
        │   ├── ScoreManager.cs           # điểm, combo, accuracy, hạng, kỷ lục, tổng hợp SFX
        │   ├── LatencyCalibrator.cs      # đo độ trễ bằng metronome (đồng nhất packetAge & audioOffset)
        │   └── SongSelector.cs           # kho nhạc Songs, chọn/thêm/xoá/tìm bài, cache .cbm
        └── Editor/
            └── CopyGameToolsPostBuild.cs # chép GameTools và kho nhạc Songs vào bản build
```

---

## 10. Bảng tham số tinh chỉnh

| Muốn chỉnh | Tham số | Nơi chỉnh |
|---|---|---|
| Còn rung khi đứng yên / chuyển động bị trễ | `--mincutoff` giảm (0,8) / `--beta` tăng (0,4) | `action_server.py` |
| Cúi / đấm / đá / nhảy quá dễ hoặc khó | `crouch_enter/exit`, `punch_forward`, `kick_lift`, `jump_speed` trong `EventClassifier` (xem giá trị thật bằng `--show`) | `action_server.py` |
| Máy yếu, nhận dạng chậm | `Model Variant = lite` | `ActionServerLauncher` |
| Sai camera | Nút **Đổi camera**, hoặc `Camera Index` | Menu / `ActionServerLauncher` |
| Nhân vật đi lệch nhiều / ít so với người thật | `Lateral Gain`, `Depth Gain` (mặc định 0 giữ đúng mặt phẳng Z) | `PlayerActionController` |
| Nhân vật bám vị trí giật / trễ | `Position Smoothing` | `PlayerActionController` |
| Phạm vi di chuyển | `Max Lateral Offset`, `Max Depth Offset` | `PlayerActionController` |
| Nhân vật đi ngược chiều | `Flip X/Z` | `PlayerActionController` |
| Nhân vật giơ nhầm tay | `Flip X/Y/Z` | `PoseRetargeter` |
| Bị trúng oan / chấm lệch thời gian | Chạy **Hiệu chỉnh độ trễ**; hoặc `Judge Latency` | Menu / `ObstacleSpawner` |
| Khắt khe hơn / dễ hơn | `Perfect Window`, `Great Window`, `Late Window`, `Jump Window`, `Dodge Threshold`, `Crouch Grace`, `Punch Reach`, `Punch Lead` | `ObstacleSpawner` |
| Vật bay nhanh/chậm, thời gian nhìn thấy trước | `speed`, `Speed Follows Music`, `leadTime` | `ObstacleSpawner` |
| Bật/tắt vạch chỉ dẫn trên sàn | `Show Floor Guides` | `ObstacleSpawner` |
| Bật/tắt hoặc chỉnh âm lượng SFX phản hồi | `Enable Sfx`, `Sfx Volume` | `ScoreManager` |
| Bật/tắt cache beatmap nén `.cbm` | `Use Beatmap Cache` | `SongSelector` |
| Nhạc lệch vật cản | `Audio Offset` | `RhythmConductor` |
| Không muốn căn mốc vị trí đầu mỗi bài | `Recalibrate On Start` | `RhythmConductor` |
| Vật cản dày/thưa toàn bài | `--pace` (> 1 dày hơn) | `beatmap_generator.py` |
| Định dạng xuất beatmap (`.cbm` nén / `.json`) | `--format cbm\|json\|auto` | `beatmap_generator.py` |
| Độ khó (sàn, nốt lệch nhịp, số vật/ô nhịp...) | `DIFFICULTY`, `DIFFICULTY2` | `beatmap_generator.py` |
| Thời gian tối thiểu giữa các động tác | `_base_gap` | `beatmap_generator.py` |
| Mẫu nhịp điệu / motif | `RHYTHMS`, `MOTIFS` | `beatmap_generator.py` |
| Kiểu sắp xếp khác từ cùng bài | `--seed` | `beatmap_generator.py` |
| Ẩn ô gỡ lỗi | `Show Debug Hud` | `PlayerActionController` |

---

## 11. Kết quả kiểm thử

> **Lưu ý:** các số dưới đây đo trên **dữ liệu tổng hợp** (tư thế giả lập theo tỉ lệ cơ thể người, bài nhạc do chương trình tạo có nhịp và cấu trúc biết trước), trên môi trường thử nghiệm, **không** phải webcam/máy chơi thật. Kết quả thực tế có thể khác; nên đo thêm độ trễ thật trên webcam và bài nhạc thật khi thuyết trình.

**Nhận diện động tác** (tư thế giả lập: thân 0,5 m, đùi/cẳng chân 0,42 m, tay 0,54 m):

| Tư thế | Bộ nhận diện cũ (khoảng cách 3D) | Bộ hiện tại (hướng chi + lọc nhanh) |
|---|---|---|
| Đứng thẳng | báo **"đá"** (sai: hông–mắt cá ≈ 1,7 thân > ngưỡng 1,15) | không có sự kiện |
| Squat sâu (gập đùi 80°) | không nhận ra cúi | **cúi** |
| Cúi sâu khuất đầu gối khỏi mép dưới ảnh | bị tắt nhầm thành đứng | **cúi** (nhờ dự phòng độ hạ vai) |
| Đấm thẳng ra trước / đấm 2 tay giữ yên | không nhận ra / nổ thêm đấm ảo sau 0,35 s | **đấm** (đúng 1 sự kiện) |
| Nhiễu đột biến 1 khung hình trên trục Z | có thể báo đấm giả | bị lọc bỏ |
| Nhấc chân đá | đá | đá |
| Nhảy (kể cả có chùng gối lấy đà), ở 30 và 15 FPS | nhận ra (dễ sót khi chùng gối) | nhận ra ổn định, kiểm tra visibility |
| Đứng dậy nhanh sau khi cúi | — | không bị tính là nhảy |

Log Unity của các phiên chơi trước khi sửa cũng cho thấy **mọi vật cản đều bị trúng**, phù hợp với các lỗi này và lỗi nhảy (truyền vận tốc vào `CharacterController.Move` thay vì độ dịch, nhân vật bay ~6 m mỗi khung).

**Dò nhịp** (3 mức BPM 97/120/140, có và không có hi-hat trái nhịp):

| | `hop=512`, chưa chọn pha | `hop=256`, chọn pha, canh theo bass |
|---|---|---|
| Khoảng cách beat (thật 0,500 s) | 0,511 s (117,5 BPM) | 0,499–0,500 s |
| Độ lệch so với trống bass | ~195–290 ms (≈ nửa nhịp) | trung bình **5 ms**, lớn nhất 10–23 ms |
| Beat ở đoạn intro nhỏ | bị bỏ (do `trim`) | gần đủ (96–97/97; 119–120/120) |

**Bộ sinh beatmap** (bài tổng hợp 100 s, 110 BPM: intro / verse / chorus / break / chorus):

| | Bộ cũ (`--legacy`) | Bộ mới (trước tối ưu motif) | Bộ hiện tại (`pick_fitting_motif`) |
|---|---|---|---|
| Số vật cản (Dễ / Vừa / Khó) | 60 (Vừa) | 59 (Vừa) | 56 / 65 / 85 |
| Nhận ra cấu trúc bài | không | có (lặp motif theo đoạn) | có (kể cả khi `beat_frames[0] = 0`) |
| Vi phạm thời gian tối thiểu `min_gap` | không kiểm tra | **0** | **0** (cả 3 mức khó) |
| Tỉ lệ bị phá motif vì không kịp thời gian (`fix`) | — | ~20% (Dễ, Vừa), 12% (Khó) | **1,8%** (Dễ), **1,5%** (Vừa), **11,8%** (Khó) |

**Nén Beatmap chuẩn `CBM1` (`.cbm`)** (đo trực tiếp trên bài tổng hợp 125 BPM, kiểm chứng giải mã round-trip):

| Bài nhạc | Độ khó | Số vật cản | JSON thuần | JSON + GZip | **CBM1 (`.cbm`)** | Sai số nhịp | Sai số đặc trưng |
|---|---|---:|---:|---:|---:|---:|---:|
| 100 s (209 beat) | `easy` | 69 | 10.865 B | 2.154 B (-80,2%) | **461 B (-95,8%)** | **0,0 ms** | ≤ 0,002 |
| 100 s (209 beat) | `normal` | 70 | 10.966 B | 2.225 B (-79,7%) | **511 B (-95,3%)** | **0,0 ms** | ≤ 0,002 |
| 100 s (209 beat) | `hard` | 91 | 13.771 B | 2.489 B (-81,9%) | **611 B (-95,6%)** | **0,0 ms** | ≤ 0,002 |
| 240 s (501 beat) | `easy` | 178 | 27.948 B | 4.469 B (-84,0%) | **854 B (-96,9%)** | **0,0 ms** | ≤ 0,002 |
| 240 s (501 beat) | `normal` | 178 | 27.924 B | 4.598 B (-83,5%) | **940 B (-96,6%)** | **0,0 ms** | ≤ 0,002 |
| 240 s (501 beat) | `hard` | 221 | 33.748 B | 5.179 B (-84,7%) | **1.165 B (-96,5%)** | **0,0 ms** | ≤ 0,002 |

**Thời gian tách nhịp:** bài 90 s: 9,1 s → 2,8 s nhờ dùng chung STFT (beatmap giống hệt); bài 4 phút: ~4,7 s. Bản đóng gói: lần đầu ~9 s (numba biên dịch), các lần sau ~3 s; các lần chọn lại bài cũ từ cache `.cbm` vào chơi tức thì.

---

## 12. Hạn chế đã biết

**Về video / tư thế**
- Ước lượng từ **camera đơn**: vị trí suy ra từ bề rộng vai chỉ là **gần đúng** (chưa hiệu chuẩn camera riêng từng máy). Khi người chơi **xoay người**, vai thu hẹp trên ảnh nên vị trí bị méo; nên đứng thẳng mặt vào camera.
- Độ sâu $z$ của MediaPipe nhiễu hơn $x, y$, nên nhận diện đấm (vươn tay về phía camera) có thể cần chỉnh ngưỡng; đấm sang ngang chưa được tính.
- Chưa mô phỏng xoay dọc trục xương (cẳng tay, cổ tay); bàn tay, bàn chân, đầu chưa điều khiển. Chỉ nhận diện **một người**; ngưỡng cố định, chưa tự thích nghi theo từng người.

**Về âm thanh**
- Dò nhịp giả định tempo gần đều; nhạc đổi nhịp liên tục hoặc không có trống rõ có thể dò kém (lỗi hay gặp: BPM gấp đôi hoặc một nửa).
- Pha ô nhịp và phân đoạn bài giả định **4/4** và dựa trên âm sắc; nhạc 3/4, nhạc ít thay đổi âm sắc có thể chia đoạn sai.
- Các hằng số của bộ sinh (`_base_gap`, `DIFFICULTY2`, `RHYTHMS`, `MOTIFS`) là ước lượng, có thể tinh chỉnh thêm theo trải nghiệm người chơi thật.
- File `.mp3` có độ trễ giải mã cố định tuỳ bộ mã hoá; bù bằng `Audio Offset`.

**Về hệ thống**
- Độ trễ còn lại đo bằng `LatencyCalibrator` (sau khi đã tách độ trễ suy luận `packetAge`) vẫn gồm chung độ trễ driver webcam và thói quen phản ứng của người chơi.
- Bản đóng gói nặng (~750 MB) vì kèm MediaPipe, OpenCV, librosa; mới làm cho Windows.
- Giao diện dùng IMGUI nên đơn giản; có thể thay bằng UI Canvas (TextMeshPro).

**Hướng phát triển:** hiệu chỉnh camera, bù xoay người khi tính vị trí, ngưỡng thích nghi theo từng người, đấm theo nhiều hướng, đóng gói cả bài + beatmap kiểu `.crg` (ZIP), giao diện Canvas, chạy ước lượng tư thế ngay trong Unity (Unity Inference Engine) để bỏ phần Python.

---

## 13. Tài liệu tham khảo

1. Casiez, G., Roussel, N., Vogel, D. *1€ Filter: A Simple Speed-based Low-pass Filter for Noisy Input in Interactive Systems.* CHI 2012.
2. Ellis, D. P. W. *Beat Tracking by Dynamic Programming.* Journal of New Music Research, 36(1), 2007.
3. Bazarevsky, V. et al. *BlazePose: On-device Real-time Body Pose Tracking.* arXiv:2006.10204, 2020.
4. McFee, B. et al. *librosa: Audio and Music Signal Analysis in Python.* Proceedings of the 14th Python in Science Conference, 2015.
5. Google. *MediaPipe Pose Landmarker.* https://ai.google.dev/edge/mediapipe/solutions/vision/pose_landmarker
6. librosa documentation: `librosa.segment.agglomerative`, `librosa.feature.mfcc`, `librosa.onset.onset_detect`. https://librosa.org/doc/
7. osu! wiki. *Accuracy* và *Score* (cách tính điểm và hạng). https://osu.ppy.sh/wiki/
8. PyInstaller documentation. https://pyinstaller.org/
9. Unity Technologies. *AudioSettings.dspTime*, *UnityWebRequestMultimedia*, *CharacterController*, *IPostprocessBuildWithReport* (Unity Manual / Scripting API).
