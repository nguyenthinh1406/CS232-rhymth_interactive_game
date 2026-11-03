// CopyGameToolsPostBuild.cs  (đặt trong thư mục Assets/Editor - chỉ chạy trong Unity Editor)
// Sau khi Build game (Windows), tự chép <dự án>/dist/GameTools (do build_tools.bat tạo) vào cạnh file .exe của game
// và tạo sẵn thư mục Songs -> thư mục build chạy được ngay trên máy khác, không cần cài Python.

using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

public class CopyGameToolsPostBuild : IPostprocessBuildWithReport
{
    public int callbackOrder { get { return 0; } }

    public void OnPostprocessBuild(BuildReport report)
    {
        var target = report.summary.platform;
        if (target != BuildTarget.StandaloneWindows && target != BuildTarget.StandaloneWindows64) return;

        string buildDir = Path.GetDirectoryName(report.summary.outputPath);
        string src = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "dist", "GameTools"));
        string dst = Path.Combine(buildDir, "GameTools");

        Directory.CreateDirectory(Path.Combine(buildDir, "Songs"));

        if (!File.Exists(Path.Combine(src, "GameTools.exe")))
        {
            Debug.LogWarning("[CopyGameTools] Chưa có dist/GameTools/GameTools.exe -> bản build sẽ KHÔNG nhận dạng tư thế / " +
                             "tách nhịp được. Chạy build_tools.bat ở thư mục dự án rồi Build lại.");
            return;
        }

        if (Directory.Exists(dst)) Directory.Delete(dst, true);
        CopyDir(src, dst);
        Debug.Log($"[CopyGameTools] Đã chép GameTools vào {dst}");
    }

    static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(src))
            CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
    }
}
