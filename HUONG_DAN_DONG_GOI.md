# Đóng gói game thành 1 ứng dụng

Người chơi chỉ cần mở **1 file .exe**. Game tự chạy ngầm phần nhận dạng tư thế (camera) và phần tách nhịp nhạc,
tự tắt chúng khi thoát game. Máy người chơi **không cần cài Python**.

## Cách build (trên máy phát triển, Windows)
1. **Đóng gói phần Python** (chạy 1 lần, và chạy lại mỗi khi sửa `action_server.py` / `beatmap_generator.py`):
   bấm đúp `build_tools.bat` ở thư mục dự án. Kết quả: `dist\GameTools\GameTools.exe` (~700–900 MB, gồm MediaPipe,
   OpenCV, librosa và 2 file model pose).
2. **Build game trong Unity**: `File > Build Profiles` → Windows → `Build`, chọn 1 thư mục trống (vd. `Build\`).
   Script `Assets/Editor/CopyGameToolsPostBuild.cs` tự chép `GameTools` vào cạnh file .exe và tạo thư mục `Songs`.
3. Thư mục build gồm `<Tên game>.exe`, `<Tên game>_Data\`, `GameTools\`, `Songs\`, ... — nén cả thư mục để gửi đi.

## Chơi
- Bấm đúp `<Tên game>.exe`. Góc dưới phải hiện trạng thái camera (lần đầu mất ~10–20 giây).
- Chép nhạc (.wav/.mp3/.ogg) vào thư mục `Songs` cạnh file .exe, hoặc dán đường dẫn trong màn chọn bài.
- Nút trong menu: **Đổi camera**, **Xem camera** (cửa sổ có vẽ khung xương), **Căn lại vị trí đứng**,
  **Hiệu chỉnh độ trễ**.

## Trong Unity Editor
Không cần build gì: bấm Play là game tự chạy `venv_mediapipe\Scripts\python.exe action_server.py`.
Nếu bạn đã tự chạy `action_server.py` bằng tay (để debug), game nhận ra và không chạy thêm.

## Gợi ý
- Đổi tên game: `Edit > Project Settings > Player > Product Name` (hiện là "My project (1)").
- Máy yếu: chọn component `ActionServerLauncher` (trên GameManager khi đang Play, hoặc tự thêm vào scene) → `Model Variant = lite`.
- Dữ liệu ghi được (model tải thêm, cache tăng tốc tách nhịp) nằm ở `%LOCALAPPDATA%\CameraRhythmGame`.
