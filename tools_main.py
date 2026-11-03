"""
GameTools - điểm vào CHUNG cho phần Python của game, để đóng gói thành 1 file chạy (GameTools.exe)
bằng PyInstaller. Unity gọi:
    GameTools.exe pose    --port 5065 --cam 0 --parent-pid <pid>     (= action_server.py)
    GameTools.exe beatmap <bài.mp3> -o <beatmap.json> --difficulty normal   (= beatmap_generator.py)
Khi phát triển vẫn có thể chạy thẳng:  python tools_main.py pose ...  hoặc  python action_server.py ...
"""

import os
import sys


def _setup_env():
    # Thư mục dữ liệu ghi được của game (model tải về, cache numba). Thư mục cài game có thể là Program Files (chỉ đọc).
    base = os.environ.get("LOCALAPPDATA") or os.path.join(os.path.expanduser("~"), ".cache")
    data_dir = os.path.join(base, "CameraRhythmGame")
    os.makedirs(os.path.join(data_dir, "numba_cache"), exist_ok=True)
    os.environ.setdefault("CRG_DATA_DIR", data_dir)
    # librosa dùng numba với cache=True; trong bản đóng gói numba không ghi cache cạnh mã nguồn được -> lỗi
    # "no locator available". Chỉ định thư mục cache riêng thì vừa chạy được vừa nhanh hơn từ lần thứ 2.
    os.environ.setdefault("NUMBA_CACHE_DIR", os.path.join(data_dir, "numba_cache"))
    os.environ.setdefault("PYTHONIOENCODING", "utf-8")


def main():
    _setup_env()
    here = os.path.dirname(os.path.abspath(__file__))
    if here not in sys.path:
        sys.path.insert(0, here)          # tìm thấy action_server.py / beatmap_generator.py nằm cạnh file này
    if len(sys.argv) < 2 or sys.argv[1] not in ("pose", "beatmap"):
        print("Cách dùng: GameTools pose [tham số action_server]  |  GameTools beatmap <file nhạc> [tham số]",
              file=sys.stderr)
        return 2
    mode = sys.argv.pop(1)
    if mode == "pose":
        import action_server
        return action_server.main() or 0
    import beatmap_generator
    beatmap_generator.cli()
    return 0


if __name__ == "__main__":
    sys.exit(main())
