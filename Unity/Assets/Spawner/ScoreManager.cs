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
            float a = Accuracy;
            if (a >= 0.999f) return "SS";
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

    void Awake()
    {
        Instance = this;
        RebuildText();
    }

    void OnDestroy()
    {
        if (Instance == this) Instance = null;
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
            score += (long)(BaseScore(grade) * (1f + Mathf.Min(combo, 100) / 25f));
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
        RebuildText();
    }

    // Tương thích code cũ
    public void Report(bool success, ObstacleType type)
    {
        Report(type, success ? HitGrade.Great : HitGrade.Miss, float.NaN, null);
    }

    // Gọi 1 lần khi hết bài. Trả về true nếu là kỷ lục mới; best = kỷ lục (sau khi cập nhật).
    public bool FinalizeSong(string key, out long best)
    {
        string k = "hs_" + key;
        long old = 0;
        if (PlayerPrefs.HasKey(k)) long.TryParse(PlayerPrefs.GetString(k), out old);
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
