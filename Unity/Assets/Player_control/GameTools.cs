// GameTools.cs
// Tìm chương trình Python của game để chạy ngầm:
//   - Bản BUILD (file .exe phát hành): <thư mục game>/GameTools/GameTools.exe  (do build_tools.bat đóng gói bằng
//     PyInstaller, script CopyGameToolsPostBuild tự chép vào khi Build). Người chơi KHÔNG cần cài Python.
//   - Trong EDITOR: ưu tiên python của venv + file .py trong thư mục dự án (sửa code Python là chạy ngay),
//     không có thì dùng <dự án>/dist/GameTools/GameTools.exe.
// Cách gọi: GameTools.exe <mode> ...   với mode = "pose" (action_server) hoặc "beatmap" (beatmap_generator).

using System.IO;
using UnityEngine;

public static class GameTools
{
    public const string ExeName = "GameTools.exe";

    // Thư mục chứa game: bản build = thư mục có file .exe của game; Editor = thư mục Unity của dự án
    public static string GameRoot()
    {
        return Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
    }

    // Thư mục dự án (chứa action_server.py, beatmap_generator.py, venv_mediapipe) - chỉ có ý nghĩa trong Editor
    public static string ProjectRoot()
    {
        return Path.GetFullPath(Path.Combine(Application.dataPath, "..", ".."));
    }

    public static string FindBundledExe()
    {
        string[] candidates =
        {
            Path.Combine(GameRoot(), "GameTools", ExeName),
            Path.Combine(ProjectRoot(), "dist", "GameTools", ExeName),
        };
        foreach (var c in candidates)
            if (File.Exists(c)) return c;
        return null;
    }

    static string Clean(string s) { return (s ?? "").Trim().Trim('"'); }

    // Python + script trong dự án. configuredPython/configuredScript có thể để trống (tự dò).
    static bool TryDev(string mode, string configuredPython, string configuredScript,
                       out string exe, out string argsPrefix, out string workDir)
    {
        exe = argsPrefix = workDir = null;
        string scriptFile = mode == "pose" ? "action_server.py" : "beatmap_generator.py";

        string script = Clean(configuredScript);
        if (string.IsNullOrEmpty(script) || !File.Exists(script))
            script = Path.Combine(ProjectRoot(), scriptFile);
        if (!File.Exists(script)) return false;

        string py = Clean(configuredPython);
        bool bare = string.IsNullOrEmpty(py) || (py.IndexOf('\\') < 0 && py.IndexOf('/') < 0);
        if (bare || !File.Exists(py))
        {
            string win = Path.Combine(ProjectRoot(), "venv_mediapipe", "Scripts", "python.exe");
            string nix = Path.Combine(ProjectRoot(), "venv_mediapipe", "bin", "python");
            if (File.Exists(win)) py = win;
            else if (File.Exists(nix)) py = nix;
            else if (!bare) return false;          // đường dẫn đã cấu hình không tồn tại
            else if (string.IsNullOrEmpty(py)) py = "python";   // thử python trong PATH
        }

        exe = py;
        argsPrefix = $"-u \"{script}\"";
        workDir = Path.GetDirectoryName(script);
        return true;
    }

    /// <summary>
    /// Chọn chương trình để chạy cho mode ("pose" | "beatmap").
    /// Trả về exe + phần đầu tham số (ghép thêm tham số riêng phía sau) + thư mục làm việc.
    /// </summary>
    public static bool Resolve(string mode, string configuredPython, string configuredScript,
                               out string exe, out string argsPrefix, out string workDir, out string error)
    {
        error = null;
#if UNITY_EDITOR
        if (TryDev(mode, configuredPython, configuredScript, out exe, out argsPrefix, out workDir)) return true;
#endif
        string bundled = FindBundledExe();
        if (bundled != null)
        {
            exe = bundled;
            argsPrefix = mode;
            workDir = Path.GetDirectoryName(bundled);
            return true;
        }
#if !UNITY_EDITOR
        if (TryDev(mode, configuredPython, configuredScript, out exe, out argsPrefix, out workDir)) return true;
#endif
        exe = argsPrefix = workDir = null;
        error = "Không tìm thấy GameTools (phần nhận dạng tư thế / tách nhịp).\n" +
                "Bản build: thư mục 'GameTools' phải nằm cạnh file .exe của game (chạy build_tools.bat rồi Build lại).\n" +
                "Trong Editor: cần venv_mediapipe + action_server.py / beatmap_generator.py ở thư mục dự án.";
        return false;
    }
}
