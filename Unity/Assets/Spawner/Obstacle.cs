// Obstacle.cs
// Mỗi vật thể có 1 "thời điểm chạm" (hitTime). Vị trí được TÍNH LẠI mỗi frame từ đồng hồ:
//     z = judgeZ + speed * (hitTime - bâyGiờ)
// nên đúng hitTime thì vật nằm chính xác tại người chơi, không bị lệch dần như kiểu cộng dồn
// theo deltaTime. "Bây giờ" là đồng hồ bài nhạc (RhythmConductor.SongTime) khi chơi theo nhạc,
// hoặc Time.time khi ở chế độ tự sinh để test.
//
// CHẤM ĐIỂM KIỂU OSU. Thời điểm lý tưởng T* = hitTime + judgeLatency (bù độ trễ webcam + xử lý ảnh,
// đo bằng LatencyCalibrator). Động tác dứt khoát được chấm theo ĐỘ LỆCH thời gian so với T*:
//   Jump       -> cú nhảy trong cửa sổ [T* - jumpWindow, T* + lateWindow]; hết cửa sổ mà vẫn đang
//                 trên không (nhảy rất sớm) thì vẫn qua nhưng chỉ GOOD
//   PunchWall  -> cú đấm trong cửa sổ [T* - (thời gian tường đi hết punchReach + punchLead), T* + lateWindow]
//   |lệch| <= perfectWindow -> PERFECT, <= greatWindow -> GREAT, còn lại -> GOOD
// Động tác trạng thái được chấm tại T*:
//   Crouch     -> đang cúi: PERFECT; vừa đứng dậy trong crouchGrace giây: GOOD
//   DodgeLeft/Right -> lệch đủ dodgeThreshold mét về đúng phía: GREAT; lệch dư thêm 0,2 m: PERFECT
// Mỗi cú nhảy / cú đấm chỉ được tính cho 1 vật (bản cũ 1 cú đấm có thể "ăn" luôn bức tường kế tiếp).
//
// Không dùng vật lý/Collider. Script này do ObstacleSpawner tự gắn và khởi tạo (Init).

using UnityEngine;

public class Obstacle : MonoBehaviour
{
    public ObstacleType type;

    private ObstacleSpawner _s;
    private PlayerActionController _player;
    private RhythmConductor _conductor;   // null = chế độ tự sinh (dùng Time.time)
    private float _hitTime;
    private float _speed;                 // tốc độ bay riêng của vật này (m/s) - có thể khác tốc độ gốc theo cường độ nhạc
    private float _judgeZ;                // toạ độ Z của người chơi (nơi chấm điểm)
    private float _centerX;               // X chính giữa (vị trí xuất phát của người chơi)

    private bool _judged;
    public float HitTime => _hitTime;
    public bool IsJudged => _judged;
    private float _idealReal;             // T* quy ra đồng hồ Time.time (đồng hồ ghi thời điểm sự kiện của người chơi)
    private Renderer[] _renderers;
    private MaterialPropertyBlock _mpb;
    private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
    private static readonly int ColorId = Shader.PropertyToID("_Color");

    public void Init(ObstacleType t, ObstacleSpawner spawner, PlayerActionController player,
                     RhythmConductor conductor, float hitTime, float judgeZ, float centerX, float speed)
    {
        type = t;
        _s = spawner;
        _player = player;
        _conductor = conductor;
        _hitTime = hitTime;
        _speed = speed;
        _judgeZ = judgeZ;
        _centerX = centerX;
        _renderers = GetComponentsInChildren<Renderer>();
    }

    float Now()
    {
        return (_conductor != null) ? _conductor.SongTime : Time.time;
    }

    void Update()
    {
        float timeToHit = _hitTime - Now();

        Vector3 p = transform.position;
        transform.position = new Vector3(p.x, p.y, _judgeZ + _speed * timeToHit);

        if (!_judged)
        {
            // Đồng hồ bài nhạc và Time.time chạy cùng tốc độ nên T* (theo Time.time) = bây giờ + thời gian còn lại tới T*
            float toIdeal = timeToHit + _s.judgeLatency;
            _idealReal = Time.time + toIdeal;

            switch (type)
            {
                case ObstacleType.Jump:      UpdateJump(toIdeal); break;
                case ObstacleType.PunchWall: UpdatePunchWall(toIdeal); break;
                // Trạng thái (Cúi / Né) đọc trực tiếp trên Unity (đã trễ 1 khoảng PipelineLatencySeconds so với lúc chụp webcam),
                // nên cộng thêm PipelineLatencySeconds để thời điểm chấm khớp tuyệt đối với Jump/PunchWall đã trừ packetAge.
                default: if (toIdeal + _player.PipelineLatencySeconds <= 0f) JudgeState(); break;
            }
        }

        // Chỉ dọn dẹp SAU KHI đã chấm điểm và trôi qua sau lưng người chơi (tránh xoá mất vật trước lúc chấm MISS khi tốc độ/độ trễ cao)
        if (_judged && transform.position.z < _judgeZ - 6f) Destroy(gameObject);
    }

    // ---------- Nhảy: theo thời điểm cú nhảy ----------
    void UpdateJump(float toIdeal)
    {
        float tj = _player.LastJumpTime;
        if (_s.IsEarliestUnjudged(this) &&
            tj > _player.ConsumedJumpTime &&
            tj >= _idealReal - _s.jumpWindow && tj <= _idealReal + _s.lateWindow)
        {
            _player.ConsumedJumpTime = tj;
            float err = tj - _idealReal;
            Finish(GradeTiming(err), err, null);
            return;
        }

        if (toIdeal <= -_s.lateWindow)
        {
            // Nhảy sớm hơn cửa sổ nhưng vẫn đang trên không (và cú nhảy đó chưa bị vật trước dùng) -> vẫn qua được
            if (!_player.IsGrounded && tj > _player.ConsumedJumpTime)
            {
                _player.ConsumedJumpTime = tj;
                Finish(HitGrade.Good, float.NaN, "nhảy quá sớm");
            }
            else Finish(HitGrade.Miss, float.NaN, "không thấy nhảy");
        }
    }

    // ---------- Tường: theo thời điểm cú đấm ----------
    void UpdatePunchWall(float toIdeal)
    {
        // Cửa sổ sớm = thời gian tường đi hết tầm đấm (theo TỐC ĐỘ GỐC để công bằng) + punchLead
        float early = _s.punchReach / Mathf.Max(_s.speed, 0.01f) + _s.punchLead;
        float tp = _player.LastPunchTime;
        if (_s.IsEarliestUnjudged(this) &&
            tp > _player.ConsumedPunchTime &&
            tp >= _idealReal - early && tp <= _idealReal + _s.lateWindow)
        {
            _player.ConsumedPunchTime = tp;
            float err = tp - _idealReal;
            Finish(GradeTiming(err), err, null);
            return;
        }

        if (toIdeal <= -_s.lateWindow)
            Finish(HitGrade.Miss, float.NaN, "không thấy đấm");
    }

    // ---------- Cúi / né: theo trạng thái tại T* ----------
    void JudgeState()
    {
        HitGrade g = HitGrade.Miss;
        string why = null;

        switch (type)
        {
            case ObstacleType.Crouch:
                if (_player.IsCrouching) g = HitGrade.Perfect;
                else if (Time.time - _player.LastCrouchTime <= _s.crouchGrace) g = HitGrade.Good;
                else why = "chưa cúi";
                break;

            case ObstacleType.DodgeLeft:
            case ObstacleType.DodgeRight:
            {
                float offset = _player.transform.position.x - _centerX;   // dương = lệch sang +X
                bool wantLeft = (type == ObstacleType.DodgeLeft);
                if (_s.invertLeftRight) wantLeft = !wantLeft;              // +X có thể là "trái" tuỳ hướng camera
                float signed = wantLeft ? -offset : offset;                // dương = lệch về đúng phía cần né
                if (signed >= _s.dodgeThreshold + 0.2f) g = HitGrade.Perfect;
                else if (signed >= _s.dodgeThreshold) g = HitGrade.Great;
                else why = $"lệch {signed:+0.00;-0.00} m, cần {_s.dodgeThreshold:F2} m";
                break;
            }
        }

        Finish(g, float.NaN, why);
    }

    HitGrade GradeTiming(float err)
    {
        float a = Mathf.Abs(err);
        if (a <= _s.perfectWindow) return HitGrade.Perfect;
        if (a <= _s.greatWindow) return HitGrade.Great;
        return HitGrade.Good;
    }

    // ---------- Kết quả ----------
    void Finish(HitGrade grade, float timingError, string reason)
    {
        _judged = true;
        bool success = grade != HitGrade.Miss;
        if (ScoreManager.Instance != null) ScoreManager.Instance.Report(type, grade, timingError, reason);
        Debug.Log($"[Obstacle] {type}: {grade}" +
                  (float.IsNaN(timingError) ? "" : $" ({timingError * 1000f:+0;-0} ms)") +
                  (reason != null ? $" - {reason}" : ""));

        Tint(ScoreManager.GradeColor(grade));

        // Tường vỡ thì biến mất luôn; vật khác cứ trôi qua rồi bị dọn ở Update()
        if (type == ObstacleType.PunchWall && success)
            Destroy(gameObject, 0.1f);
    }

    // Đổi màu bằng MaterialPropertyBlock: không tạo thêm bản sao Material cho mỗi vật cản.
    // Đặt cả _BaseColor (URP/Lit) lẫn _Color (Standard) nên chạy được với cả 2 pipeline.
    void Tint(Color c)
    {
        if (_renderers == null) return;
        if (_mpb == null) _mpb = new MaterialPropertyBlock();
        foreach (var r in _renderers)
        {
            if (r == null) continue;
            r.GetPropertyBlock(_mpb);
            _mpb.SetColor(BaseColorId, c);
            _mpb.SetColor(ColorId, c);
            r.SetPropertyBlock(_mpb);
        }
    }

    void OnDestroy()
    {
        if (_s != null) _s.UnregisterObstacle(this);
    }
}
