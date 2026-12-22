// LatencyCalibrator.cs
// Đo ĐỘ TRỄ TỔNG của chuỗi: người chơi cử động -> webcam -> MediaPipe -> UDP -> Unity, rồi tự đặt
// ObstacleSpawner.judgeLatency (thời điểm chấm điểm muộn hơn lúc vật chạm bao nhiêu giây).
//
// Cách đo (giống màn "calibration" của game nhịp điệu):
//   - Phát tiếng tích-tắc đều (mặc định 12 nhịp, cách nhau 0,8 s) lên lịch bằng đồng hồ âm thanh (dspTime),
//     cùng đồng hồ RhythmConductor dùng cho bài nhạc thật.
//   - Người chơi ĐẤM hoặc NHẢY đúng lúc nghe tiếng. 3 nhịp đầu để làm quen, không tính.
//   - Mỗi sự kiện nhận được ở Unity được so với nhịp gần nhất: độ lệch = (lúc Unity nhận) - (lúc phát tiếng).
//   - Lấy MEDIAN các độ lệch (ít bị ảnh hưởng bởi vài lần sai nhịp) làm judgeLatency, lưu vào PlayerPrefs.
// Kết quả gồm cả độ trễ camera/xử lý lẫn thói quen phản ứng của chính người chơi, đúng thứ cần bù khi chấm điểm.
//
// Gắn vào GameObject "GameManager" (cùng chỗ với SongSelector). Các ô tham chiếu để trống cũng được, tự tìm.
// SongSelector có nút "Hiệu chỉnh độ trễ" trong menu để gọi Begin().

using System;
using System.Collections.Generic;
using UnityEngine;

public class LatencyCalibrator : MonoBehaviour
{
    public const string PrefKey = "judgeLatency";

    [Header("Tham chiếu (để trống = tự tìm)")]
    public UdpActionReceiver receiver;
    public ObstacleSpawner spawner;
    public RhythmConductor conductor;

    [Header("Thông số đo")]
    public int totalBeats = 12;
    public int warmupBeats = 3;
    [Tooltip("Khoảng cách giữa 2 nhịp (giây). Đủ lớn để độ trễ tới ~750 ms vẫn gán đúng nhịp mà không bị nhảy sang nhịp sau")]
    public float period = 1.0f;
    [Tooltip("Giây chờ từ lúc bấm tới nhịp đầu tiên")]
    public float lead = 2.0f;
    public int minSamples = 5;
    private const double EarlyBias = 0.20; // cửa sổ gán nhịp: [-0.20s, +(period - 0.20s)] để hỗ trợ độ trễ lớn (tới 750ms)

    private enum State { Idle, Running, Result }
    private State _state = State.Idle;

    private AudioSource _source;
    private AudioClip _clip;
    private double _beat0;                       // dspTime của nhịp số 0
    private readonly List<float> _offsets = new List<float>();
    private readonly HashSet<int> _usedBeats = new HashSet<int>();

    // Kết quả
    private float _median, _spread;
    private bool _enough;
    private GUIStyle _label, _title, _button, _small;

    public bool IsActive { get { return _state != State.Idle; } }

    void Start()
    {
        if (receiver == null) receiver = FindAnyObjectByType<UdpActionReceiver>();
        if (spawner == null) spawner = FindAnyObjectByType<ObstacleSpawner>();
        if (conductor == null) conductor = FindAnyObjectByType<RhythmConductor>();
        _source = gameObject.AddComponent<AudioSource>();   // nguồn riêng, không đụng AudioSource của RhythmConductor
        _source.playOnAwake = false;
        _source.loop = false;
    }

    public void Begin()
    {
        if (receiver == null || _source == null)
        {
            Debug.LogWarning("[LatencyCalibrator] Thiếu UdpActionReceiver trong scene.");
            return;
        }
        End();   // dọn lần chạy trước (nếu có)

        BuildClip();
        double dsp0 = AudioSettings.dspTime + 0.3;
        _beat0 = dsp0 + lead;
        _source.clip = _clip;
        _source.PlayScheduled(dsp0);

        _offsets.Clear();
        _usedBeats.Clear();
        receiver.OnActionReceived += OnPacket;
        _state = State.Running;
    }

    // Clip dài chứa sẵn toàn bộ tiếng tích-tắc: 1 lần PlayScheduled, các nhịp cách đều chính xác theo mẫu âm thanh
    void BuildClip()
    {
        const int sr = 44100;
        int total = (int)((lead + totalBeats * period + 0.9f) * sr);
        var data = new float[total];
        int clickLen = (int)(0.06f * sr);
        for (int b = 0; b < totalBeats; b++)
        {
            int s0 = (int)((lead + b * period) * sr);
            float amp = (b < warmupBeats) ? 0.5f : 0.8f;
            for (int i = 0; i < clickLen && s0 + i < total; i++)
            {
                float t = i / (float)sr;
                data[s0 + i] = Mathf.Sin(2f * Mathf.PI * 1000f * t) * Mathf.Exp(-t * 60f) * amp;
            }
        }
        if (_clip != null) Destroy(_clip);
        _clip = AudioClip.Create("latency_click", total, 1, sr, false);
        _clip.SetData(data, 0);
    }

    void OnPacket(ActionPacket p)
    {
        if (p.events == null || p.events.Length == 0) return;

        // Chỉ tính động tác dứt khoát (đấm / nhảy / đá); cúi là trạng thái liên tục nên không dùng
        bool any = false;
        foreach (var e in p.events)
            if (e == "punch" || e == "jump" || e == "kick") { any = true; break; }
        if (!any) return;

        // Trừ packetAge (độ trễ động MediaPipe + UDP) giống hệt PlayerActionController để không bù đúp
        double rel = AudioSettings.dspTime - Mathf.Clamp(p.packetAge, 0f, 0.35f) - _beat0;
        // Dịch tâm cửa sổ sang phía dương [-EarlyBias, period - EarlyBias] để máy trễ 400-750ms không bị làm tròn sang nhịp k+1 thành số âm
        int k = (int)Math.Floor((rel + EarlyBias) / period);
        if (k < warmupBeats || k >= totalBeats) return;

        double off = rel - k * period;
        if (off < -EarlyBias + 0.05 || off > period - EarlyBias - 0.05) return; // sát ranh giới giữa 2 nhịp -> mơ hồ, bỏ
        if (!_usedBeats.Add(k)) return;                                         // mỗi nhịp chỉ lấy 1 mẫu
        _offsets.Add((float)off);
    }

    void Update()
    {
        if (_state != State.Running) return;
        if (AudioSettings.dspTime > _beat0 + (totalBeats - 1) * period + 0.85) Finish();
    }

    void Finish()
    {
        End();

        _enough = _offsets.Count >= minSamples;
        if (_offsets.Count > 0)
        {
            var sorted = new List<float>(_offsets);
            sorted.Sort();
            int n = sorted.Count;
            _median = (n % 2 == 1) ? sorted[n / 2] : 0.5f * (sorted[n / 2 - 1] + sorted[n / 2]);

            float sum = 0f;
            foreach (var o in _offsets) sum += (o - _median) * (o - _median);
            _spread = Mathf.Sqrt(sum / n);
        }
        else { _median = 0f; _spread = 0f; }

        _state = State.Result;
    }

    // Dừng phát + bỏ đăng ký sự kiện
    void End()
    {
        if (_source != null) _source.Stop();
        if (receiver != null) receiver.OnActionReceived -= OnPacket;
    }

    void Apply()
    {
        // Đồng nhất với RhythmConductor.audioOffset: thời điểm chấm thực tế là hitTime + audioOffset + judgeLatency
        float audioOff = (conductor != null) ? conductor.audioOffset : 0f;
        float v = Mathf.Clamp(_median - audioOff, 0f, 0.75f);
        if (spawner != null) spawner.judgeLatency = v;
        PlayerPrefs.SetFloat(PrefKey, v);
        PlayerPrefs.Save();
        Debug.Log($"[LatencyCalibrator] Đã đặt judgeLatency = {v * 1000f:F0} ms (đo {_median * 1000f:F0} ms, audioOffset {audioOff * 1000f:+0;-0} ms, {_offsets.Count} mẫu, ±{_spread * 1000f:F0} ms)");
        _state = State.Idle;
    }

    void OnDestroy()
    {
        End();
        if (_clip != null) Destroy(_clip);
    }

    // ---------------- Giao diện ----------------
    void EnsureStyles()
    {
        if (_label != null) return;
        _label = new GUIStyle(GUI.skin.label) { fontSize = 20, wordWrap = true };
        _label.normal.textColor = Color.white;
        _title = new GUIStyle(_label) { fontSize = 30, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
        _small = new GUIStyle(_label) { fontSize = 15 };
        _small.normal.textColor = new Color(0.8f, 0.8f, 0.8f);
        _button = new GUIStyle(GUI.skin.button) { fontSize = 20 };
    }

    void OnGUI()
    {
        if (_state == State.Idle) return;
        EnsureStyles();

        float w = Mathf.Min(760f, Screen.width - 40f);
        float h = Mathf.Min(520f, Screen.height - 40f);
        var rect = new Rect((Screen.width - w) / 2f, (Screen.height - h) / 2f, w, h);
        GUI.color = new Color(0f, 0f, 0f, 0.9f);
        GUI.DrawTexture(rect, Texture2D.whiteTexture);
        GUI.color = Color.white;

        GUILayout.BeginArea(new Rect(rect.x + 20, rect.y + 15, rect.width - 40, rect.height - 30));
        GUILayout.Label("HIỆU CHỈNH ĐỘ TRỄ", _title);
        GUILayout.Space(10);
        if (_state == State.Running) DrawRunning();
        else DrawResult();
        GUILayout.EndArea();
    }

    void DrawRunning()
    {
        double rel = AudioSettings.dspTime - _beat0;
        GUILayout.Label("Nghe tiếng tích-tắc và ĐẤM (hoặc NHẢY) đúng lúc nghe tiếng, mỗi nhịp một lần.", _label);
        GUILayout.Label($"{warmupBeats} nhịp đầu để làm quen, không tính điểm. Đứng yên trong khung hình camera.", _small);
        GUILayout.Space(16);

        if (receiver != null && !receiver.hasPose)
            GUILayout.Label("⚠ Chưa thấy người chơi trong camera (kiểm tra action_server.py).", _label);

        // Ô nháy theo nhịp (dựa trên đồng hồ âm thanh)
        int k = (int)Math.Round(rel / period);
        double d = Math.Abs(rel - k * period);
        bool flash = rel > -0.1 && k >= 0 && k < totalBeats && d < 0.1;
        Rect box = GUILayoutUtility.GetRect(100f, 90f, GUILayout.ExpandWidth(false));
        GUI.color = flash ? Color.white : new Color(1f, 1f, 1f, 0.15f);
        GUI.DrawTexture(new Rect(box.x + 10, box.y, 90f, 90f), Texture2D.whiteTexture);
        GUI.color = Color.white;

        GUILayout.Space(10);
        string phase = rel < -0.1 ? "Chuẩn bị..." : $"Nhịp {Mathf.Clamp(k + 1, 1, totalBeats)}/{totalBeats}";
        GUILayout.Label($"{phase}    Đã ghi nhận: {_offsets.Count} mẫu", _label);

        GUILayout.FlexibleSpace();
        if (GUILayout.Button("Huỷ", _button, GUILayout.Height(38)))
        {
            End();
            _state = State.Idle;
        }
    }

    void DrawResult()
    {
        if (!_enough)
        {
            GUILayout.Label($"Chỉ ghi nhận được {_offsets.Count} mẫu (cần ít nhất {minSamples}).", _label);
            GUILayout.Label("Hãy chắc là camera thấy cả người, rồi cử động rõ hơn (đấm thẳng ra trước hoặc nhảy) đúng lúc nghe tiếng.", _small);
        }
        else
        {
            GUILayout.Label($"Độ trễ đo được: {_median * 1000f:F0} ms", _title);
            GUILayout.Label($"Từ {_offsets.Count} mẫu, dao động ±{_spread * 1000f:F0} ms", _label);
            float audioOff = (conductor != null) ? conductor.audioOffset : 0f;
            if (Mathf.Abs(audioOff) > 0.001f)
                GUILayout.Label($"Đang có Audio Offset {audioOff * 1000f:+0;-0} ms → judgeLatency sẽ đặt thành {Mathf.Clamp(_median - audioOff, 0f, 0.75f) * 1000f:F0} ms.", _small);
            if (_median - audioOff < 0f)
                GUILayout.Label("Bạn thường cử động SỚM hơn tiếng; giá trị âm sẽ được đặt về 0.", _small);
            if (_spread > 0.12f)
                GUILayout.Label("⚠ Độ dao động khá lớn — kết quả kém tin cậy, nên đo lại.", _small);
            GUILayout.Label($"Hiện tại: {(spawner != null ? spawner.judgeLatency * 1000f : 0f):F0} ms", _small);
        }

        GUILayout.FlexibleSpace();
        GUILayout.BeginHorizontal();
        if (_enough && GUILayout.Button("Áp dụng", _button, GUILayout.Height(40))) Apply();
        if (GUILayout.Button("Đo lại", _button, GUILayout.Height(40))) Begin();
        if (GUILayout.Button("Đóng", _button, GUILayout.Height(40))) _state = State.Idle;
        GUILayout.EndHorizontal();
    }
}
