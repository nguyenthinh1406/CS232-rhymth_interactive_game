// ActionServerLauncher.cs
// Tự chạy ngầm phần nhận dạng tư thế (action_server / GameTools.exe pose) khi game mở, và tự tắt khi game tắt
// -> người chơi chỉ cần mở 1 ứng dụng, không phải chạy Python bằng tay nữa.
//   - Nếu đã có action_server chạy sẵn (bạn tự chạy bằng tay để debug) thì không chạy thêm.
//   - Truyền --parent-pid để nếu game bị crash/đóng đột ngột thì phần Python cũng tự thoát (không treo camera).
//   - Hiển thị trạng thái (đang mở camera / sẵn sàng / lỗi + nút Thử lại) ở góc dưới phải màn hình.
// SongSelector tự thêm component này nếu scene chưa có; có thể gắn tay vào GameObject "NetworkManager".

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using UnityEngine;
using Debug = UnityEngine.Debug;

public class ActionServerLauncher : MonoBehaviour
{
    public enum Status { Idle, Starting, Running, External, Failed }

    [Header("Tham chiếu")]
    public UdpActionReceiver receiver;

    [Header("Khởi động")]
    public bool autoLaunch = true;
    [Tooltip("Số thứ tự camera (0 = camera mặc định). Đổi trong game bằng nút 'Đổi camera' - được ghi nhớ")]
    public int cameraIndex = 0;
    [Tooltip("lite = nhanh nhất (máy yếu), full = cân bằng, heavy = chính xác nhất nhưng chậm")]
    public string modelVariant = "full";
    [Tooltip("Hiện cửa sổ camera có vẽ khung xương (để kiểm tra nhận dạng)")]
    public bool showCameraWindow = false;
    [Tooltip("Quá số giây này chưa nhận được dữ liệu thì báo lỗi")]
    public float startupTimeout = 40f;

    [Header("Chế độ phát triển (Editor) - để trống = tự dò")]
    public string pythonExe = "";
    public string scriptPath = "";

    public Status State { get; private set; } = Status.Idle;
    public string StageText { get; private set; } = "";
    public string ErrorText { get; private set; } = "";

    private const string PrefCam = "cameraIndex";
    private const string PrefShow = "showCameraWindow";
    private const int MaxCameras = 4;

    private Process _proc;
    private readonly ConcurrentQueue<string> _lines = new ConcurrentQueue<string>();
    private readonly StringBuilder _err = new StringBuilder();
    private readonly object _errLock = new object();
    private float _startTime;
    private bool _readyLine;
    private GUIStyle _box, _btn;

    void Awake()
    {
        // Game phải chạy tiếp khi mất focus (vd. bấm vào cửa sổ camera): Player Settings đang để Run In Background = tắt,
        // khi đó game đứng hình nhưng nhạc vẫn phát -> lệch nhịp.
        Application.runInBackground = true;
    }

    void Start()
    {
        if (receiver == null) receiver = FindAnyObjectByType<UdpActionReceiver>();
        cameraIndex = PlayerPrefs.GetInt(PrefCam, cameraIndex);
        showCameraWindow = PlayerPrefs.GetInt(PrefShow, showCameraWindow ? 1 : 0) == 1;
        if (autoLaunch) StartCoroutine(LaunchIfNoExternal());
    }

    IEnumerator LaunchIfNoExternal()
    {
        _startTime = Time.realtimeSinceStartup;
        State = Status.Starting;
        StageText = "Kiểm tra...";
        yield return new WaitForSecondsRealtime(0.8f);
        if (receiver != null && receiver.SecondsSinceLastPacket < 0.5f)
        {
            State = Status.External;   // đã có action_server chạy sẵn
            Debug.Log("[ActionServerLauncher] Đã có action_server gửi dữ liệu sẵn -> không chạy thêm.");
            yield break;
        }
        Launch();
    }

    public void Launch()
    {
        Stop();
        if (receiver == null)
        {
            SetFailed("Không có UdpActionReceiver trong scene.");
            return;
        }

        string exe, prefix, workDir, error;
        if (!GameTools.Resolve("pose", pythonExe, scriptPath, out exe, out prefix, out workDir, out error))
        {
            SetFailed(error);
            return;
        }

        string args = $"{prefix} --port {receiver.listenPort} --cam {cameraIndex} --variant {modelVariant} " +
                      $"--parent-pid {Process.GetCurrentProcess().Id}" + (showCameraWindow ? " --show" : "");

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workDir,
        };
        psi.EnvironmentVariables["PYTHONUTF8"] = "1";
        psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

        lock (_errLock) { _err.Length = 0; }
        string dummy;
        while (_lines.TryDequeue(out dummy)) { }
        _readyLine = false;

        try
        {
            _proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            // BẮT BUỘC đọc stdout/stderr liên tục: không đọc thì bộ đệm pipe đầy và Python bị treo khi in log
            _proc.OutputDataReceived += (s, e) => { if (e.Data != null) _lines.Enqueue(e.Data); };
            _proc.ErrorDataReceived += (s, e) =>
            {
                if (e.Data == null) return;
                lock (_errLock)
                {
                    _err.AppendLine(e.Data);
                    if (_err.Length > 20000) _err.Remove(0, _err.Length - 10000);   // chỉ giữ phần cuối
                }
            };
            _proc.Start();
            _proc.BeginOutputReadLine();
            _proc.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            _proc = null;
            SetFailed($"Không chạy được '{exe}': {ex.Message}");
            return;
        }

        _startTime = Time.realtimeSinceStartup;
        State = Status.Starting;
        StageText = "Khởi động nhận dạng tư thế...";
        ErrorText = "";
        Debug.Log($"[ActionServerLauncher] Chạy: {exe} {args}");
    }

    public void Stop()
    {
        if (_proc != null)
        {
            try { if (!_proc.HasExited) _proc.Kill(); } catch { }
            try { _proc.Dispose(); } catch { }
            _proc = null;
        }
        if (State != Status.External) State = Status.Idle;
    }

    public void NextCamera()
    {
        if (State == Status.External)
        {
            Debug.LogWarning("[ActionServerLauncher] Đang dùng action_server chạy ngoài -> hãy đổi --cam ở cửa sổ đó thay vì chạy thêm tiến trình mới.");
            return;
        }
        cameraIndex = (cameraIndex + 1) % MaxCameras;
        PlayerPrefs.SetInt(PrefCam, cameraIndex);
        PlayerPrefs.Save();
        Launch();
    }

    public void ToggleCameraWindow()
    {
        if (State == Status.External)
        {
            Debug.LogWarning("[ActionServerLauncher] Đang dùng action_server chạy ngoài -> không mở thêm tiến trình thứ hai trên cùng cổng UDP.");
            return;
        }
        showCameraWindow = !showCameraWindow;
        PlayerPrefs.SetInt(PrefShow, showCameraWindow ? 1 : 0);
        PlayerPrefs.Save();
        Launch();
    }

    void SetFailed(string msg)
    {
        State = Status.Failed;
        ErrorText = msg;
        Debug.LogWarning("[ActionServerLauncher] " + msg);
    }

    void Update()
    {
        string line;
        while (_lines.TryDequeue(out line))
        {
            if (line.StartsWith("[STAGE]")) StageText = line.Substring(7).Trim();
            else if (line.StartsWith("[READY]")) _readyLine = true;
        }

        if (State == Status.Starting && _proc != null)
        {
            // Sẵn sàng khi đã thật sự nhận được gói tin (không chỉ dòng [READY]) -> chắc chắn UDP thông
            if (receiver != null && receiver.SecondsSinceLastPacket < 0.5f)
            {
                State = Status.Running;
                Debug.Log($"[ActionServerLauncher] Sẵn sàng sau {Time.realtimeSinceStartup - _startTime:F1}s.");
            }
            else if (_readyLine)
            {
                StageText = "Camera đã chạy, đang chờ dữ liệu...";
            }
            if (Time.realtimeSinceStartup - _startTime > startupTimeout)
            {
                // Bắt buộc tắt tiến trình bị treo trước khi báo lỗi để không giữ khóa camera (zombie process)
                string err = ErrorTail();
                Stop();
                SetFailed($"Quá {startupTimeout:F0} giây chưa nhận được dữ liệu từ camera.\n" + err);
            }
        }

        if ((State == Status.Starting || State == Status.Running) && _proc != null)
        {
            bool exited;
            try { exited = _proc.HasExited; } catch { exited = true; }
            if (exited)
            {
                int code = -1;
                try { _proc.WaitForExit(); code = _proc.ExitCode; } catch { }
                try { _proc.Dispose(); } catch { }
                _proc = null;
                SetFailed($"Phần nhận dạng tư thế đã dừng (mã {code}).\n" + ErrorTail());
            }
        }
    }

    // Ưu tiên dòng [ERROR] (thông báo tiếng Việt do script tự in), không có thì lấy vài dòng cuối stderr
    string ErrorTail()
    {
        string all;
        lock (_errLock) { all = _err.ToString(); }
        var lines = all.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            string t = lines[i].Trim();
            if (t.StartsWith("[ERROR]")) return t.Substring(7).Trim();
        }
        int from = Mathf.Max(0, lines.Length - 4);
        return string.Join("\n", lines, from, lines.Length - from).Trim();
    }

    void OnApplicationQuit() { Stop(); }
    void OnDestroy() { Stop(); }

    public string StatusLine
    {
        get
        {
            switch (State)
            {
                case Status.Running: return "sẵn sàng";
                case Status.External: return "đang dùng action_server chạy ngoài";
                case Status.Starting: return "đang khởi động...";
                case Status.Failed: return "LỖI";
                default: return "chưa chạy";
            }
        }
    }

    void OnGUI()
    {
        if (State != Status.Starting && State != Status.Failed) return;
        if (_box == null)
        {
            _box = new GUIStyle(GUI.skin.box) { fontSize = 16, alignment = TextAnchor.UpperLeft, wordWrap = true };
            _box.normal.textColor = Color.white;
            _box.padding = new RectOffset(10, 10, 8, 8);
            _btn = new GUIStyle(GUI.skin.button) { fontSize = 16 };
        }

        float w = 440f, h = State == Status.Failed ? 170f : 70f;
        var r = new Rect(Screen.width - w - 10f, Screen.height - h - 10f, w, h);
        if (State == Status.Starting)
        {
            float t = Time.realtimeSinceStartup - _startTime;
            GUI.Box(r, $"Camera {cameraIndex}: {StageText}  ({t:F0}s)\nLần đầu có thể mất 10-20 giây.", _box);
        }
        else
        {
            GUI.Box(r, $"Lỗi camera / nhận dạng tư thế:\n{ErrorText}", _box);
            float bw = 130f, by = r.yMax - 40f;
            if (GUI.Button(new Rect(r.x + 10, by, bw, 30), "Thử lại", _btn)) Launch();
            if (GUI.Button(new Rect(r.x + 20 + bw, by, bw, 30), "Đổi camera", _btn)) NextCamera();
        }
    }
}
