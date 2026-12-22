"""
Beatmap Generator - phân tích 1 file nhạc bằng librosa, tính nhịp độ (BPM), vị trí
từng nhịp (beat) và đặc trưng âm thanh tại mỗi nhịp, rồi sinh "beatmap" JSON:
danh sách chướng ngại vật kèm thời điểm chúng phải chạm người chơi.

Quy trình xử lý tín hiệu:
  1. Đọc âm thanh, đưa về mono, tần số lấy mẫu 22.05 kHz.
  2. Onset strength envelope (độ tăng năng lượng phổ theo thời gian) -> dò nhịp
     bằng quy hoạch động (librosa.beat.beat_track) -> tempo (BPM) + thời điểm từng beat.
     Dò nhịp dễ bị "nhầm pha" (bám vào tiếng hi-hat trái nhịp thay vì trống bass), nên
     thêm bước chọn pha: so sánh lưới beat với lưới lệch nửa nhịp, giữ lưới nào có
     năng lượng bass (< 150 Hz) tăng đột ngột mạnh hơn, rồi canh từng beat vào đỉnh bass gần nhất.
  3. Trích đặc trưng quanh mỗi beat:
       - RMS (năng lượng)          -> độ "mạnh" của nhịp
       - Spectral centroid (độ sáng) -> nhạc trầm hay chói tại nhịp đó
     rồi đổi sang thứ hạng phần trăm (0..1) để không phụ thuộc âm lượng bản thu.
  4. Nhịp độ vật cản bám theo nhạc: dựng đường cong "cường độ" (độ to kết hợp độ dày của nhịp),
     rồi khoảng cách giữa 2 vật cản co giãn liên tục theo đường cong đó (êm -> thưa, dồn dập ->
     dày), có tính BPM và sàn tối thiểu để người chơi kịp phản ứng. Tốc độ bay của vật cũng
     thay đổi nhẹ theo cường độ (speed_mult).
  5. Loại chướng ngại vật: mỗi loại có "điểm hợp" với âm thanh tại mốc đó (to/nhỏ, chói/trầm,
     dứt khoát/êm), cộng cơ chế đa dạng (phạt dùng lặp, thưởng loại đang thiếu, nhiễu nhỏ có
     hạt giống cố định) để cả bài dùng đủ 5 loại mà không lặp theo chu kỳ cứng nhắc.

Cài đặt (trong venv Python 3.11/3.12):
    pip install librosa soundfile matplotlib

Chạy:
    python beatmap_generator.py song.wav -o song_beatmap.json --difficulty normal --plot song.png
"""

import argparse
import gzip
import json
import os
import struct
import sys
import time
import zlib

import numpy as np
import librosa

# Khi Unity chạy script này và đọc đầu ra qua pipe, Python trên Windows mặc định dùng
# bảng mã cục bộ (cp1252) -> in tiếng Việt bị lỗi. Ép UTF-8 để Unity đọc đúng.
for _s in (sys.stdout, sys.stderr):
    try:
        _s.reconfigure(encoding="utf-8")
    except Exception:
        pass


def stage(msg):
    """Báo tiến trình cho Unity (dòng bắt đầu bằng [STAGE] sẽ được hiển thị trên màn hình chọn bài)."""
    print(f"[STAGE] {msg}", flush=True)

TYPES = ["Jump", "Crouch", "DodgeLeft", "DodgeRight", "PunchWall"]

# difficulty -> (gap_min, gap_max, floor): khoảng cách (giây) giữa 2 vật cản liên tiếp.
#   Đoạn nhạc dồn dập nhất -> gap_min, đoạn êm nhất -> gap_max, nội suy mượt ở giữa.
#   floor là sàn tuyệt đối để người chơi (qua webcam, có độ trễ) kịp làm xong động tác trước vật kế tiếp.
DIFFICULTY = {
    "easy":   (1.8, 4.2, 1.4),
    "normal": (1.2, 3.4, 1.0),
    "hard":   (0.85, 2.2, 0.8),
}


def percentile_rank(x):
    """Đổi mảng giá trị sang thứ hạng 0..1 (xử lý đồng hạng bằng trung bình thứ hạng, không lệch theo vị trí)."""
    x = np.asarray(x, dtype=float)
    n = len(x)
    if n <= 1:
        return np.zeros_like(x)
    order = np.argsort(x, kind="mergesort")
    sorted_x = x[order]
    ranks = np.empty(n, dtype=float)
    i = 0
    while i < n:
        j = i + 1
        while j < n and sorted_x[j] == sorted_x[i]:
            j += 1
        ranks[order[i:j]] = 0.5 * (i + j - 1)
        i = j
    return ranks / (n - 1)


def bass_onset(S, sr, n_fft=2048, cutoff_hz=150.0):
    """Độ tăng đột ngột năng lượng dải bass (<150 Hz) theo thời gian - dấu hiệu của tiếng trống bass.
    S: phổ biên độ |STFT| đã tính sẵn (dùng chung với onset/centroid, không tính lại)."""
    freqs = librosa.fft_frequencies(sr=sr, n_fft=n_fft)
    low = S[freqs < cutoff_hz].sum(axis=0)
    return np.maximum(0.0, np.diff(low, prepend=low[0]))


def grid_score(times, env, hop, sr, win_s=0.05):
    """Điểm trung bình của env tại các mốc thời gian (lấy đỉnh trong cửa sổ +-win_s)."""
    frames = librosa.time_to_frames(times, sr=sr, hop_length=hop)
    w = max(1, int(round(win_s * sr / hop)))
    vals = [env[max(0, f - w): f + w + 1].max() for f in frames if 0 <= f < len(env)]
    return float(np.mean(vals)) if vals else 0.0


def align_beats(beat_times, env, hop, sr, duration):
    """Chọn đúng pha (nhịp mạnh, không phải nhịp lơ lửng) rồi canh từng beat vào đỉnh bass gần nhất."""
    if len(beat_times) < 4:
        return beat_times
    period = float(np.median(np.diff(beat_times)))

    shifted = beat_times + period / 2.0
    shifted = shifted[shifted < duration]
    # Chỉ đổi pha khi lưới lệch nửa nhịp rõ ràng mạnh hơn (tránh đổi nhầm ở nhạc không có bass rõ)
    if len(shifted) >= 4 and grid_score(shifted, env, hop, sr) > 1.3 * grid_score(beat_times, env, hop, sr):
        beat_times = shifted

    # Canh từng beat vào đỉnh bass gần nhất trong +-min(60ms, 20% chu kỳ)
    win = min(0.06, 0.2 * period)
    w = max(1, int(round(win * sr / hop)))
    # Dùng phân vị 95 thay vì env.max() để 1 tiếng nổ/drop duy nhất không làm hỏng ngưỡng canh của cả bài
    env_ref = float(np.percentile(env, 95)) if len(env) else 0.0
    snapped = []
    for t in beat_times:
        f = int(librosa.time_to_frames(t, sr=sr, hop_length=hop))
        lo, hi = max(0, f - w), min(len(env), f + w + 1)
        if hi > lo and env_ref > 0.0 and env[lo:hi].max() > 0.2 * env_ref:
            f = lo + int(np.argmax(env[lo:hi]))
        snapped.append(float(librosa.frames_to_time(f, sr=sr, hop_length=hop)))
    return np.array(sorted(set(snapped)))


def analyze(path, hop=256, sr=22050):
    # hop nhỏ -> ước lượng tempo mịn hơn (hop 512 chỉ phân giải được ~3 BPM ở 120 BPM)
    stage("Đọc và giải mã âm thanh")
    try:
        y, sr = librosa.load(path, sr=sr, mono=True)
    except Exception as e:
        raise RuntimeError(
            f"Không đọc được file âm thanh ({type(e).__name__}). "
            "Thử file .wav hoặc .ogg, hoặc cài ffmpeg nếu là .mp3"
        ) from e
    duration = len(y) / sr

    stage("Dò nhịp (onset + beat tracking)")
    # Tính STFT ĐÚNG 1 LẦN rồi dùng chung cho onset, bass và centroid (bản cũ tính 3 lần với cùng tham số).
    # Kết quả giống hệt bản cũ (đã kiểm tra sai khác = 0), chỉ nhanh hơn.
    n_fft = 2048
    S = np.abs(librosa.stft(y, n_fft=n_fft, hop_length=hop))
    mel = librosa.feature.melspectrogram(S=S ** 2, sr=sr, n_fft=n_fft)
    onset_env = librosa.onset.onset_strength(S=librosa.power_to_db(mel), sr=sr, hop_length=hop)
    mfcc = librosa.feature.mfcc(S=librosa.power_to_db(mel), n_mfcc=13)   # đặc trưng âm sắc để phân đoạn bài
    # trim=False: không cắt các beat đầu/cuối bài có onset yếu (intro nhẹ vẫn cần có nhịp để chơi)
    tempo, beat_frames = librosa.beat.beat_track(onset_envelope=onset_env, sr=sr, hop_length=hop, trim=False)
    bpm = float(np.atleast_1d(tempo)[0])
    beat_times = librosa.frames_to_time(beat_frames, sr=sr, hop_length=hop)

    stage("Chọn pha và canh beat theo năng lượng bass")
    bass_env = bass_onset(S, sr, n_fft)
    beat_times = align_beats(beat_times, bass_env, hop, sr, duration)
    beat_frames = librosa.time_to_frames(beat_times, sr=sr, hop_length=hop)
    if len(beat_times) >= 2:
        bpm = 60.0 / float(np.median(np.diff(beat_times)))  # BPM tinh chỉnh từ chính các beat đã canh

    stage("Trích đặc trưng âm thanh (năng lượng, độ chói)")
    rms = librosa.feature.rms(y=y, hop_length=hop)[0]
    centroid = librosa.feature.spectral_centroid(S=S, sr=sr)[0]

    # Giá trị đặc trưng quanh mỗi beat (trung bình cửa sổ +-3 frame ~ 35ms mỗi bên)
    def around(feature, frame, w=3):
        lo, hi = max(0, frame - w), min(len(feature), frame + w + 1)
        return float(np.mean(feature[lo:hi]))

    beat_rms = np.array([around(rms, f) for f in beat_frames])
    beat_centroid = np.array([around(centroid, f) for f in beat_frames])

    del S, mel  # giải phóng sớm (phổ của bài dài có thể vài trăm MB)
    # Onset (mọi tiếng "đập" nghe được, kể cả giữa 2 beat) - để canh nốt lệch nhịp vào đúng tiếng
    on_frames = librosa.onset.onset_detect(onset_envelope=onset_env, sr=sr, hop_length=hop, backtrack=False)
    onset_times = librosa.frames_to_time(on_frames, sr=sr, hop_length=hop)
    onset_strength = onset_env[on_frames] / (float(onset_env.max()) + 1e-9) if len(on_frames) else np.zeros(0)

    return {
        "mfcc": mfcc, "onset_times": onset_times, "onset_strength": onset_strength,
        "y": y, "sr": sr, "hop": hop, "duration": duration, "bpm": bpm,
        "onset_env": onset_env, "beat_frames": beat_frames, "beat_times": beat_times,
        "rms": rms, "centroid": centroid, "bass_env": bass_env,   # đặc trưng liên tục theo frame
        "energy": percentile_rank(beat_rms),          # 0..1
        "brightness": percentile_rank(beat_centroid),  # 0..1
    }


def intensity_curve(a, smooth_beats=9):
    """
    Đường cong "cường độ" 0..1 tại từng beat = độ to (RMS) kết hợp độ dày/dồn dập của nhịp
    (onset strength trung bình), tính trong cửa sổ +-1 giây rồi làm mượt ~2 ô nhịp.
    Chuẩn hoá theo từng bài (p10..p90); bài ít thay đổi to/nhỏ thì co biên độ lại về giữa,
    nên nhạc đều đều sẽ cho nhịp độ vật cản đều đều chứ không bị phóng đại.
    """
    bt = a["beat_times"]
    if len(bt) == 0:
        return np.zeros(0)
    loud = np.array([window_stat(a["rms"], t, a, 1.0, 1.0, np.mean) for t in bt])
    act = np.array([window_stat(a["onset_env"], t, a, 1.0, 1.0, np.mean) for t in bt])

    def norm01(x):
        p10, p90 = np.percentile(x, [10, 90])
        z = np.clip((x - p10) / (p90 - p10 + 1e-9), 0.0, 1.0)
        spread = (p90 - p10) / (p90 + p10 + 1e-9)              # biên độ động tương đối
        contrast = float(np.clip(spread / 0.30, 0.35, 1.0))
        return 0.5 + (z - 0.5) * contrast

    raw = 0.55 * norm01(loud) + 0.45 * norm01(act)
    k = np.hanning(smooth_beats + 2)[1:-1]
    k = k / k.sum()
    pad = smooth_beats // 2
    sm = np.convolve(np.pad(raw, pad, mode="edge"), k, mode="valid")
    return np.clip(sm[: len(raw)], 0.0, 1.0)


def select_times(a, difficulty, first_time, end_margin, pace=1.0):
    """
    Chọn beat nào có vật cản. Khoảng cách tới vật kế tiếp co giãn LIÊN TỤC theo cường độ nhạc:
        gap = gap_max - (gap_max - gap_min) * cường_độ     (êm -> thưa, dồn dập -> dày)
    nhân thêm hệ số theo BPM (nhạc nhanh -> nhịp độ nhanh hơn một chút), chia cho pace,
    rồi chặn dưới bởi sàn floor. Vật luôn rơi đúng vào 1 beat (lấy beat gần mốc mục tiêu nhất).
    """
    gmin, gmax, floor = DIFFICULTY[difficulty]
    beats, inten = a["beat_times"], a["intensity"]
    n = len(beats)
    tempo_f = float(np.clip((100.0 / max(a["bpm"], 1e-6)) ** 0.5, 0.75, 1.25))

    def gap_at(t):
        i = float(np.interp(t, beats, inten))
        return max(floor, (gmax - (gmax - gmin) * i) * tempo_f / max(pace, 1e-6))

    i0 = int(np.searchsorted(beats, first_time))
    if i0 >= n or float(beats[i0]) > a["duration"] - end_margin:
        return []
    chosen, last_t = [i0], float(beats[i0])
    while True:
        g0 = gap_at(last_t)
        g1 = gap_at(last_t + 0.5 * g0)        # nhìn trước nửa khoảng để vào đoạn mới thì đổi nhịp kịp
        target = last_t + 0.5 * (g0 + g1)
        lo = int(np.searchsorted(beats, last_t + floor - 1e-6))
        if lo >= n:
            break
        j = lo + int(np.argmin(np.abs(beats[lo:] - target)))
        if float(beats[j]) > a["duration"] - end_margin:
            break
        chosen.append(j)
        last_t = float(beats[j])
    return chosen


def window_stat(feature, t, a, pre, post, fn):
    """Thống kê (fn) của 1 đặc trưng theo frame trong cửa sổ [t-pre, t+post] giây."""
    f0 = int(librosa.time_to_frames(max(0.0, t - pre), sr=a["sr"], hop_length=a["hop"]))
    f1 = int(librosa.time_to_frames(t + post, sr=a["sr"], hop_length=a["hop"]))
    f0 = min(max(0, f0), len(feature) - 1)
    f1 = min(max(f0 + 1, f1), len(feature))
    return float(fn(feature[f0:f1]))


# Tham số cân bằng giữa "hợp âm thanh" và "đa dạng" khi chọn loại vật cản
TYPE_PARAMS = {
    "aff_scale": 1.5,    # nhân điểm hợp âm thanh (lớn -> bám nhạc hơn, đa dạng giảm)
    "noise": 0.20,       # độ lệch chuẩn nhiễu ngẫu nhiên có hạt giống
    "recent_n": 4,       # số lần chọn gần nhất bị xét "dùng lại"
    "recent_w": 0.30,    # mức phạt cho mỗi lần dùng lại trong recent_n
    "repeat_pen": 0.50,  # phạt khi trùng loại ngay liền trước
    "balance_w": 0.50,   # thưởng cho loại đang dùng ít hơn tỉ lệ mục tiêu
    "cycle_w": 0.45,     # phạt khi tiếp tục 1 chu kỳ lặp đang hình thành (giống k nấc trước, k=2..6)
}
# (Bộ giá trị này chọn bằng cách dò trên 3 bài nhạc thử x 3 mức khó x 3 seed, cân bằng giữa
#  độ đa dạng, mức lặp chu kỳ và việc loại vật cản còn bám theo âm thanh.)


def assign_types(times, a, rng):
    """
    Chọn loại chướng ngại vật cho từng mốc thời gian.

    Điểm của mỗi loại = mức "hợp" với âm thanh tại đó + 3 cơ chế đa dạng:
      - Hợp âm thanh (đặc trưng lấy trong cửa sổ quanh mốc, rồi đổi sang thứ hạng 0..1 giữa
        CHÍNH các mốc đã chọn, nên luôn trải đều dù các beat được chọn nghe giống nhau):
          PunchWall : to + dứt khoát (loud, attack cao)        -> "đập mạnh"
          Jump      : chói + dứt khoát (bright, attack cao)    -> "nảy lên"
          Crouch    : nhỏ + trầm (loud, bright thấp)           -> "lắng xuống"
          Dodge     : âm sắc trung bình; hướng theo độ chói đang tăng (phải) hay giảm (trái)
      - Phạt dùng lại loại vừa dùng gần đây (4 lần gần nhất) và phạt mạnh nếu trùng loại liền trước.
      - Thưởng cho loại đang dùng ít hơn tỉ lệ mục tiêu (cân bằng cả bài).
      - Nhiễu ngẫu nhiên nhỏ có hạt giống cố định (cùng bài + cùng seed -> cùng kết quả),
        để phá các chu kỳ lặp cứng nhắc mà vẫn tái lập được kết quả.
    """
    n = len(times)
    loud_raw = np.array([window_stat(a["rms"], t, a, 0.2, 0.2, np.mean) for t in times])
    bright_raw = np.array([window_stat(a["centroid"], t, a, 0.2, 0.2, np.mean) for t in times])
    attack_raw = np.array([window_stat(a["onset_env"], t, a, 0.08, 0.08, np.max) for t in times])

    loud = percentile_rank(loud_raw)
    bright = percentile_rank(bright_raw)
    attack = percentile_rank(attack_raw)
    delta = np.diff(bright_raw, prepend=bright_raw[0]) if n else bright_raw
    delta_eps = 0.05 * (np.std(delta) + 1e-9)

    target = {"Jump": 0.21, "Crouch": 0.21, "DodgeLeft": 0.21, "DodgeRight": 0.21, "PunchWall": 0.16}
    history, counts = [], {t: 0 for t in TYPES}

    for i in range(n):
        mid = 1.0 - 2.0 * abs(bright[i] - 0.5)                        # đỉnh ở âm sắc trung bình
        if abs(delta[i]) < delta_eps:
            go_right = bool(rng.random() < 0.5)                       # không rõ hướng -> ngẫu nhiên có hạt giống
        else:
            go_right = bool(delta[i] > 0)
        aff = {
            "PunchWall": 0.55 * loud[i] + 0.45 * attack[i],
            "Jump": 0.55 * bright[i] + 0.45 * attack[i],
            "Crouch": 0.60 * (1.0 - loud[i]) + 0.40 * (1.0 - bright[i]),
            "DodgeLeft": mid * (0.6 + 0.4 * (not go_right)),
            "DodgeRight": mid * (0.6 + 0.4 * go_right),
        }

        scores = {}
        for typ in TYPES:
            P = TYPE_PARAMS
            sc = P["aff_scale"] * aff[typ] + rng.normal(0.0, P["noise"])
            sc -= P["recent_w"] * history[-P["recent_n"]:].count(typ) # dùng nhiều gần đây -> bị phạt
            if history and history[-1] == typ:
                sc -= P["repeat_pen"]                                 # trùng liền trước -> phạt mạnh
            if typ == "PunchWall" and "PunchWall" in history[-2:]:
                sc -= 0.80                                            # tường không dồn liên tiếp
            if P["cycle_w"] > 0:
                # Vừa chọn loại giống k nấc trước => đang hình thành chu kỳ k. Chọn tiếp đúng loại
                # mà chu kỳ đó "mong đợi" (history[-k]) sẽ bị phạt -> phá lặp tuần tự.
                for lag in range(2, 7):
                    if len(history) > lag and history[-1] == history[-1 - lag] and typ == history[-lag]:
                        sc -= P["cycle_w"]
            share = counts[typ] / max(1, len(history))
            sc += P["balance_w"] * (target[typ] - share)              # thiếu so với mục tiêu -> được thưởng
            scores[typ] = sc

        pick = max(scores, key=scores.get)
        history.append(pick)
        counts[pick] += 1

    return history, loud, bright




# =====================================================================================
#  SINH BEATMAP KIỂU "OSU": pattern theo đoạn bài, nhịp điệu bám onset, có nghỉ / drop
# =====================================================================================
# Ý tưởng (khác bản cũ chỉ chọn "beat nào có vật" theo khoảng cách co giãn rồi gán loại gần như độc lập):
#   1. Chia bài thành các ĐOẠN (verse/chorus/...) bằng phân đoạn theo âm sắc (MFCC) và gom các đoạn nghe giống
#      nhau cùng "nhãn" -> các đoạn cùng nhãn dùng chung bộ mẫu chuyển động và nhịp điệu (điệp khúc có "riff" riêng).
#   2. Chia theo ô nhịp (4 beat, pha ô nhịp dò từ năng lượng bass). Mỗi ô nhịp chọn 1 MẪU NHỊP ĐIỆU (vị trí các
#      vật trong ô, gồm cả nốt lệch nửa nhịp) có số vật bám theo cường độ nhạc, ưu tiên mẫu trùng các onset thật,
#      rồi canh từng vật vào onset gần nhất.
#   3. Loại vật cản lấy từ các MOTIF (zigzag, pogo, limbo, jab, combo...) chạy xuyên các ô nhịp, đoạn nào dùng
#      motif nào, có biến tấu nhỏ. Cú nhấn mạnh (bass mạnh ở đầu ô nhịp, đoạn "drop") -> tường đấm.
#   4. Có "nhịp nghỉ" trước đoạn cao trào hơn và cú drop ngay đầu đoạn đó, như màn break trong osu.
#   5. Mọi cặp vật liên tiếp phải đủ thời gian để người chơi đổi động tác (bảng min_gap theo từng cặp loại).
DIFFICULTY2 = {
    #          nhân khoảng cách tối thiểu | sàn tuyệt đối (s) | nốt lệch nửa nhịp | số vật tối đa/ô nhịp | biến tấu | tỉ lệ tường tối đa
    "easy":   dict(gap=1.35, floor=0.90, eighth=False, max_level=2, mutate=0.08, punch=0.18),
    "normal": dict(gap=1.00, floor=0.55, eighth=True,  max_level=3, mutate=0.12, punch=0.22),
    "hard":   dict(gap=0.80, floor=0.42, eighth=True,  max_level=5, mutate=0.15, punch=0.25),
}

# Mẫu nhịp điệu trong 1 ô nhịp 4 beat (vị trí tính bằng beat; x.5 = nốt lệch nửa nhịp)
RHYTHMS = {
    0: [[]],
    1: [[0], [2], [1], [3], [0.5]],
    2: [[0, 2], [0, 1.5], [0, 2.5], [1, 3], [0, 3], [1, 2.5], [0.5, 2], [0, 1]],
    3: [[0, 1, 2], [0, 1.5, 3], [0, 2, 3], [0, 1, 3], [0, 1.5, 2.5], [0.5, 2, 3]],
    4: [[0, 1, 2, 3], [0, 0.5, 2, 3], [0, 1, 2, 2.5], [0, 1.5, 2, 3.5], [0, 1, 1.5, 3]],
    5: [[0, 0.5, 1, 2, 3], [0, 1, 2, 2.5, 3], [0, 0.5, 1, 1.5, 3]],
}

# Motif: chuỗi loại vật cản chạy tuần tự. energy = độ hợp với đoạn nhạc êm(0)/vừa(1)/dồn dập(2)
MOTIFS = {
    "sway":      (["DodgeLeft", "DodgeLeft", "DodgeRight", "DodgeRight"], (0, 1)),
    "limbo":     (["Crouch", "Crouch", "DodgeLeft", "Jump"], (0, 1)),
    "hop":       (["Jump", "Jump", "Jump", "Crouch"], (0, 1)),
    "stairs":    (["Crouch", "DodgeLeft", "Jump", "DodgeRight"], (0, 1, 2)),
    "zigzag":    (["DodgeLeft", "DodgeRight", "DodgeLeft", "DodgeRight"], (1, 2)),
    "pogo":      (["Jump", "Crouch", "Jump", "Crouch"], (1, 2)),
    "mirror":    (["DodgeLeft", "Jump", "DodgeRight", "Jump"], (1, 2)),
    "weave":     (["DodgeLeft", "Crouch", "DodgeRight", "Crouch"], (1, 2)),
    "jab":       (["PunchWall", "PunchWall", "Jump"], (2,)),
    "combo_a":   (["PunchWall", "Jump", "Crouch", "DodgeLeft"], (1, 2)),
    "combo_b":   (["DodgeRight", "Jump", "PunchWall", "Crouch"], (1, 2)),
    "heavy":     (["PunchWall", "Crouch", "DodgeRight", "PunchWall"], (2,)),
}


def _base_gap(a, b):
    """Thời gian tối thiểu (s, mức Vừa) để người chơi hoàn thành động tác a rồi làm tiếp động tác b."""
    if a == b:
        return {"Jump": 0.80, "Crouch": 0.55, "DodgeLeft": 0.55, "DodgeRight": 0.55, "PunchWall": 0.50}[a]
    dodge = ("DodgeLeft", "DodgeRight")
    if a in dodge and b in dodge:
        return 0.95                       # đổi bên: phải bước ~1 m
    if {a, b} == {"Jump", "Crouch"}:
        return 0.90                       # tiếp đất / đứng dậy
    if "Jump" in (a, b):
        return 0.70
    return 0.65


def min_gap(a, b, cfg, pace):
    return max(cfg["floor"], _base_gap(a, b) * cfg["gap"] / max(pace, 0.3) ** 0.5)


def estimate_bar_phase(a, beats_per_bar=4):
    """Beat nào là beat 1 của ô nhịp: pha có bass + onset mạnh nhất, lấy trung bình theo từng pha."""
    bt = a["beat_times"]
    if len(bt) < 2 * beats_per_bar:
        return 0
    bass = np.array([window_stat(a["bass_env"], t, a, 0.04, 0.04, np.max) for t in bt])
    ons = np.array([window_stat(a["onset_env"], t, a, 0.04, 0.04, np.max) for t in bt])
    score = 0.6 * percentile_rank(bass) + 0.4 * percentile_rank(ons)
    sums = [float(score[p::beats_per_bar].mean()) for p in range(beats_per_bar)]
    return int(np.argmax(sums))


def find_sections(a, label_thresh=0.6):
    """
    Phân đoạn bài theo âm sắc. Trả về (seg_id theo beat, nhãn theo beat). Các đoạn nghe giống nhau
    (khoảng cách đặc trưng trung bình nhỏ) nhận cùng nhãn.
    """
    n = len(a["beat_frames"])
    seg = np.zeros(n, dtype=int)
    lab = np.zeros(n, dtype=int)
    k = int(np.clip(round(a["duration"] / 20.0), 1, 8))
    if n < 16 or k < 2 or a.get("mfcc") is None:
        return seg, lab
    try:
        bf = np.asarray(a["beat_frames"], dtype=int)
        synced = librosa.util.sync(a["mfcc"], bf, aggregate=np.mean)
        # librosa.util.sync chỉ chèn mốc 0 ở đầu nếu bf[0] > 0; xử lý đúng cả khi beat đầu nằm ở frame 0
        start_col = 1 if (len(bf) > 0 and bf[0] > 0) else 0
        feat = synced[:, start_col:start_col + n]
        if feat.shape[1] != n:
            return seg, lab
        feat = (feat - feat.mean(axis=1, keepdims=True)) / (feat.std(axis=1, keepdims=True) + 1e-9)
        bounds = np.asarray(librosa.segment.agglomerative(feat, k))
        bounds = np.unique(np.concatenate([[0], bounds]))
    except Exception:
        return seg, lab
    seg = np.searchsorted(bounds, np.arange(n), side="right") - 1
    means, labels = [], []
    for s in range(len(bounds)):
        m = feat[:, seg == s].mean(axis=1) if np.any(seg == s) else np.zeros(feat.shape[0])
        found = None
        for j, mj in enumerate(means):
            if np.linalg.norm(m - mj) / np.sqrt(len(m)) < label_thresh:
                found = labels[j]
                break
        means.append(m)
        labels.append(found if found is not None else (max(labels) + 1 if labels else 0))
    lab = np.array([labels[s] for s in seg])
    return seg, lab


def beat_pos_time(bt, pos):
    """Đổi vị trí beat (số thực) sang giây, nội suy giữa các beat (ngoại suy bằng chu kỳ trung vị ở cuối)."""
    n = len(bt)
    i = int(np.floor(pos))
    if i < 0:
        med = float(np.median(np.diff(bt))) if n >= 2 else 0.5
        return float(bt[0] + pos * med)
    if i >= n - 1:
        med = float(np.median(np.diff(bt))) if n >= 2 else 0.5
        return float(bt[-1] + (pos - (n - 1)) * med)
    return float(bt[i] + (pos - i) * (bt[i + 1] - bt[i]))


def build_patterns(a, difficulty, first_time, end_margin, seed, pace):
    cfg = DIFFICULTY2[difficulty]
    gmin, gmax, _ = DIFFICULTY[difficulty]
    bt = a["beat_times"]
    n = len(bt)
    inten = a["intensity"]
    bar_len = 4
    phase = estimate_bar_phase(a, bar_len)
    seg, lab = find_sections(a)
    a["sections"] = seg
    a["section_labels"] = lab

    # Lớp cường độ của từng đoạn: êm(0) / vừa(1) / dồn dập(2) so với cả bài
    q_lo, q_hi = np.percentile(inten, [35, 65])
    seg_cls = {}
    for s in np.unique(seg):
        m = float(np.mean(inten[seg == s]))
        seg_cls[int(s)] = 0 if m < q_lo else (2 if m > q_hi else 1)

    # Motif cho từng NHÃN đoạn (cùng nhãn -> cùng bộ motif, theo hạt giống cố định)
    label_motifs = {}
    for L in np.unique(lab):
        L = int(L)
        m_L = float(np.mean(inten[lab == L]))
        cls = 0 if m_L < q_lo else (2 if m_L > q_hi else 1)
        pool = [name for name, (_, en) in MOTIFS.items() if cls in en]
        r = np.random.default_rng([seed, L, 11])
        r.shuffle(pool)
        label_motifs[L] = pool[:3]

    ps95 = float(np.percentile(a["onset_env"], 95)) + 1e-9
    ons_t = a["onset_times"]
    ons_s = a["onset_strength"]

    def strength(t):
        return min(1.3, window_stat(a["onset_env"], t, a, 0.06, 0.06, np.max) / ps95)

    def snap(t, period):
        """Canh vào onset đủ mạnh gần nhất (trong ±min(90 ms, 25% beat))."""
        if len(ons_t) == 0:
            return t
        win = min(0.09, 0.25 * period)
        j = int(np.searchsorted(ons_t, t))
        best, bd = t, win
        for c in (j - 1, j):
            if 0 <= c < len(ons_t) and ons_s[c] >= 0.2 and abs(ons_t[c] - t) <= bd:
                best, bd = float(ons_t[c]), abs(ons_t[c] - t)
        return best

    # ---------- Bước 1: thời điểm các vật theo từng ô nhịp ----------
    raw = []                        # dict(t, bar_pos, drop, sec, label)
    prev_tpl, prev_sec, bar_in_sec = None, -1, 0
    b0 = phase
    bar_starts = []
    while b0 + bar_len <= n:
        bar_starts.append(b0)
        b0 += bar_len

    for bi, b0 in enumerate(bar_starts):
        s = int(seg[b0]); L = int(lab[b0])
        if s != prev_sec:
            bar_in_sec, prev_tpl = 0, None
        is_section_start = (s != prev_sec) and prev_sec != -1
        drop = is_section_start and seg_cls[s] > seg_cls.get(prev_sec, 0)
        prev_sec = s
        t_bar = float(bt[b0])
        nxt = bar_starts[bi + 1] if bi + 1 < len(bar_starts) else None
        buildup = nxt is not None and int(seg[nxt]) != s and seg_cls.get(int(seg[nxt]), 0) > seg_cls[s]
        cur_bar = bar_in_sec
        bar_in_sec += 1

        if t_bar < first_time - 0.5 * (bt[min(b0 + 1, n - 1)] - bt[b0]) or t_bar > a["duration"] - end_margin:
            continue

        # Dùng beat_pos_time để ô nhịp cuối (b0 + bar_len == n) vẫn tính đủ 4 beat thay vì bị hụt còn 3 beat
        bar_dur = beat_pos_time(bt, b0 + bar_len) - float(bt[b0])
        period = bar_dur / bar_len
        i_bar = float(np.mean(inten[b0:b0 + bar_len]))
        gap_i = gmax - (gmax - gmin) * i_bar
        target = max(0.0, bar_dur / gap_i * pace)           # số vật mong muốn trong ô nhịp này

        rng = np.random.default_rng([seed, L, cur_bar % 4, 7])   # cùng nhãn đoạn + cùng vị trí -> cùng "riff"
        last_t = raw[-1]["t"] if raw else -1e9

        if buildup and rng.random() < 0.6:
            continue                                            # nghỉ trước cú drop

        weights, cands = [], []
        for level, tpls in RHYTHMS.items():
            if level > cfg["max_level"]:
                continue
            lw = float(np.exp(-0.5 * ((level - target) / 0.9) ** 2))
            lvl_cands, lvl_scores = [], []
            for tpl in tpls:
                if (not cfg["eighth"]) and any(abs(p - round(p)) > 1e-6 for p in tpl):
                    continue
                if drop and (0 not in tpl or level < 2):
                    continue
                times = [beat_pos_time(bt, b0 + p) for p in tpl]
                gaps = np.diff([last_t] + times) if times else [9.0]
                if len(times) and min(gaps) < cfg["floor"]:
                    continue
                st = float(np.mean([strength(t) for t in times])) if times else 0.0
                sc = (0.4 + st) ** 1.3 * (0.45 if tpl == prev_tpl else 1.0)
                lvl_cands.append(tpl)
                lvl_scores.append(sc)
            if lvl_cands:
                # Chia đều trọng số mức (lw) cho số mẫu hợp lệ để tránh thiên lệch về mức có nhiều mẫu hơn
                per_tpl = lw / len(lvl_cands)
                for tpl, sc in zip(lvl_cands, lvl_scores):
                    cands.append(tpl)
                    weights.append(per_tpl * sc)
        if not cands or sum(weights) <= 0:
            continue
        w = np.array(weights) / sum(weights)
        tpl = cands[int(np.searchsorted(np.cumsum(w), rng.random() * 0.999999))]
        prev_tpl = tpl

        for p in tpl:
            tt = snap(beat_pos_time(bt, b0 + p), period)
            if tt < first_time or tt > a["duration"] - end_margin:
                continue
            raw.append({"t": tt, "pos": p, "drop": bool(drop and p == 0), "sec": s, "label": L})

    raw.sort(key=lambda d: d["t"])

    # ---------- Bước 2: gán loại theo motif + cú nhấn + ràng buộc khả thi ----------
    times = [d["t"] for d in raw]
    if not times:
        return []
    loud = percentile_rank([window_stat(a["rms"], t, a, 0.2, 0.2, np.mean) for t in times])
    bright_raw = np.array([window_stat(a["centroid"], t, a, 0.2, 0.2, np.mean) for t in times])
    bright = percentile_rank(bright_raw)
    attack = percentile_rank([window_stat(a["onset_env"], t, a, 0.08, 0.08, np.max) for t in times])
    bass = percentile_rank([window_stat(a["bass_env"], t, a, 0.06, 0.06, np.max) for t in times])

    rng = np.random.default_rng([seed, 99])
    kept, counts = [], {t: 0 for t in TYPES}
    cur_sec, motif_i, motif_pos, cur_mname = None, 0, 0, None

    def pick_fitting_motif(names, start_k, prev_obj, prefer_idx):
        """Chọn motif trong bộ của nhãn đoạn ít vi phạm min_gap/trần tỉ lệ nhất với các mốc thời gian sắp tới.
        Khi hoà điểm vẫn ưu tiên đúng thứ tự prefer_idx để các đoạn cùng nhãn giữ nguyên riff lặp lại."""
        best_name, best_key = names[prefer_idx % len(names)], None
        n_kept = len(kept)
        for idx, name in enumerate(names):
            seq_cand = MOTIFS[name][0]
            violations = 0
            p_type = prev_obj["type"] if prev_obj is not None else None
            p_time = prev_obj["time"] if prev_obj is not None else None
            for step, typ in enumerate(seq_cand):
                rk = start_k + step
                if rk >= len(raw) or raw[rk]["sec"] != raw[start_k]["sec"]:
                    break
                t_cur = raw[rk]["t"]
                if p_type is not None and t_cur - p_time < min_gap(p_type, typ, cfg, pace):
                    violations += 1
                if typ == "PunchWall" and n_kept > 0 and counts[typ] / n_kept > cfg["punch"]:
                    violations += 1
                elif n_kept >= 8 and counts[typ] / n_kept > 0.30:
                    violations += 1
                p_type, p_time = typ, t_cur
            # Ưu tiên: ít vi phạm nhất -> không lặp motif vừa xong (nếu có >1 lựa chọn) -> đúng thứ tự prefer_idx
            key = (violations, 1 if (len(names) > 1 and name == cur_mname) else 0, (idx - prefer_idx) % len(names))
            if best_key is None or key < best_key:
                best_key, best_name = key, name
        return best_name

    for k, d in enumerate(raw):
        if d["sec"] != cur_sec:                      # đoạn mới: bắt đầu lại từ motif đầu tiên của nhãn đó
            cur_sec, motif_i, motif_pos, cur_mname = d["sec"], 0, 0, None
        names = label_motifs.get(d["label"]) or list(MOTIFS)[:1]
        if motif_pos == 0 or cur_mname not in MOTIFS:
            cur_mname = pick_fitting_motif(names, k, kept[-1] if kept else None, motif_i % len(names))
        mname = cur_mname
        seq = MOTIFS[mname][0]
        desired, tag = seq[motif_pos % len(seq)], mname

        mid = 1.0 - 2.0 * abs(bright[k] - 0.5)
        aff = {
            "PunchWall": 0.55 * loud[k] + 0.45 * attack[k],
            "Jump": 0.55 * bright[k] + 0.45 * attack[k],
            "Crouch": 0.60 * (1.0 - loud[k]) + 0.40 * (1.0 - bright[k]),
            "DodgeLeft": mid * (0.7 + 0.3 * rng.random()),
            "DodgeRight": mid * (0.7 + 0.3 * rng.random()),
        }

        if d["drop"]:
            desired, tag = "PunchWall", "drop"
        elif d["pos"] == 0 and loud[k] > 0.8 and bass[k] > 0.8 and rng.random() < 0.4:
            desired, tag = "PunchWall", "accent"
        elif bright[k] > 0.9 and attack[k] > 0.7 and rng.random() < 0.3:
            desired, tag = "Jump", "accent"
        elif len(kept) >= 8 and any(counts[x] / len(kept) < 0.14 for x in TYPES) and rng.random() < 0.35:
            desired = min(TYPES, key=lambda x: counts[x])      # cân bằng: loại nào đang quá ít thì được chen vào
            tag = "balance"
        elif rng.random() < cfg["mutate"]:
            if desired in ("DodgeLeft", "DodgeRight"):
                desired = "DodgeRight" if desired == "DodgeLeft" else "DodgeLeft"
            else:
                desired = max(TYPES, key=lambda x: aff[x] + rng.normal(0, 0.15))
            tag = mname + "~"

        # Thế chỗ khi loại mong muốn không kịp: né sang bên kia -> thử GIỮ nguyên bên đang đứng trước, rồi mới theo âm sắc
        rest = sorted((x for x in TYPES if x != desired), key=lambda x: -aff[x])
        if desired in ("DodgeLeft", "DodgeRight"):
            other = "DodgeRight" if desired == "DodgeLeft" else "DodgeLeft"
            rest.remove(other)
            rest.insert(0, other)
        order = [desired] + rest
        prev = kept[-1] if kept else None
        chosen = None
        for typ in order:
            if typ == "PunchWall" and tag not in ("drop",) and counts[typ] / max(1, len(kept)) > cfg["punch"]:
                continue
            if tag != "drop" and len(kept) >= 8 and counts[typ] / len(kept) > 0.30:
                continue                                # không để 1 loại chiếm quá 30% bài (vd. toàn né trái)
            if prev is not None and d["t"] - prev["time"] < min_gap(prev["type"], typ, cfg, pace):
                continue
            if len(kept) >= 3 and all(o["type"] == typ for o in kept[-3:]):
                continue                                # không quá 3 vật cùng loại liên tiếp
            chosen = typ
            if typ != desired:
                tag = "fix"
            break
        if chosen is None:
            continue
        # Chỉ tiến vị trí motif khi vật thật sự được giữ lại
        motif_pos += 1
        if motif_pos >= len(seq):
            motif_pos, motif_i = 0, motif_i + 1
        counts[chosen] += 1
        i_here = float(np.interp(d["t"], bt, inten))
        kept.append({
            "time": round(d["t"], 3), "type": chosen,
            "energy": round(float(loud[k]), 3), "brightness": round(float(bright[k]), 3),
            "intensity": round(i_here, 3),
            "speed_mult": round(0.85 + 0.40 * i_here, 3),
            "section": int(d["label"]), "pattern": tag,
        })
    return kept


def build_obstacles(a, difficulty, first_time, end_margin, seed=0, pace=1.0, legacy=False):
    a["intensity"] = intensity_curve(a)
    if not legacy and len(a["beat_times"]) >= 12:
        out = build_patterns(a, difficulty, first_time, end_margin, seed, pace)
        if out:
            return out
    chosen = select_times(a, difficulty, first_time, end_margin, pace)
    times = [float(a["beat_times"][i]) for i in chosen]
    rng = np.random.default_rng(seed)
    types, loud, bright = assign_types(times, a, rng)

    out = []
    for k, (t, typ) in enumerate(zip(times, types)):
        inten = float(np.interp(t, a["beat_times"], a["intensity"]))
        out.append({
            "time": round(t, 3), "type": typ,
            "energy": round(float(loud[k]), 3), "brightness": round(float(bright[k]), 3),
            "intensity": round(inten, 3),
            # Hệ số tốc độ bay của vật (Unity nhân với tốc độ gốc): đoạn dồn dập bay nhanh hơn, đoạn êm bay chậm hơn.
            # Vật vẫn chạm người chơi đúng giờ - chỉ khác độ "lao tới" nhìn thấy.
            "speed_mult": round(0.85 + 0.40 * inten, 3),
        })
    return out


def save_plot(a, obstacles, path):
    import matplotlib
    matplotlib.use("Agg")
    import matplotlib.pyplot as plt

    t = librosa.times_like(a["onset_env"], sr=a["sr"], hop_length=a["hop"])
    fig, ax = plt.subplots(2, 1, figsize=(14, 6), sharex=True)
    ax[0].plot(np.arange(len(a["y"])) / a["sr"], a["y"], lw=0.4, color="#4a6")
    ax[0].set_ylabel("Dạng sóng")
    ax[1].plot(t, a["onset_env"], lw=0.8, label="Onset strength")
    ax[1].vlines(a["beat_times"], 0, a["onset_env"].max(), color="r", alpha=0.25, label="Beat")
    colors = {"Jump": "gold", "Crouch": "c", "DodgeLeft": "orange", "DodgeRight": "m", "PunchWall": "gray"}
    for o in obstacles:
        ax[1].axvline(o["time"], color=colors[o["type"]], lw=2.2)
    if "intensity" in a:
        ax2 = ax[1].twinx()
        ax2.plot(a["beat_times"], a["intensity"], color="k", lw=1.8, label="Cường độ (điều khiển nhịp độ)")
        ax2.set_ylim(0, 1.05)
        ax2.set_ylabel("Cường độ 0..1")
        ax2.legend(loc="upper left")
    if "sections" in a:
        seg = a["sections"]
        for i in range(1, len(seg)):
            if seg[i] != seg[i - 1]:
                ax[1].axvline(a["beat_times"][i], color="k", ls="--", lw=1.2, alpha=0.6)
    ax[1].set_ylabel("Onset / beat / vật cản")
    ax[1].set_xlabel("Thời gian (s)")
    ax[1].legend(loc="upper right")
    fig.suptitle(f"BPM ~ {a['bpm']:.1f} | {len(a['beat_times'])} beat | {len(obstacles)} vật cản")
    fig.tight_layout()
    fig.savefig(path, dpi=110)
    plt.close(fig)


CBM_MAGIC = b"CBM1"
_DIFF_TO_CODE = {"easy": 0, "normal": 1, "hard": 2}
_CODE_TO_DIFF = {0: "easy", 1: "normal", 2: "hard"}
_TYPE_TO_CODE = {name: i for i, name in enumerate(TYPES)}


def _write_varint(buf, n):
    """Mã hoá số nguyên không âm theo chuẩn unsigned LEB128 (số nhỏ <128 chỉ tốn 1 byte)."""
    n = max(0, int(n))
    while True:
        b = n & 0x7F
        n >>= 7
        if n:
            buf.append(b | 0x80)
        else:
            buf.append(b)
            return


def _read_varint(data, pos):
    val, shift = 0, 0
    while True:
        if pos >= len(data):
            raise ValueError("Dữ liệu CBM bị cắt cụt khi đọc varint.")
        b = data[pos]
        pos += 1
        val |= (b & 0x7F) << shift
        if not (b & 0x80):
            return val, pos
        shift += 7
        if shift > 35:
            raise ValueError("Varint trong CBM không hợp lệ.")


def encode_cbm(beatmap):
    """
    Nén beatmap sang định dạng nhị phân CBM1 (Delta Encoding + Varint + Lượng tử hoá + SoA + GZip):
      - Thời điểm beats / obstacles: mã hoá sai phân (Delta) theo mili-giây + LEB128 -> KHÔNG mất mát độ chính xác nhịp (1 ms).
      - Loại vật cản: 1 byte (0..4) thay vì chuỗi tên.
      - Đặc trưng energy/brightness/intensity: lượng tử hoá 0..1 -> uint8 (0..255); speed_mult -> uint8 (bước 0,01).
      - Sắp xếp theo Structure-of-Arrays (SoA) để GZip (LZ77 + Huffman) nén tối đa chuỗi motif & đặc trưng biến thiên chậm.
      - Header 5 byte không nén: b"CBM1" + mã độ khó (giúp Unity kiểm tra độ khó tức thì không cần giải nén).
    """
    raw = bytearray()
    audio_b = str(beatmap.get("audio_file", "")).encode("utf-8")[:65535]
    raw += struct.pack("<H", len(audio_b))
    raw += audio_b

    diff = str(beatmap.get("difficulty", "normal"))
    diff_code = _DIFF_TO_CODE.get(diff, 255)
    raw.append(diff_code)
    if diff_code == 255:
        db = diff.encode("utf-8")[:65535]
        raw += struct.pack("<H", len(db))
        raw += db

    bpm_x100 = max(0, min(65535, int(round(float(beatmap.get("bpm", 0.0)) * 100.0))))
    dur_ms = max(0, min(0xFFFFFFFF, int(round(float(beatmap.get("duration", 0.0)) * 1000.0))))
    ana_cs = max(0, min(65535, int(round(float(beatmap.get("analysis_seconds", 0.0)) * 100.0))))
    seed = int(beatmap.get("seed", 0)) & 0xFFFFFFFF
    pace_x1000 = max(0, min(65535, int(round(float(beatmap.get("pace", 1.0)) * 1000.0))))
    raw += struct.pack("<HIHIH", bpm_x100, dur_ms, ana_cs, seed, pace_x1000)

    # Mảng beats: Delta Encoding (ms) + Varint
    beats = beatmap.get("beats") or []
    _write_varint(raw, len(beats))
    prev_ms = 0
    for t in beats:
        ms = max(0, int(round(float(t) * 1000.0)))
        d = max(0, ms - prev_ms)
        _write_varint(raw, d)
        prev_ms += d

    # Mảng obstacles: Structure-of-Arrays (SoA)
    obs = beatmap.get("obstacles") or []
    _write_varint(raw, len(obs))
    prev_ms = 0
    for o in obs:
        ms = max(0, int(round(float(o.get("time", 0.0)) * 1000.0)))
        d = max(0, ms - prev_ms)
        _write_varint(raw, d)
        prev_ms += d

    raw.extend(_TYPE_TO_CODE.get(o.get("type", "Jump"), 0) for o in obs)
    raw.extend(max(0, min(255, int(round(float(o.get("energy", 0.0)) * 255.0)))) for o in obs)
    raw.extend(max(0, min(255, int(round(float(o.get("brightness", 0.0)) * 255.0)))) for o in obs)
    raw.extend(max(0, min(255, int(round(float(o.get("intensity", 0.0)) * 255.0)))) for o in obs)
    raw.extend(max(0, min(255, int(round(float(o.get("speed_mult", 1.0)) * 100.0)))) for o in obs)

    gz = gzip.compress(bytes(raw), compresslevel=9, mtime=0)
    return CBM_MAGIC + bytes([diff_code]) + gz


def decode_cbm(blob):
    """Giải mã file beatmap nén CBM1 trở lại dict tương đương JSON."""
    if len(blob) < 6 or blob[:4] != CBM_MAGIC:
        raise ValueError("Không đúng định dạng CBM1.")
    data = gzip.decompress(blob[5:])
    pos = 0

    (name_len,) = struct.unpack_from("<H", data, pos)
    pos += 2
    audio_file = data[pos:pos + name_len].decode("utf-8")
    pos += name_len

    diff_code = data[pos]
    pos += 1
    if diff_code == 255:
        (dlen,) = struct.unpack_from("<H", data, pos)
        pos += 2
        difficulty = data[pos:pos + dlen].decode("utf-8")
        pos += dlen
    else:
        difficulty = _CODE_TO_DIFF.get(diff_code, "normal")

    bpm_x100, dur_ms, ana_cs, seed, pace_x1000 = struct.unpack_from("<HIHIH", data, pos)
    pos += 14

    beat_n, pos = _read_varint(data, pos)
    beats = []
    cur_ms = 0
    for _ in range(beat_n):
        d, pos = _read_varint(data, pos)
        cur_ms += d
        beats.append(round(cur_ms / 1000.0, 3))

    obs_n, pos = _read_varint(data, pos)
    obs_times = []
    cur_ms = 0
    for _ in range(obs_n):
        d, pos = _read_varint(data, pos)
        cur_ms += d
        obs_times.append(round(cur_ms / 1000.0, 3))

    if pos + 5 * obs_n > len(data):
        raise ValueError("Dữ liệu CBM1 bị cắt cụt ở mảng thuộc tính vật cản.")
    types_b = data[pos:pos + obs_n]; pos += obs_n
    energy_b = data[pos:pos + obs_n]; pos += obs_n
    bright_b = data[pos:pos + obs_n]; pos += obs_n
    inten_b = data[pos:pos + obs_n]; pos += obs_n
    speed_b = data[pos:pos + obs_n]; pos += obs_n

    obstacles = [
        {
            "time": obs_times[i],
            "type": TYPES[types_b[i]] if types_b[i] < len(TYPES) else TYPES[0],
            "energy": round(energy_b[i] / 255.0, 3),
            "brightness": round(bright_b[i] / 255.0, 3),
            "intensity": round(inten_b[i] / 255.0, 3),
            "speed_mult": round(speed_b[i] / 100.0, 3),
        }
        for i in range(obs_n)
    ]

    return {
        "audio_file": audio_file,
        "bpm": round(bpm_x100 / 100.0, 2),
        "duration": round(dur_ms / 1000.0, 2),
        "difficulty": difficulty,
        "analysis_seconds": round(ana_cs / 100.0, 2),
        "seed": seed,
        "pace": round(pace_x1000 / 1000.0, 3),
        "beats": beats,
        "obstacles": obstacles,
    }


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("audio", help="File nhạc (.wav/.ogg/.mp3/.flac)")
    ap.add_argument("-o", "--output", default=None, help="File beatmap (.cbm nén hoặc .json; mặc định: <tên nhạc>_beatmap.cbm)")
    ap.add_argument("--format", choices=["auto", "cbm", "json"], default="auto",
                    help="Định dạng lưu: cbm (nén Delta+Quantization+GZip), json (thuần), auto (suy theo đuôi file)")
    ap.add_argument("--difficulty", choices=list(DIFFICULTY), default="normal")
    ap.add_argument("--first-time", type=float, default=4.0, help="Vật cản đầu tiên không sớm hơn mốc này (giây)")
    ap.add_argument("--end-margin", type=float, default=2.0, help="Không sinh vật cản trong N giây cuối bài")
    ap.add_argument("--pace", type=float, default=1.0,
                    help="Hệ số nhịp độ: >1 vật cản dày hơn, <1 thưa hơn (mặc định 1.0)")
    ap.add_argument("--seed", type=int, default=None,
                    help="Hạt giống cho phần chọn loại (mặc định suy từ tên + độ dài bài: cùng bài -> cùng kết quả). "
                         "Đổi số này để ra 1 kiểu sắp xếp khác từ cùng 1 bài")
    ap.add_argument("--legacy", action="store_true", help="Dùng bộ sinh cũ (khoảng cách co giãn + loại theo âm sắc)")
    ap.add_argument("--plot", default=None, help="Lưu biểu đồ phân tích (PNG) để đưa vào báo cáo")
    args = ap.parse_args()

    t0 = time.time()
    print(f"Đang phân tích {args.audio} ...", flush=True)
    a = analyze(args.audio)
    stage("Sinh chướng ngại vật theo nhịp")
    seed = args.seed if args.seed is not None else zlib.crc32(
        f"{os.path.basename(args.audio)}|{a['duration']:.2f}".encode("utf-8")) & 0x7FFFFFFF
    obstacles = build_obstacles(a, args.difficulty, args.first_time, args.end_margin, seed, args.pace, args.legacy)

    beatmap = {
        "audio_file": os.path.basename(args.audio),
        "bpm": round(a["bpm"], 2),
        "duration": round(a["duration"], 2),
        "difficulty": args.difficulty,
        "analysis_seconds": round(time.time() - t0, 2),
        "seed": seed,
        "pace": args.pace,
        "beats": [round(float(t), 3) for t in a["beat_times"]],
        "obstacles": obstacles,
    }

    stage("Lưu beatmap")
    fmt = args.format
    if fmt == "auto":
        if args.output and args.output.lower().endswith(".json"):
            fmt = "json"
        else:
            fmt = "cbm"
    default_ext = ".cbm" if fmt == "cbm" else ".json"
    out = args.output or os.path.splitext(args.audio)[0] + "_beatmap" + default_ext

    json_bytes = json.dumps(beatmap, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
    if fmt == "cbm":
        cbm_bytes = encode_cbm(beatmap)
        with open(out, "wb") as f:
            f.write(cbm_bytes)
        ratio = 100.0 * (1.0 - len(cbm_bytes) / max(1, len(json_bytes)))
        size_line = f"Nén CBM       : {len(json_bytes):,} B (JSON) -> {len(cbm_bytes):,} B (CBM, giảm {ratio:.1f}%)"
    else:
        with open(out, "wb") as f:
            f.write(json_bytes)
        size_line = f"Dung lượng    : {len(json_bytes):,} B (JSON)"

    counts = {t: sum(1 for o in obstacles if o["type"] == t) for t in TYPES}
    print(f"BPM ước lượng : {a['bpm']:.1f}")
    print(f"Thời lượng    : {a['duration']:.1f}s, {len(a['beat_times'])} beat")
    print(f"Vật cản       : {len(obstacles)}  {counts}")
    print(size_line)
    print(f"Đã lưu beatmap: {out}")
    if len(obstacles) > 1:
        gaps = np.diff([o["time"] for o in obstacles])
        pats = {}
        for o in obstacles:
            pats[o.get("pattern", "-")] = pats.get(o.get("pattern", "-"), 0) + 1
        print(f"Khoảng cách   : min {gaps.min():.2f}s, trung bình {gaps.mean():.2f}s, max {gaps.max():.2f}s")
        print(f"Mẫu dùng      : {pats}")

    if args.plot:
        save_plot(a, obstacles, args.plot)
        print(f"Đã lưu biểu đồ: {args.plot}")


def cli():
    try:
        main()
    except Exception as e:
        # Unity đọc dòng [ERROR] này để hiển thị lý do thất bại cho người chơi
        print(f"[ERROR] {e}", file=sys.stderr, flush=True)
        sys.exit(1)


if __name__ == "__main__":
    cli()