// SongSelector.cs
// Cho người chơi chọn 1 file nhạc BẤT KỲ, rồi tự động:
//   1) Gọi Python (beatmap_generator.py) tách nhịp -> ghi beatmap JSON ra thư mục tạm
//   2) Nạp file nhạc vào Unity lúc chạy (UnityWebRequestMultimedia)
//   3) Đưa nhạc + beatmap cho RhythmConductor để bắt đầu chơi
//
// Không lưu cache: mỗi lần chọn bài là phân tích lại từ đầu (vài giây cho bài ~1 phút).
//
// Chọn bài bằng 2 cách: bấm vào bài trong thư mục "Songs" (nằm cạnh thư mục Assets),
// hoặc dán đường dẫn đầy đủ tới file nhạc (.wav / .mp3 / .ogg).
//
// Cách gắn: GameObject "GameManager" -> Add Component SongSelector, rồi đặt:
//   Conductor   : có thể để trống - tự tìm RhythmConductor (GameManager cần có component này)
//   Python Exe  : đường dẫn python có cài librosa, ví dụ
//                 D:\project\python\venv_mediapipe\Scripts\python.exe
//   Script Path : đường dẫn đầy đủ tới beatmap_generator.py
// Nhớ để TRỐNG ô Music và Beatmap Json trên RhythmConductor (nếu không nó tự chạy bài mẫu).

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;
using Debug = UnityEngine.Debug; // tránh nhầm với System.Diagnostics.Debug

public class SongSelector : MonoBehaviour
{
    [Header("Tham chiếu")]
    public RhythmConductor conductor;
    [Tooltip("Để trống = tự tìm. Dùng cho nút 'Căn lại vị trí đứng'")]
    public PlayerActionController player;
    [Tooltip("Để trống = tự tìm. Dùng cho nút 'Hiệu chỉnh độ trễ'")]
    public LatencyCalibrator calibrator;
    [Tooltip("Để trống = tự tìm / tự thêm. Tự chạy ngầm phần nhận dạng tư thế khi mở game")]
    public ActionServerLauncher launcher;

    [Header("Python (tách nhịp)")]
    [Tooltip("Python có cài librosa. Nên dùng python trong venv 3.11/3.12 đã tạo cho action_server.py")]
    public string pythonExe = "python";
    [Tooltip("Đường dẫn đầy đủ tới beatmap_generator.py")]
    public string scriptPath = "";
    [Tooltip("Quá thời gian này (giây) thì huỷ phân tích")]
    public float analysisTimeout = 300f;

    [Header("Nhạc")]
    [Tooltip("Để trống = thư mục 'Songs' nằm cạnh thư mục Assets")]
    public string songsFolder = "";
    [Tooltip("Lưu cache beatmap theo (tên file + kích thước + thời gian sửa + độ khó) để chọn lại bài cũ mở ngay lập tức")]
    public bool useBeatmapCache = true;

    private const string CacheVersion = "v3_cbm";
    private enum State { Menu, Analyzing, LoadingAudio, Error, Playing }
    private State _state = State.Menu;

    private static readonly string[] AllowedExt = { ".wav", ".mp3", ".ogg" };
    private static readonly string[] DifficultyNames = { "easy", "normal", "hard" };
    private static readonly string[] DifficultyLabels = { "Dễ", "Vừa", "Khó" };

    private struct SongEntry
    {
        public string Path;
        public string FileName;
        public string DisplayName;
        public string ButtonLabel;
        public long BestScore;
        public bool HasBundled;
        public bool HasCached;
    }

    // Danh sách bài trong kho + tìm kiếm + ô nhập đường dẫn
    private SongEntry[] _entries = new SongEntry[0];
    private Vector2 _scroll;
    private string _searchQuery = "";
    private string _typedPath = "";
    private int _difficultyIndex = 1;
    private string _noticeText = "";
    private float _noticeUntil;
    private string _confirmDeletePath = null;
    private float _confirmDeleteUntil;

    // Tiến trình phân tích
    private Process _proc;
    private readonly ConcurrentQueue<string> _outLines = new ConcurrentQueue<string>();
    private readonly StringBuilder _errText = new StringBuilder();
    private readonly object _errLock = new object();
    private float _analysisStart;
    private string _stageText = "";
    private string _audioPath;
    private string _beatmapPath;
    private string _pendingCachePath;
    private string _pendingBundledPath;
    private bool _forceReanalyze;

    // Kết quả / lỗi
    private string _errorMessage = "";
    private AudioClip _lastClip;
    private Beatmap _lastMap;
    private string _lastSongName = "";

    // Style IMGUI
    private GUIStyle _label, _title, _button, _centerButton, _field, _small, _noticeStyle;

    void Start()
    {
        // Không kéo tay cũng được: tự tìm RhythmConductor trên cùng object, rồi đến cả scene
        if (conductor == null) conductor = GetComponent<RhythmConductor>();
        if (conductor == null) conductor = FindAnyObjectByType<RhythmConductor>();
        if (conductor == null)
        {
            Debug.LogError("[SongSelector] Không tìm thấy RhythmConductor trong scene. Hãy Add Component 'RhythmConductor' vào GameObject GameManager.");
            enabled = false;
            return;
        }

        if (player == null) player = FindAnyObjectByType<PlayerActionController>();
        if (calibrator == null) calibrator = FindAnyObjectByType<LatencyCalibrator>();
        // Chưa gắn LatencyCalibrator vào scene -> tự thêm để nút "Hiệu chỉnh độ trễ" luôn dùng được
        if (calibrator == null) calibrator = gameObject.AddComponent<LatencyCalibrator>();
        // Tự chạy phần nhận dạng tư thế (không phải mở Python bằng tay nữa)
        if (launcher == null) launcher = FindAnyObjectByType<ActionServerLauncher>();
        if (launcher == null) launcher = gameObject.AddComponent<ActionServerLauncher>();

        // Có màn chọn bài thì tắt chế độ tự sinh vật cản ngẫu nhiên (bản cũ vẫn sinh vật cản lúc đang ở menu)
        if (conductor.spawner != null && conductor.spawner.autoSpawn)
        {
            conductor.spawner.autoSpawn = false;
            Debug.Log("[SongSelector] Đã tắt autoSpawn của ObstacleSpawner (chỉ sinh vật cản theo bài nhạc).");
        }
        AutoDetectPaths();

        if (string.IsNullOrEmpty(songsFolder))
            songsFolder = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Songs"));
        try { Directory.CreateDirectory(songsFolder); }
        catch (Exception e) { Debug.LogWarning($"[SongSelector] Không tạo được thư mục nhạc: {e.Message}"); }
        RefreshSongs();

        // Nếu RhythmConductor sẽ tự chạy bài mẫu (đã kéo sẵn Music/Beatmap trong Inspector) thì bỏ qua màn chọn bài
        if (conductor.autoStart && conductor.music != null && conductor.beatmapJson != null)
            _state = State.Playing;
    }

    // Đường dẫn Python/script lưu trong scene là đường dẫn tuyệt đối của máy bạn -> sang máy khác (máy thầy cô,
    // bạn cùng nhóm) sẽ hỏng. Nếu đường dẫn không tồn tại thì tự dò theo cấu trúc dự án:
    //   <Project>/beatmap_generator.py  và  <Project>/venv_mediapipe/Scripts/python.exe
    // (thư mục Unity nằm trong <Project>, Application.dataPath = <Project>/Unity/Assets khi chạy trong Editor)
    void AutoDetectPaths()
    {
        pythonExe = (pythonExe ?? "").Trim().Trim('"');
        scriptPath = (scriptPath ?? "").Trim().Trim('"');

        string projectRoot;
        try { projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "..")); }
        catch { return; }

        if (string.IsNullOrEmpty(scriptPath) || !File.Exists(scriptPath))
        {
            string cand = Path.Combine(projectRoot, "beatmap_generator.py");
            if (File.Exists(cand))
            {
                scriptPath = cand;
                Debug.Log($"[SongSelector] Tự dò được Script Path: {scriptPath}");
            }
        }

        // "python" trơn (không có đường dẫn) hoặc đường dẫn không tồn tại -> ưu tiên python trong venv của dự án
        bool bare = string.IsNullOrEmpty(pythonExe) || (pythonExe.IndexOf('\\') < 0 && pythonExe.IndexOf('/') < 0);
        if (bare || !File.Exists(pythonExe))
        {
            string win = Path.Combine(projectRoot, "venv_mediapipe", "Scripts", "python.exe");
            string nix = Path.Combine(projectRoot, "venv_mediapipe", "bin", "python");
            if (File.Exists(win)) pythonExe = win;
            else if (File.Exists(nix)) pythonExe = nix;
            else if (string.IsNullOrEmpty(pythonExe)) pythonExe = "python";
            if (!bare || File.Exists(win) || File.Exists(nix))
                Debug.Log($"[SongSelector] Python dùng để tách nhịp: {pythonExe}");
        }
    }

    void RefreshSongs()
    {
        try
        {
            if (!Directory.Exists(songsFolder)) Directory.CreateDirectory(songsFolder);
            var files = new List<string>();
            foreach (var f in Directory.GetFiles(songsFolder))
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                if (Array.IndexOf(AllowedExt, ext) >= 0) files.Add(f);
            }
            files.Sort(StringComparer.OrdinalIgnoreCase);

            string difficulty = DifficultyNames[_difficultyIndex];
            var entries = new SongEntry[files.Count];
            for (int i = 0; i < files.Count; i++)
            {
                string f = files[i];
                string fileName = Path.GetFileName(f);
                string displayName = Path.GetFileNameWithoutExtension(f);
                string extLabel = Path.GetExtension(f).TrimStart('.').ToUpperInvariant();
                long best = ScoreManager.GetHighScore($"{fileName}|{difficulty}");
                bool bundled = FindBundledBeatmap(f, difficulty) != null;
                bool cached = !bundled && useBeatmapCache && FileExistsNonEmpty(GetCachePath(f, difficulty));

                var sb = new StringBuilder();
                sb.Append("▶  ").Append(displayName).Append("  (").Append(extLabel).Append(')');
                if (bundled) sb.Append("  [Sẵn]");
                else if (cached) sb.Append("  [Cache]");
                if (best > 0) sb.Append("   ★ ").Append(best.ToString("N0"));

                entries[i] = new SongEntry
                {
                    Path = f,
                    FileName = fileName,
                    DisplayName = displayName,
                    ButtonLabel = sb.ToString(),
                    BestScore = best,
                    HasBundled = bundled,
                    HasCached = cached,
                };
            }
            _entries = entries;
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[SongSelector] Không đọc được thư mục nhạc: {e.Message}");
            _entries = new SongEntry[0];
        }
    }

    static bool FileExistsNonEmpty(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
        try { return new FileInfo(path).Length > 10; }
        catch { return false; }
    }

    // Tìm beatmap dựng sẵn đi kèm bài nhạc (đặt cạnh file nhạc hoặc trong thư mục con Beatmaps/).
    // Ưu tiên định dạng nén .cbm (CBM1), sau đó tới .json (tương thích ngược).
    static string FindBundledBeatmap(string audioPath, string difficulty)
    {
        try
        {
            string dir = Path.GetDirectoryName(audioPath);
            if (string.IsNullOrEmpty(dir)) return null;
            string stem = Path.GetFileNameWithoutExtension(audioPath);
            string sub = Path.Combine(dir, "Beatmaps");

            string[] exact =
            {
                Path.Combine(dir, $"{stem}_{difficulty}_beatmap.cbm"),
                Path.Combine(dir, $"{stem}_{difficulty}.cbm"),
                Path.Combine(sub, $"{stem}_{difficulty}_beatmap.cbm"),
                Path.Combine(sub, $"{stem}_{difficulty}.cbm"),
                Path.Combine(dir, $"{stem}_{difficulty}_beatmap.json"),
                Path.Combine(dir, $"{stem}_{difficulty}.json"),
                Path.Combine(sub, $"{stem}_{difficulty}_beatmap.json"),
                Path.Combine(sub, $"{stem}_{difficulty}.json"),
            };
            foreach (var c in exact)
                if (FileExistsNonEmpty(c)) return c;

            string[] generic =
            {
                Path.Combine(dir, $"{stem}_beatmap.cbm"),
                Path.Combine(sub, $"{stem}_beatmap.cbm"),
                Path.Combine(dir, $"{stem}_beatmap.json"),
                Path.Combine(sub, $"{stem}_beatmap.json"),
            };
            foreach (var c in generic)
                if (FileExistsNonEmpty(c) && BeatmapCodec.HeaderMatchesDifficulty(c, difficulty)) return c;
        }
        catch { }
        return null;
    }

    void ShowNotice(string msg, float duration = 4.5f)
    {
        _noticeText = msg;
        _noticeUntil = Time.realtimeSinceStartup + duration;
    }

    // Chép 1 file nhạc (và beatmap đi kèm nếu có) vào thư mục kho Songs.
    bool ImportToLibrary(string sourcePath)
    {
        sourcePath = (sourcePath ?? "").Trim().Trim('"');
        if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath))
        {
            ShowNotice("Không tìm thấy file nhạc để thêm vào kho.");
            return false;
        }
        sourcePath = Path.GetFullPath(sourcePath);
        string ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (Array.IndexOf(AllowedExt, ext) < 0)
        {
            ShowNotice("Chỉ hỗ trợ file .wav, .mp3, .ogg.");
            return false;
        }

        try
        {
            Directory.CreateDirectory(songsFolder);
            string baseName = Path.GetFileName(sourcePath);
            string stem = Path.GetFileNameWithoutExtension(sourcePath);
            string dst = Path.GetFullPath(Path.Combine(songsFolder, baseName));

            if (string.Equals(sourcePath, dst, StringComparison.OrdinalIgnoreCase))
            {
                ShowNotice($"'{baseName}' đã có sẵn trong kho Songs.");
                RefreshSongs();
                return true;
            }

            // Nếu trùng tên file khác đã tồn tại, tự thêm hậu tố (2), (3)... để không ghi đè mất bài cũ
            int suffix = 2;
            string finalStem = stem;
            while (File.Exists(dst))
            {
                finalStem = $"{stem} ({suffix++})";
                dst = Path.Combine(songsFolder, finalStem + ext);
            }
            File.Copy(sourcePath, dst, false);

            // Chép kèm các file beatmap dựng sẵn (.cbm / .json) nằm cùng thư mục nguồn (nếu có)
            string srcDir = Path.GetDirectoryName(sourcePath);
            if (!string.IsNullOrEmpty(srcDir))
            {
                string[] bmExts = { ".cbm", ".json" };
                foreach (var bmExt in bmExts)
                {
                    foreach (var diff in DifficultyNames)
                    {
                        foreach (var pat in new[] { $"{stem}_{diff}_beatmap{bmExt}", $"{stem}_{diff}{bmExt}" })
                        {
                            string bmSrc = Path.Combine(srcDir, pat);
                            if (File.Exists(bmSrc))
                            {
                                string bmDstName = pat.StartsWith(stem, StringComparison.OrdinalIgnoreCase)
                                    ? finalStem + pat.Substring(stem.Length)
                                    : pat;
                                File.Copy(bmSrc, Path.Combine(songsFolder, bmDstName), true);
                            }
                        }
                    }
                    string genSrc = Path.Combine(srcDir, $"{stem}_beatmap{bmExt}");
                    if (File.Exists(genSrc))
                        File.Copy(genSrc, Path.Combine(songsFolder, $"{finalStem}_beatmap{bmExt}"), true);
                }
            }

            RefreshSongs();
            ShowNotice($"Đã thêm '{Path.GetFileName(dst)}' vào kho Songs.");
            Debug.Log($"[SongSelector] Đã nhập bài vào kho: {dst}");
            return true;
        }
        catch (Exception e)
        {
            ShowNotice($"Không thêm được vào kho: {e.Message}");
            Debug.LogWarning($"[SongSelector] Lỗi thêm bài vào kho: {e.Message}");
            return false;
        }
    }

    void DeleteFromLibrary(string songPath)
    {
        try
        {
            string name = Path.GetFileName(songPath);
            string dir = Path.GetDirectoryName(songPath);
            string stem = Path.GetFileNameWithoutExtension(songPath);
            if (File.Exists(songPath)) File.Delete(songPath);

            // Xoá luôn beatmap dựng sẵn đi kèm bài này (nếu có) để tránh file mồ côi gây nhầm khi thêm bài trùng tên sau này
            if (!string.IsNullOrEmpty(dir) && !string.IsNullOrEmpty(stem))
            {
                string[] dirs = { dir, Path.Combine(dir, "Beatmaps") };
                string[] bmExts = { ".cbm", ".json" };
                foreach (var d in dirs)
                {
                    if (!Directory.Exists(d)) continue;
                    foreach (var bmExt in bmExts)
                    {
                        string gen = Path.Combine(d, $"{stem}_beatmap{bmExt}");
                        if (File.Exists(gen)) File.Delete(gen);
                        foreach (var diff in DifficultyNames)
                        {
                            foreach (var pat in new[] { $"{stem}_{diff}_beatmap{bmExt}", $"{stem}_{diff}{bmExt}" })
                            {
                                string p = Path.Combine(d, pat);
                                if (File.Exists(p)) File.Delete(p);
                            }
                        }
                    }
                }
            }

            _confirmDeletePath = null;
            RefreshSongs();
            ShowNotice($"Đã xoá '{name}' khỏi kho Songs.");
            Debug.Log($"[SongSelector] Đã xoá bài khỏi kho: {songPath}");
        }
        catch (Exception e)
        {
            ShowNotice($"Không xoá được bài: {e.Message}");
            Debug.LogWarning($"[SongSelector] Lỗi xoá bài: {e.Message}");
        }
    }

    void OpenSongsFolder()
    {
        try
        {
            Directory.CreateDirectory(songsFolder);
            Process.Start(new ProcessStartInfo { FileName = songsFolder, UseShellExecute = true });
        }
        catch (Exception e)
        {
            ShowNotice($"Không mở được thư mục: {e.Message}");
        }
    }

    void BrowseAndImportSong()
    {
        string picked = PickAudioFile();
        if (!string.IsNullOrEmpty(picked))
            ImportToLibrary(picked);
    }

    static string PickAudioFile()
    {
#if UNITY_EDITOR
        return UnityEditor.EditorUtility.OpenFilePanelWithFilters(
            "Chọn file nhạc thêm vào kho Songs", "", new[] { "File nhạc", "wav,mp3,ogg" });
#elif UNITY_STANDALONE_WIN
        return Win32OpenAudioDialog();
#else
        return null;
#endif
    }

#if !UNITY_EDITOR && UNITY_STANDALONE_WIN
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenFileName
    {
        public int lStructSize;
        public IntPtr hwndOwner;
        public IntPtr hInstance;
        public string lpstrFilter;
        public string lpstrCustomFilter;
        public int nMaxCustFilter;
        public int nFilterIndex;
        public IntPtr lpstrFile;
        public int nMaxFile;
        public string lpstrFileTitle;
        public int nMaxFileTitle;
        public string lpstrInitialDir;
        public string lpstrTitle;
        public int Flags;
        public short nFileOffset;
        public short nFileExtension;
        public string lpstrDefExt;
        public IntPtr lCustData;
        public IntPtr lpfnHook;
        public string lpTemplateName;
        public IntPtr pvReserved;
        public int dwReserved;
        public int flagsEx;
    }

    [DllImport("comdlg32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetOpenFileNameW(ref OpenFileName ofn);

    static string Win32OpenAudioDialog()
    {
        const int MaxChars = 4096;
        const int OFN_PATHMUSTEXIST = 0x00000800;
        const int OFN_FILEMUSTEXIST = 0x00001000;
        const int OFN_NOCHANGEDIR = 0x00000008;
        const int OFN_EXPLORER = 0x00080000;

        IntPtr buf = Marshal.AllocHGlobal(MaxChars * 2);
        try
        {
            Marshal.WriteInt16(buf, 0, 0);
            var ofn = new OpenFileName
            {
                lStructSize = Marshal.SizeOf(typeof(OpenFileName)),
                lpstrFilter = "File nhạc (*.wav;*.mp3;*.ogg)\0*.wav;*.mp3;*.ogg\0Tất cả (*.*)\0*.*\0\0",
                lpstrFile = buf,
                nMaxFile = MaxChars,
                lpstrTitle = "Chọn file nhạc thêm vào kho Songs",
                Flags = OFN_EXPLORER | OFN_FILEMUSTEXIST | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR,
            };
            if (GetOpenFileNameW(ref ofn))
                return Marshal.PtrToStringUni(buf);
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }
#endif

    string CacheDir()
    {
        return Path.Combine(Application.persistentDataPath, "BeatmapCache");
    }

    string GetCachePath(string audioPath, string difficulty)
    {
        try
        {
            var fi = new FileInfo(audioPath);
            string key = $"{CacheVersion}|{fi.Name}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{difficulty}";
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(key));
                var sb = new StringBuilder(32);
                for (int i = 0; i < 16; i++) sb.Append(hash[i].ToString("x2"));
                return Path.Combine(CacheDir(), sb.ToString() + ".cbm");
            }
        }
        catch
        {
            return null;
        }
    }

    void ClearCache()
    {
        try
        {
            string dir = CacheDir();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            RefreshSongs();
            ShowNotice("Đã xoá toàn bộ cache beatmap.");
            Debug.Log("[SongSelector] Đã xoá toàn bộ cache beatmap.");
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[SongSelector] Không xoá được cache: {e.Message}");
        }
    }

    bool IsInsideSongsFolder(string filePath)
    {
        try
        {
            string dir = Path.GetFullPath(Path.GetDirectoryName(filePath) ?? "")
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string root = Path.GetFullPath(songsFolder)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(dir, root, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    // ------------------------------------------------------------------
    //  Bước 1: chạy Python tách nhịp (hoặc đọc ngay từ beatmap sẵn / cache)
    // ------------------------------------------------------------------
    void BeginAnalysis(string audioPath)
    {
        audioPath = (audioPath ?? "").Trim().Trim('"');

        // "Copy as path" của Windows thêm dấu ngoặc kép - bỏ đi để dán thẳng vào Inspector được
        pythonExe = (pythonExe ?? "").Trim().Trim('"');
        scriptPath = (scriptPath ?? "").Trim().Trim('"');

        if (!File.Exists(audioPath)) { Fail($"Không tìm thấy file:\n{audioPath}"); return; }
        // Chuẩn hoá sang đường dẫn tuyệt đối để new Uri(...) không ném UriFormatException nếu người dùng nhập đường dẫn tương đối
        audioPath = Path.GetFullPath(audioPath);

        string ext = Path.GetExtension(audioPath).ToLowerInvariant();
        if (Array.IndexOf(AllowedExt, ext) < 0) { Fail("Chỉ hỗ trợ file .wav, .mp3, .ogg"); return; }

        string difficulty = DifficultyNames[_difficultyIndex];
        string bundledPath = FindBundledBeatmap(audioPath, difficulty);
        string cachePath = useBeatmapCache ? GetCachePath(audioPath, difficulty) : null;
        bool bypassCache = _forceReanalyze;
        _forceReanalyze = false;

        // Ưu tiên 1: beatmap dựng sẵn nằm cạnh bài nhạc trong kho Songs
        if (!bypassCache && !string.IsNullOrEmpty(bundledPath))
        {
            conductor.Stop();
            _audioPath = audioPath;
            _lastSongName = Path.GetFileNameWithoutExtension(audioPath);
            _beatmapPath = bundledPath;
            _pendingCachePath = null;
            _pendingBundledPath = null;
            _state = State.LoadingAudio;
            Debug.Log($"[SongSelector] Dùng beatmap dựng sẵn: {bundledPath}");
            StartCoroutine(LoadAndPlay());
            return;
        }

        // Ưu tiên 2: beatmap đã phân tích và lưu trong cache
        if (!bypassCache && FileExistsNonEmpty(cachePath))
        {
            conductor.Stop();
            _audioPath = audioPath;
            _lastSongName = Path.GetFileNameWithoutExtension(audioPath);
            _beatmapPath = cachePath;
            _pendingCachePath = null;
            _pendingBundledPath = null;
            _state = State.LoadingAudio;
            Debug.Log($"[SongSelector] Dùng beatmap cache: {cachePath}");
            StartCoroutine(LoadAndPlay());
            return;
        }

        // Bản build: GameTools.exe beatmap ... ; Editor: python (venv) beatmap_generator.py ...
        string toolExe, toolPrefix, toolDir, toolError;
        if (!GameTools.Resolve("beatmap", pythonExe, scriptPath, out toolExe, out toolPrefix, out toolDir, out toolError))
        {
            Fail(toolError);
            return;
        }

        conductor.Stop();
        _audioPath = audioPath;
        _lastSongName = Path.GetFileNameWithoutExtension(audioPath);
        _beatmapPath = Path.Combine(Application.temporaryCachePath, "beatmap_current.cbm");
        _pendingCachePath = cachePath;
        // Nếu bài nằm trong kho Songs -> lưu thẳng bản nén .cbm vào Songs/Beatmaps/ để dùng lâu dài & tự đóng gói khi Build
        _pendingBundledPath = IsInsideSongsFolder(audioPath)
            ? Path.Combine(songsFolder, "Beatmaps", $"{_lastSongName}_{difficulty}.cbm")
            : null;
        try { if (File.Exists(_beatmapPath)) File.Delete(_beatmapPath); } catch { }

        // Xả hàng đợi cũ
        string dummy;
        while (_outLines.TryDequeue(out dummy)) { }
        lock (_errLock) { _errText.Length = 0; }

        string args = $"{toolPrefix} \"{audioPath}\" -o \"{_beatmapPath}\" --format cbm --difficulty {difficulty}";

        var psi = new ProcessStartInfo
        {
            FileName = toolExe,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = toolDir,
        };
        psi.EnvironmentVariables["PYTHONUTF8"] = "1";
        psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

        try
        {
            _proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            // Các handler này chạy trên thread khác -> chỉ đẩy vào hàng đợi, xử lý ở Update()
            _proc.OutputDataReceived += (s, e) => { if (e.Data != null) _outLines.Enqueue(e.Data); };
            _proc.ErrorDataReceived += (s, e) =>
            {
                if (e.Data != null) lock (_errLock) { _errText.AppendLine(e.Data); }
            };
            _proc.Start();
            _proc.BeginOutputReadLine();
            _proc.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            _proc = null;
            Fail($"Không chạy được '{toolExe}': {ex.Message}\nKiểm tra GameTools (bản build) hoặc ô 'Python Exe' (Editor).");
            return;
        }

        _analysisStart = Time.realtimeSinceStartup;
        _stageText = "Khởi động Python...";
        _state = State.Analyzing;
        Debug.Log($"[SongSelector] Phân tích: {toolExe} {args}");
    }

    void Update()
    {
        if (_state != State.Analyzing || _proc == null) return;

        // Hiển thị giai đoạn hiện tại do Python báo ([STAGE] ...)
        string line;
        while (_outLines.TryDequeue(out line))
        {
            if (line.StartsWith("[STAGE]")) _stageText = line.Substring(7).Trim();
        }

        if (Time.realtimeSinceStartup - _analysisStart > analysisTimeout)
        {
            KillProcess();
            Fail($"Phân tích quá {analysisTimeout:F0} giây nên đã huỷ. Thử bài ngắn hơn hoặc tăng 'Analysis Timeout'.");
            return;
        }

        if (_proc.HasExited)
        {
            _proc.WaitForExit(); // chờ xả nốt đầu ra (tiến trình đã kết thúc nên rất nhanh)
            int code = _proc.ExitCode;
            _proc.Dispose();
            _proc = null;

            // Lấy nốt các dòng còn lại
            while (_outLines.TryDequeue(out line)) { }

            if (code != 0 || !File.Exists(_beatmapPath))
            {
                Fail("Tách nhịp thất bại:\n" + ExtractError());
                return;
            }

            _state = State.LoadingAudio;
            StartCoroutine(LoadAndPlay());
        }
    }

    string ExtractError()
    {
        string all;
        lock (_errLock) { all = _errText.ToString(); }

        // Ưu tiên dòng [ERROR] do chính script báo (đã là tiếng Việt, dễ hiểu)
        foreach (var l in all.Split('\n'))
        {
            string t = l.Trim();
            if (t.StartsWith("[ERROR]")) return t.Substring(7).Trim();
        }

        // Không có -> lấy vài dòng cuối của stderr (thường là lỗi Python/thiếu thư viện)
        var lines = all.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
        int from = Mathf.Max(0, lines.Length - 5);
        string tail = string.Join("\n", lines, from, lines.Length - from).Trim();
        return string.IsNullOrEmpty(tail) ? "(không có thông tin lỗi)" : tail;
    }

    // ------------------------------------------------------------------
    //  Bước 2 + 3: nạp nhạc vào Unity, đưa cho RhythmConductor
    // ------------------------------------------------------------------
    IEnumerator LoadAndPlay()
    {
        AudioType type = AudioType.UNKNOWN;
        switch (Path.GetExtension(_audioPath).ToLowerInvariant())
        {
            case ".wav": type = AudioType.WAV; break;
            case ".mp3": type = AudioType.MPEG; break;
            case ".ogg": type = AudioType.OGGVORBIS; break;
        }

        string url = new Uri(_audioPath).AbsoluteUri; // mã hoá đúng khoảng trắng + ký tự tiếng Việt

        AudioClip clip = null;
        using (var req = UnityWebRequestMultimedia.GetAudioClip(url, type))
        {
            yield return req.SendWebRequest();

            if (req.result != UnityWebRequest.Result.Success)
            {
                Fail($"Unity không nạp được file nhạc:\n{req.error}");
                yield break;
            }
            clip = DownloadHandlerAudioClip.GetContent(req);
        }

        if (clip == null || clip.length <= 0f)
        {
            if (clip != null) Destroy(clip);
            Fail("File nhạc rỗng hoặc Unity không giải mã được định dạng này. Thử đổi sang .wav hoặc .ogg.");
            yield break;
        }
        // Tên clip phải trùng tên file đã đưa cho Python (RhythmConductor so sánh để phát hiện nhầm bài)
        clip.name = _lastSongName;

        // (không đặt yield trong khối catch: C# không cho phép một số dạng yield ở đó)
        Beatmap map = null;
        string mapError = null;
        try { map = BeatmapCodec.LoadFile(_beatmapPath); }
        catch (Exception e) { mapError = e.Message; }

        if (mapError != null)
        {
            Destroy(clip);
            // Nếu file cache bị hỏng thì tự xoá để lần chọn sau tự phân tích lại
            try
            {
                if (!string.IsNullOrEmpty(_beatmapPath) &&
                    _beatmapPath.StartsWith(CacheDir(), StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(_beatmapPath))
                {
                    File.Delete(_beatmapPath);
                }
            }
            catch { }
            Fail($"Không đọc được beatmap: {mapError}");
            yield break;
        }

        if (map == null || map.obstacles == null || map.obstacles.Length == 0)
        {
            Destroy(clip);
            Fail("Beatmap rỗng: không sinh được vật cản nào (bài quá ngắn hoặc không dò được nhịp).");
            yield break;
        }

        // Lưu vào kho Songs/Beatmaps/<tên>_<độ_khó>.cbm cho bài thuộc kho Songs (nhẹ ~1 KB, tự đóng gói khi Build)
        if (!string.IsNullOrEmpty(_pendingBundledPath) && File.Exists(_beatmapPath))
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_pendingBundledPath));
                File.Copy(_beatmapPath, _pendingBundledPath, true);
                Debug.Log($"[SongSelector] Đã lưu beatmap nén vào kho: {_pendingBundledPath}");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SongSelector] Không lưu được beatmap vào Songs/Beatmaps: {e.Message}");
            }
            _pendingBundledPath = null;
        }

        // Lưu vào cache sau khi đã xác thực beatmap hợp lệ
        if (useBeatmapCache && !string.IsNullOrEmpty(_pendingCachePath) && File.Exists(_beatmapPath))
        {
            try
            {
                Directory.CreateDirectory(CacheDir());
                File.Copy(_beatmapPath, _pendingCachePath, true);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[SongSelector] Không lưu được cache beatmap: {e.Message}");
            }
            _pendingCachePath = null;
        }

        // Giải phóng AudioClip của bài trước để không rò rỉ bộ nhớ unmanaged khi đổi nhiều bài
        if (_lastClip != null && _lastClip != clip)
        {
            if (conductor != null && conductor.music == _lastClip) conductor.music = null;
            Destroy(_lastClip);
        }
        _lastClip = clip;
        _lastMap = map;
        if (conductor.StartWith(clip, map)) _state = State.Playing;
        else Fail("RhythmConductor từ chối bài này (xem Console).");
    }

    void Fail(string message)
    {
        _errorMessage = message;
        _state = State.Error;
        Debug.LogWarning("[SongSelector] " + message);
    }

    void KillProcess()
    {
        try { if (_proc != null && !_proc.HasExited) _proc.Kill(); } catch { }
        try { if (_proc != null) _proc.Dispose(); } catch { }
        _proc = null;
    }

    void OnDestroy()
    {
        KillProcess();
        if (_lastClip != null)
        {
            Destroy(_lastClip);
            _lastClip = null;
        }
    }

    // ------------------------------------------------------------------
    //  Giao diện (IMGUI)
    // ------------------------------------------------------------------
    void EnsureStyles()
    {
        if (_label != null) return;
        _label = new GUIStyle(GUI.skin.label) { fontSize = 19, wordWrap = true };
        _label.normal.textColor = Color.white;
        _title = new GUIStyle(_label) { fontSize = 28, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        _small = new GUIStyle(_label) { fontSize = 14 };
        _small.normal.textColor = new Color(0.8f, 0.8f, 0.8f);
        _noticeStyle = new GUIStyle(_small) { fontStyle = FontStyle.Bold };
        _noticeStyle.normal.textColor = new Color(0.45f, 1f, 0.65f);
        _button = new GUIStyle(GUI.skin.button) { fontSize = 18, alignment = TextAnchor.MiddleLeft, clipping = TextClipping.Clip, wordWrap = false };
        _centerButton = new GUIStyle(_button) { alignment = TextAnchor.MiddleCenter };
        _field = new GUIStyle(GUI.skin.textField) { fontSize = 17, clipping = TextClipping.Clip, wordWrap = false };
    }

    void OnGUI()
    {
        if (!enabled) return;
        EnsureStyles();

        // Đang hiệu chỉnh độ trễ: LatencyCalibrator tự vẽ giao diện của nó
        if (calibrator != null && calibrator.IsActive) return;

        // Đang chơi: chỉ hiện nút nhỏ để chọn bài khác (và Chơi lại/Chọn bài khác khi hết bài)
        if (_state == State.Playing)
        {
            DrawPlayingControls();
            return;
        }

        float w = Mathf.Min(820f, Screen.width - 36f);
        float h = Mathf.Min(760f, Screen.height - 30f);
        var rect = new Rect((Screen.width - w) / 2f, (Screen.height - h) / 2f, w, h);

        GUI.color = new Color(0f, 0f, 0f, 0.84f);
        GUI.DrawTexture(rect, Texture2D.whiteTexture);
        GUI.color = Color.white;

        float areaW = rect.width - 36f;
        GUILayout.BeginArea(new Rect(rect.x + 18, rect.y + 12, areaW, rect.height - 24));
        switch (_state)
        {
            case State.Menu: DrawMenu(areaW); break;
            case State.Analyzing: DrawAnalyzing(); break;
            case State.LoadingAudio: GUILayout.Label("Đang nạp nhạc vào Unity...", _title); break;
            case State.Error: DrawError(); break;
        }
        GUILayout.EndArea();
    }

    void DrawMenu(float areaW)
    {
        GUILayout.Label("KHO NHẠC & CHỌN BÀI HÁT", _title);
        GUILayout.Space(6);

        GUILayout.BeginHorizontal();
        GUILayout.Label("Độ khó:", _label, GUILayout.Width(80));
        int newDiff = GUILayout.Toolbar(_difficultyIndex, DifficultyLabels, _centerButton, GUILayout.Height(34));
        if (newDiff != _difficultyIndex)
        {
            _difficultyIndex = newDiff;
            RefreshSongs();   // cập nhật lại kỷ lục và trạng thái [Sẵn]/[Cache] theo độ khó mới
        }
        GUILayout.EndHorizontal();

        if (useBeatmapCache)
        {
            GUILayout.BeginHorizontal();
            _forceReanalyze = GUILayout.Toggle(_forceReanalyze, " Bỏ qua cache/beatmap sẵn (phân tích lại lần chọn kế tiếp)", _small);
            if (GUILayout.Button("Xoá cache", _centerButton, GUILayout.Width(110), GUILayout.Height(26)))
                ClearCache();
            GUILayout.EndHorizontal();
        }
        GUILayout.Space(4);

        // Thanh tiêu đề kho lưu trữ + các nút quản lý kho
        GUILayout.BeginHorizontal();
        GUILayout.Label($"Kho nhạc Songs ({_entries.Length} bài):", _label);
#if UNITY_EDITOR || UNITY_STANDALONE_WIN
        if (GUILayout.Button("＋ Thêm bài...", _centerButton, GUILayout.Width(145), GUILayout.Height(30)))
            BrowseAndImportSong();
#endif
        if (GUILayout.Button("Mở thư mục", _centerButton, GUILayout.Width(120), GUILayout.Height(30)))
            OpenSongsFolder();
        if (GUILayout.Button("Làm mới", _centerButton, GUILayout.Width(95), GUILayout.Height(30)))
            RefreshSongs();
        GUILayout.EndHorizontal();

        // Ô tìm kiếm nhanh trong kho nhạc (khoá chiều rộng để chữ dài không đẩy nút xoá ra ngoài)
        GUILayout.BeginHorizontal();
        GUILayout.Label("Tìm:", _small, GUILayout.Width(38));
        bool hasSearch = !string.IsNullOrEmpty(_searchQuery);
        float searchW = Mathf.Max(120f, areaW - (hasSearch ? 88f : 50f));
        _searchQuery = GUILayout.TextField(_searchQuery, _field, GUILayout.Width(searchW), GUILayout.Height(28));
        if (hasSearch && GUILayout.Button("✕", _centerButton, GUILayout.Width(32), GUILayout.Height(28)))
            _searchQuery = "";
        GUILayout.EndHorizontal();

        if (!string.IsNullOrEmpty(_noticeText) && Time.realtimeSinceStartup < _noticeUntil)
            GUILayout.Label(_noticeText, _noticeStyle);

        if (_confirmDeletePath != null && Time.realtimeSinceStartup > _confirmDeleteUntil)
            _confirmDeletePath = null;

        string pendingDelete = null;
        string pendingPlay = null;
        _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.ExpandHeight(true), GUILayout.MinHeight(130));
        if (_entries.Length == 0)
        {
            GUILayout.Label($"(Kho nhạc đang trống. Bấm '＋ Thêm bài...' hoặc chép file .wav/.mp3/.ogg vào:\n{songsFolder})", _small);
        }
        else
        {
            string q = (_searchQuery ?? "").Trim();
            int shown = 0;
            for (int i = 0; i < _entries.Length; i++)
            {
                var entry = _entries[i];
                if (q.Length > 0 && entry.DisplayName.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                shown++;
                GUILayout.BeginHorizontal();
                bool confirming = string.Equals(_confirmDeletePath, entry.Path, StringComparison.OrdinalIgnoreCase);
                float delW = confirming ? 68f : 36f;
                float songBtnW = Mathf.Max(160f, areaW - delW - 36f);
                if (GUILayout.Button(entry.ButtonLabel, _button, GUILayout.Width(songBtnW), GUILayout.Height(34)))
                {
                    _confirmDeletePath = null;
                    pendingPlay = entry.Path;
                }
                if (GUILayout.Button(confirming ? "Xoá?" : "✕", _centerButton, GUILayout.Width(delW), GUILayout.Height(34)))
                {
                    if (confirming)
                        pendingDelete = entry.Path;
                    else
                    {
                        _confirmDeletePath = entry.Path;
                        _confirmDeleteUntil = Time.realtimeSinceStartup + 4f;
                    }
                }
                GUILayout.EndHorizontal();
            }
            if (shown == 0)
                GUILayout.Label($"Không tìm thấy bài nào khớp '{q}'.", _small);
        }
        GUILayout.EndScrollView();

        if (pendingDelete != null) DeleteFromLibrary(pendingDelete);
        else if (pendingPlay != null) BeginAnalysis(pendingPlay);

        GUILayout.Space(6);
        GUILayout.Label("Hoặc dán đường dẫn file nhạc bất kỳ:", _small);
        GUILayout.BeginHorizontal();
        // Khoá chiều rộng ô nhập theo vùng khả dụng để đường dẫn dài không đẩy 2 nút bên phải ra khỏi màn hình
        float pathFieldW = Mathf.Max(120f, areaW - 258f);
        _typedPath = GUILayout.TextField(_typedPath, _field, GUILayout.Width(pathFieldW), GUILayout.Height(32));
        if (GUILayout.Button("Lưu vào kho", _centerButton, GUILayout.Width(125), GUILayout.Height(32)))
            ImportToLibrary(_typedPath);
        if (GUILayout.Button("Chơi ngay", _centerButton, GUILayout.Width(115), GUILayout.Height(32)))
            BeginAnalysis(_typedPath);
        GUILayout.EndHorizontal();

        GUILayout.Space(8);
        GUILayout.BeginHorizontal();
        if (player != null && GUILayout.Button("Căn lại vị trí đứng", _centerButton, GUILayout.Height(32)))
            player.Recalibrate();
        if (calibrator != null && conductor.spawner != null &&
            GUILayout.Button($"Hiệu chỉnh độ trễ ({conductor.spawner.judgeLatency * 1000f:F0} ms)", _centerButton, GUILayout.Height(32)))
            calibrator.Begin();
        GUILayout.EndHorizontal();
        if (player != null)
            GUILayout.Label(player.IsCalibrated ? "Vị trí: đã căn mốc." : "Vị trí: đang căn mốc - đứng yên giữa khung hình.", _small);

        if (launcher != null)
        {
            GUILayout.Space(4);
            GUILayout.BeginHorizontal();
            GUILayout.Label($"Camera {launcher.cameraIndex}: {launcher.StatusLine}", _small, GUILayout.Width(250));
            if (GUILayout.Button("Đổi camera", _centerButton, GUILayout.Height(30))) launcher.NextCamera();
            if (GUILayout.Button(launcher.showCameraWindow ? "Ẩn cửa sổ camera" : "Xem camera", _centerButton, GUILayout.Height(30)))
                launcher.ToggleCameraWindow();
            GUILayout.EndHorizontal();
        }
    }

    void DrawAnalyzing()
    {
        float elapsed = Time.realtimeSinceStartup - _analysisStart;
        GUILayout.Label("ĐANG PHÂN TÍCH NHẠC", _title);
        GUILayout.Space(10);
        GUILayout.Label(_lastSongName, _label);
        GUILayout.Space(10);
        GUILayout.Label($"{_stageText}  ({elapsed:F0}s)", _label);
        GUILayout.Space(6);
        GUILayout.Label("Bài dài có thể mất vài chục giây.", _small);
        GUILayout.FlexibleSpace();
        if (GUILayout.Button("Huỷ", _button, GUILayout.Height(38)))
        {
            KillProcess();
            _state = State.Menu;
        }
    }

    void DrawError()
    {
        GUILayout.Label("CÓ LỖI", _title);
        GUILayout.Space(10);
        GUILayout.Label(_errorMessage, _label);
        GUILayout.FlexibleSpace();
        if (GUILayout.Button("Quay lại", _button, GUILayout.Height(38)))
            _state = State.Menu;
    }

    void DrawPlayingControls()
    {
        if (conductor.finished)
        {
            // RhythmConductor đang vẽ bảng "HẾT BÀI" ở phần trên; đặt nút ở nửa dưới màn hình
            float w = 260f, h = 44f, x = (Screen.width - w) / 2f, y = Screen.height * 0.62f;
            if (_lastClip != null && GUI.Button(new Rect(x, y, w, h), "Chơi lại", _button))
                conductor.StartWith(_lastClip, _lastMap);
            if (GUI.Button(new Rect(x, y + h + 10, w, h), "Chọn bài khác", _button))
                BackToMenu();
        }
        else
        {
            if (GUI.Button(new Rect(Screen.width / 2f - 90f, 10f, 180f, 34f), "Chọn bài khác", _button))
                BackToMenu();
            if (player != null && GUI.Button(new Rect(Screen.width / 2f + 100f, 10f, 200f, 34f), "Căn lại vị trí", _button))
                player.Recalibrate();
        }
    }

    void BackToMenu()
    {
        conductor.Stop();
        _confirmDeletePath = null;
        RefreshSongs();
        _state = State.Menu;
    }
}