// CopyGameToolsPostBuild.cs  (đặt trong thư mục Assets/Editor - chỉ chạy trong Unity Editor)
// Sau khi Build game (Windows), tự chép <dự án>/dist/GameTools (do build_tools.bat tạo) vào cạnh file .exe của game
// và chép toàn bộ kho nhạc sẵn từ Unity/Songs (nhạc + beatmap kèm sẵn nếu có) vào <thư mục build>/Songs
// -> thư mục build chạy được ngay trên máy khác, không cần cài Python và có sẵn kho bài hát.

using System;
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
        string srcTools = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..", "dist", "GameTools"));
        string dstTools = Path.Combine(buildDir, "GameTools");

        // Chép kho bài hát mặc định từ Unity/Songs sang <buildDir>/Songs (bỏ qua file .meta nếu có)
        string srcSongs = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Songs"));
        string dstSongs = Path.Combine(buildDir, "Songs");
        Directory.CreateDirectory(dstSongs);
        if (Directory.Exists(srcSongs))
        {
            int copied = CopyDir(srcSongs, dstSongs, skipMeta: true);
            Debug.Log($"[CopyGameTools] Đã chép {copied} file từ kho nhạc Songs vào {dstSongs}");
        }

        if (!File.Exists(Path.Combine(srcTools, "GameTools.exe")))
        {
            Debug.LogWarning("[CopyGameTools] Chưa có dist/GameTools/GameTools.exe -> bản build sẽ KHÔNG nhận dạng tư thế / " +
                             "tách nhịp được. Chạy build_tools.bat ở thư mục dự án rồi Build lại.");
            return;
        }

        if (Directory.Exists(dstTools)) Directory.Delete(dstTools, true);
        CopyDir(srcTools, dstTools, skipMeta: false);
        Debug.Log($"[CopyGameTools] Đã chép GameTools vào {dstTools}");
    }

    static int CopyDir(string src, string dst, bool skipMeta)
    {
        Directory.CreateDirectory(dst);
        int count = 0;
        foreach (var f in Directory.GetFiles(src))
        {
            if (skipMeta && f.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
            count++;
        }
        foreach (var d in Directory.GetDirectories(src))
            count += CopyDir(d, Path.Combine(dst, Path.GetFileName(d)), skipMeta);
        return count;
    }
}
