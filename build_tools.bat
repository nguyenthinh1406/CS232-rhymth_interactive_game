@echo off
chcp 65001 >nul
REM ============================================================================
REM  Đóng gói phần Python (nhận dạng tư thế + tách nhịp) thành dist\GameTools\GameTools.exe
REM  Chạy 1 lần (và chạy lại mỗi khi sửa action_server.py / beatmap_generator.py).
REM  Sau đó Build game trong Unity: GameTools sẽ được tự chép vào cạnh file .exe của game.
REM ============================================================================
cd /d "%~dp0"
set PY=venv_mediapipe\Scripts\python.exe
if not exist "%PY%" (
    echo [LOI] Khong tim thay %PY%. Hay tao venv Python 3.11/3.12 va cai requirements.txt truoc.
    pause
    exit /b 1
)
"%PY%" -m pip install --upgrade pyinstaller || goto :err
"%PY%" -m PyInstaller --noconfirm --clean game_tools.spec || goto :err
echo.
echo Kiem tra nhanh ban dong goi...
"dist\GameTools\GameTools.exe" beatmap --help >nul 2>&1 || goto :err
echo.
echo XONG: dist\GameTools\GameTools.exe
echo Gio vao Unity: File ^> Build Profiles ^> Build. GameTools se duoc chep vao canh game tu dong.
pause
exit /b 0
:err
echo.
echo [LOI] Dong goi that bai, xem thong bao phia tren.
pause
exit /b 1
