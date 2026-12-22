// ScoreManager.cs
// Chấm điểm kiểu osu: mỗi vật cản cho 1 kết quả PERFECT / GREAT / GOOD / MISS.
//   Điểm cơ bản 300 / 100 / 50 / 0, nhân hệ số combo (1 + combo/25, tối đa x5).
//   Độ chính xác = (300·P + 100·Gr + 50·Go) / (300 · tổng số vật)  -> hạng SS / S / A / B / C / D.
//   Kỷ lục điểm mỗi bài + độ khó lưu trong PlayerPrefs.
// Hiển thị bằng OnGUI (góc trên trái + chữ PERFECT/MISS nảy giữa màn hình).
// Gắn vào 1 GameObject bất kỳ (ví dụ "GameManager").

using UnityEngine;

public enum HitGrade { Perfect, Great, Good, Miss }

public class ScoreManager : MonoBehaviour
{
    public static ScoreManager Instance { get; private set; }

    [Header("Âm thanh phản hồi (SFX)")]
    [Tooltip("Phát âm thanh ngắn khi chấm PERFECT / GREAT / GOOD / MISS và khi đấm vỡ tường")]
    public bool enableSfx = true;
    [Range(0f, 1f)] public float sfxVolume = 0.55f;

    [Header("Kết quả (chỉ đọc)")]
    public long score;
    public int perfect, great, good;
    public int hits;      // số lần vượt qua thành công (PERFECT + GREAT + GOOD)
    public int misses;    // số lần bị trúng
    public int combo;
    public int bestCombo;
    public string lastResult = "";

    public int Total { get { return hits + misses; } }
    public float Accuracy
    {
        get { return Total == 0 ? 1f : (300f * perfect + 100f * great + 50f * good) / (300f * Total); }
    }
    public string Rank
    {
        get
        {
            if (Total == 0) return "-";
            if (great == 0 && good == 0 && misses == 0) return "SS";
            float a = Accuracy;
            if (a >= 0.95f) return "S";
            if (a >= 0.90f) return "A";
            if (a >= 0.80f) return "B";
            if (a >= 0.70f) return "C";
            return "D";
        }
    }

    // Chuỗi hiển thị chỉ dựng lại khi điểm thay đổi (tránh tạo rác GC mỗi frame trong OnGUI)
    private string _line1 = "", _line2 = "";
    private GUIStyle _style, _popupStyle, _subStyle;

    // Chữ nảy giữa màn hình
    private string _popup = "", _popupSub = "";
    private Color _popupColor = Color.white;
    private float _popupTime = -999f;
    private const float PopupDuration = 0.6f;

    // Âm thanh phản hồi tổng hợp (không cần file âm thanh ngoài)
    private AudioSource _sfxSource;
    private AudioClip _sfxPerfect, _sfxGreat, _sfxGood, _sfxMiss, _sfxPunch;

    void Awake()
    {
        Instance = this;
        InitSfx();
        RebuildText();
    }

    void OnDestroy()
    {
        if (Instance == this) Instance = null;
        if (_sfxPerfect != null) Destroy(_sfxPerfect);
        if (_sfxGreat != null) Destroy(_sfxGreat);
        if (_sfxGood != null) Destroy(_sfxGood);
        if (_sfxMiss != null) Destroy(_sfxMiss);
        if (_sfxPunch != null) Destroy(_sfxPunch);
    }

    void InitSfx()
    {
        _sfxSource = gameObject.AddComponent<AudioSource>();
        _sfxSource.playOnAwake = false;
        _sfxSource.loop = false;

        _sfxPerfect = BuildTone("sfx_perfect", 0.11f, 880f, 1320f, 38f, 0.75f);
        _sfxGreat   = BuildTone("sfx_great",   0.09f, 660f, 0f,    42f, 0.70f);
        _sfxGood    = BuildTone("sfx_good",    0.08f, 490f, 0f,    48f, 0.60f);
        _sfxMiss    = BuildSweep("sfx_miss",   0.14f, 150f, 85f,   22f, 0.75f);
        _sfxPunch   = BuildPunch("sfx_punch",  0.10f);
    }

    static AudioClip BuildTone(string name, float dur, float f1, float f2, float decay, float amp)
    {
        const int sr = 44100;
        int n = Mathf.Max(1, (int)(dur * sr));
        var data = new float[n];
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)sr;
            float env = Mathf.Min(1f, t / 0.003f) * Mathf.Exp(-t * decay);
            float s = Mathf.Sin(2f * Mathf.PI * f1 * t);
            if (f2 > 0f) s = 0.65f * s + 0.35f * Mathf.Sin(2f * Mathf.PI * f2 * t);
            data[i] = s * env * amp;
        }
        var clip = AudioClip.Create(name, n, 1, sr, false);
        clip.SetData(data, 0);
        return clip;
    }

    static AudioClip BuildSweep(string name, float dur, float fStart, float fEnd, float decay, float amp)
    {
        const int sr = 44100;
        int n = Mathf.Max(1, (int)(dur * sr));
        var data = new float[n];
        float phase = 0f;
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)sr;
            float freq = Mathf.Lerp(fStart, fEnd, t / dur);
            phase += 2f * Mathf.PI * freq / sr;
            float env = Mathf.Min(1f, t / 0.004f) * Mathf.Exp(-t * decay);
            data[i] = Mathf.Sin(phase) * env * amp;
        }
        var clip = AudioClip.Create(name, n, 1, sr, false);
        clip.SetData(data, 0);
        return clip;
    }

    static AudioClip BuildPunch(string name, float dur)
    {
        const int sr = 44100;
        int n = Mathf.Max(1, (int)(dur * sr));
        var data = new float[n];
        uint seed = 0x12345678u;
        for (int i = 0; i < n; i++)
        {
            float t = i / (float)sr;
            // Xorshift nhanh tạo tiếng va đập/vỡ tường giòn + tiếng trầm 120 Hz
            seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5;
            float noise = ((seed & 0xFFFF) / 32768f) - 1f;
            float thump = Mathf.Sin(2f * Mathf.PI * 120f * t) * Mathf.Exp(-t * 45f);
            float crack = noise * Mathf.Exp(-t * 65f);
            data[i] = Mathf.Clamp((0.55f * thump + 0.45f * crack) * 0.85f, -1f, 1f);
        }
        var clip = AudioClip.Create(name, n, 1, sr, false);
        clip.SetData(data, 0);
        return clip;
    }

    void PlaySfx(ObstacleType type, HitGrade grade)
    {
        if (!enableSfx || _sfxSource == null || sfxVolume <= 0f) return;
        AudioClip c = grade == HitGrade.Perfect ? _sfxPerfect :
                      grade == HitGrade.Great   ? _sfxGreat :
                      grade == HitGrade.Good    ? _sfxGood : _sfxMiss;
        if (c != null) _sfxSource.PlayOneShot(c, sfxVolume);
        if (type == ObstacleType.PunchWall && grade != HitGrade.Miss && _sfxPunch != null)
            _sfxSource.PlayOneShot(_sfxPunch, sfxVolume * 0.85f);
    }

    public void ResetScore()
    {
        score = 0;
        perfect = great = good = 0;
        hits = 0;
        misses = 0;
        combo = 0;
        bestCombo = 0;
        lastResult = "";
        _popup = _popupSub = "";
        _popupTime = -999f;
        RebuildText();
    }

    public static Color GradeColor(HitGrade g)
    {
        switch (g)
        {
            case HitGrade.Perfect: return new Color(0.3f, 0.85f, 1f);
            case HitGrade.Great: return new Color(0.25f, 1f, 0.35f);
            case HitGrade.Good: return new Color(1f, 0.85f, 0.2f);
            default: return new Color(1f, 0.15f, 0.15f);
        }
    }

    static int BaseScore(HitGrade g)
    {
        switch (g)
        {
            case HitGrade.Perfect: return 300;
            case HitGrade.Great: return 100;
            case HitGrade.Good: return 50;
            default: return 0;
        }
    }

    // timingError: giây, âm = sớm, dương = muộn (NaN nếu loại vật không chấm theo thời gian)
    public void Report(ObstacleType type, HitGrade grade, float timingError, string reason)
    {
        if (grade == HitGrade.Miss)
        {
            misses++;
            combo = 0;
            lastResult = reason != null ? $"TRÚNG - {type} ({reason})" : $"TRÚNG - {type}";
        }
        else
        {
            if (grade == HitGrade.Perfect) perfect++;
            else if (grade == HitGrade.Great) great++;
            else good++;
            hits++;
            // Phép tính số nguyên chính xác (300, 100, 50 đều chia hết cho 25), tránh sai số float32 cắt hụt 1 điểm
            score += BaseScore(grade) * (25L + Mathf.Min(combo, 100)) / 25L;
            combo++;
            bestCombo = Mathf.Max(bestCombo, combo);
            lastResult = $"{grade.ToString().ToUpperInvariant()} - {type}";
        }

        _popup = grade.ToString().ToUpperInvariant();
        _popupColor = GradeColor(grade);
        if (!float.IsNaN(timingError) && grade != HitGrade.Perfect)
            _popupSub = timingError < 0 ? $"sớm {-timingError * 1000f:F0} ms" : $"muộn {timingError * 1000f:F0} ms";
        else
            _popupSub = reason ?? "";
        _popupTime = Time.unscaledTime;
        PlaySfx(type, grade);
        RebuildText();
    }

    // Tương thích code cũ
    public void Report(bool success, ObstacleType type)
    {
        Report(type, success ? HitGrade.Great : HitGrade.Miss, float.NaN, null);
    }

    // Đọc kỷ lục đã lưu cho 1 cặp (tên file nhạc | độ khó). Trả về 0 nếu chưa có.
    public static long GetHighScore(string key)
    {
        string k = "hs_" + key;
        long old = 0;
        if (PlayerPrefs.HasKey(k)) long.TryParse(PlayerPrefs.GetString(k), out old);
        return old;
    }

    // Gọi 1 lần khi hết bài. Trả về true nếu là kỷ lục mới; best = kỷ lục (sau khi cập nhật).
    public bool FinalizeSong(string key, out long best)
    {
        string k = "hs_" + key;
        long old = GetHighScore(key);
        bool isNew = score > old && Total > 0;
        if (isNew)
        {
            PlayerPrefs.SetString(k, score.ToString());   // PlayerPrefs không có kiểu long
            PlayerPrefs.Save();
        }
        best = isNew ? score : old;
        return isNew;
    }

    void RebuildText()
    {
        _line1 = $"Điểm: {score:N0}    Độ chính xác: {Accuracy * 100f:F1}%";
        _line2 = $"Combo: {combo}x (cao nhất {bestCombo})    P {perfect} · Gr {great} · Go {good} · Miss {misses}";
    }

    void OnGUI()
    {
        if (_style == null)
        {
            _style = new GUIStyle(GUI.skin.label) { fontSize = 22, fontStyle = FontStyle.Bold };
            _style.normal.textColor = Color.white;
            _popupStyle = new GUIStyle(_style) { fontSize = 44, alignment = TextAnchor.MiddleCenter };
            _subStyle = new GUIStyle(_style) { fontSize = 20, alignment = TextAnchor.MiddleCenter };
        }
        GUI.Label(new Rect(15, 10, 900, 30), _line1, _style);
        GUI.Label(new Rect(15, 40, 900, 30), _line2, _style);
        GUI.Label(new Rect(15, 70, 900, 30), lastResult, _style);

        float age = Time.unscaledTime - _popupTime;
        if (age < PopupDuration && _popup.Length > 0)
        {
            float k = age / PopupDuration;
            Color old = GUI.color;
            GUI.color = new Color(_popupColor.r, _popupColor.g, _popupColor.b, 1f - k * k);
            float y = Screen.height * 0.38f - 30f * k;          // trôi nhẹ lên trên rồi mờ dần
            GUI.Label(new Rect(0, y, Screen.width, 60), _popup, _popupStyle);
            if (_popupSub.Length > 0)
                GUI.Label(new Rect(0, y + 48, Screen.width, 30), _popupSub, _subStyle);
            GUI.color = old;
        }
    }
}
