# -*- mode: python ; coding: utf-8 -*-
# PyInstaller spec: đóng gói action_server.py + beatmap_generator.py thành dist/GameTools/GameTools.exe
# Chạy bằng build_tools.bat (hoặc: python -m PyInstaller --noconfirm --clean game_tools.spec)
import os
from PyInstaller.utils.hooks import collect_all

datas, binaries, hiddenimports = [], [], ["action_server", "beatmap_generator"]

# Model MediaPipe Pose đi kèm (không cần mạng khi chạy lần đầu)
for name in ("pose_landmarker_full.task", "pose_landmarker_lite.task", "pose_landmarker_heavy.task"):
    if os.path.exists(name):
        datas.append((name, "."))

# Các gói có file dữ liệu / thư viện native / import động mà PyInstaller không tự thấy hết
for pkg in ("mediapipe", "librosa", "soxr", "soundfile", "audioread", "lazy_loader", "sklearn", "numba", "llvmlite"):
    try:
        d, b, h = collect_all(pkg)
        datas += d; binaries += b; hiddenimports += h
    except Exception as e:
        print(f"[game_tools.spec] bỏ qua {pkg}: {e}")

a = Analysis(
    ["tools_main.py"],
    pathex=["."],
    binaries=binaries,
    datas=datas,
    hiddenimports=hiddenimports,
    # KHÔNG loại matplotlib: mediapipe (tasks/vision/drawing_utils) import nó ngay khi import mediapipe
    excludes=["tkinter", "PyQt5", "PyQt6", "PySide2", "PySide6", "IPython", "jupyter", "pytest"],
    noarchive=False,
)
pyz = PYZ(a.pure)
exe = EXE(
    pyz, a.scripts, [],
    exclude_binaries=True,
    name="GameTools",
    console=True,          # cần console để Unity đọc stdout/stderr; Unity chạy với CreateNoWindow nên không hiện cửa sổ
    upx=False,
)
coll = COLLECT(exe, a.binaries, a.datas, strip=False, upx=False, name="GameTools")
