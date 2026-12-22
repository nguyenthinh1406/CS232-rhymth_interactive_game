// PlayerActionController.cs
// Điều khiển nhân vật từ gói tin của action_server.py.
//
// VỊ TRÍ (mặc định: tuyệt đối, useAbsolutePosition = true):
//   action_server gửi pos_x / pos_z = vị trí người chơi so với camera (mét, ước lượng từ ảnh).
//   Script ghi nhớ vị trí lúc "căn mốc" (Recalibrate) rồi đặt nhân vật ở
//       vị trí_xuất_phát + (pos_hiện_tại - pos_lúc_căn_mốc)
//   nên đứng yên là nhân vật đứng yên, bước sang trái 0,5 m là lệch trái 0,5 m, bước về tâm là về tâm.
//   Bản cũ cộng dồn độ dịch từng frame (move_dx/dz) nên sai số tích luỹ làm vị trí trôi dần; cách này không trôi.
//   Căn mốc tự chạy ở những gói đầu tiên, và có thể gọi lại bất cứ lúc nào (nút trong menu, đầu mỗi bài).
//   Bật useAbsolutePosition = false để quay lại cách cộng dồn cũ.
//
// jump/punch/kick là sự kiện rời rạc (bắn 1 lần kèm cooldown từ phía Python).
// crouch là trạng thái liên tục.

using UnityEngine;

[RequireComponent(typeof(CharacterController))]
public class PlayerActionController : MonoBehaviour
{
    [Header("Tham chiếu")]
    public UdpActionReceiver receiver;
    public Animator animator;            // có thể để trống nếu chưa có animation

    [Header("Vật lý")]
    public float gravity = -18f;
    public float jumpForce = 6f;

    [Header("Vị trí")]
    [Tooltip("Bật: đặt nhân vật theo vị trí tuyệt đối của người chơi (không trôi). Tắt: cộng dồn độ dịch như bản cũ")]
    public bool useAbsolutePosition = true;
    [Tooltip("Độ bám theo vị trí mục tiêu: lớn = sát hơn, nhỏ = mượt hơn")]
    [Range(2f, 40f)] public float positionSmoothing = 18f;
    [Tooltip("Hệ số nhân độ lệch ngang (1 = bước 1 m ngoài đời, nhân vật lệch 1 m)")]
    public float lateralGain = 1f;
    [Tooltip("Hệ số nhân độ lệch tiến/lùi (mặc định 0 để nhân vật giữ đúng mặt phẳng chấm điểm Z của vật cản)")]
    public float depthGain = 0f;
    [Tooltip("Thời gian (giây) lấy trung bình vị trí khi căn mốc")]
    public float calibrationSeconds = 0.5f;

    [Header("Hiệu chỉnh chiều di chuyển")]
    [Tooltip("Bật nếu bước sang phải ngoài đời mà nhân vật lại đi sang trái")]
    public bool flipX = false;
    [Tooltip("Bật nếu tiến lại gần camera mà nhân vật lại lùi ra sau")]
    public bool flipZ = false;
    public float crouchSpeedMultiplier = 0.5f;   // chỉ dùng ở chế độ cộng dồn cũ

    [Header("Giới hạn & an toàn")]
    [Tooltip("Nhân vật không đi lệch tâm quá số mét này")]
    public float maxLateralOffset = 1.5f;
    [Tooltip("Giới hạn đi tiến/lùi so với vị trí ban đầu (mét)")]
    public float maxDepthOffset = 1.0f;
    [Tooltip("Quá số giây này không nhận được gói tin nào thì coi như mất tín hiệu (huỷ trạng thái cúi đang kẹt)")]
    public float staleTimeout = 0.5f;

    [Header("Gỡ lỗi")]
    [Tooltip("Hiện ô thông tin nhỏ góc dưới trái: số gói tin/giây, có thấy người không, độ lệch, sự kiện gần nhất")]
    public bool showDebugHud = true;

    // Trạng thái chỉ đọc - Obstacle dùng để chấm va chạm
    public Vector3 Origin => _origin;
    public float PipelineLatencySeconds => (receiver != null) ? Mathf.Clamp(receiver.PipelineLatencyMs * 0.001f, 0f, 0.35f) : 0f;
    public bool IsCrouching { get; private set; }
    public bool IsGrounded => _controller.isGrounded;
    public bool IsCalibrated { get; private set; }
    public float LastJumpTime { get; private set; } = -999f;
    public float LastPunchTime { get; private set; } = -999f;
    public float LastKickTime { get; private set; } = -999f;
    public float LastCrouchTime { get; private set; } = -999f;
    // Thời điểm cú nhảy / cú đấm đã được 1 vật cản "dùng" để chấm (để 1 động tác không tính cho 2 vật)
    [System.NonSerialized] public float ConsumedJumpTime = -999f;
    [System.NonSerialized] public float ConsumedPunchTime = -999f;

    private CharacterController _controller;
    private Vector3 _velocity;
    private Vector3 _pendingMove; // chế độ cũ: cộng dồn move_dx/dz giữa 2 lần Update
    private Vector3 _origin;      // vị trí xuất phát, làm tâm cho giới hạn đi lệch
    private float _lastPacketTime;

    // Thông tin gỡ lỗi
    private int _pktCount;
    private float _pktRateStart, _pktRate;
    private bool _lastHasPose;
    private string _lastEvent = "-";
    private float _lastEventTime = -999f;
    private string _hudText = "";
    private float _hudNextUpdate;
    private GUIStyle _hudStyle;

    // Căn mốc vị trí tuyệt đối
    private bool _calibrating = true;
    private float _calStart;
    private int _calCount;
    private float _sumX, _sumZ;
    private float _refX, _refZ;
    private float _offX, _offZ;   // độ lệch mục tiêu so với vị trí xuất phát (mét, đã nhân gain + flip)

    // Băm tên tham số Animator 1 lần thay vì băm chuỗi mỗi gói tin
    private static readonly int JumpHash = Animator.StringToHash("Jump");
    private static readonly int PunchHash = Animator.StringToHash("Punch");
    private static readonly int KickHash = Animator.StringToHash("Kick");
    private static readonly int CrouchHash = Animator.StringToHash("IsCrouching");

    void Awake()
    {
        _controller = GetComponent<CharacterController>();
        _origin = transform.position;
        _lastPacketTime = Time.time;
    }

    void OnEnable()
    {
        if (receiver != null) receiver.OnActionReceived += HandleAction;
    }

    void OnDisable()
    {
        if (receiver != null) receiver.OnActionReceived -= HandleAction;
    }

    // Đặt vị trí đang đứng của người chơi làm "tâm" (nhân vật về vị trí xuất phát).
    // Người chơi nên đứng yên ~0,5 giây ngay sau khi gọi.
    [ContextMenu("Recalibrate")]
    public void Recalibrate()
    {
        _calibrating = true;
        IsCalibrated = false;
        _calCount = 0;
        _sumX = _sumZ = 0f;
        _offX = _offZ = 0f;
        var retargeter = GetComponent<PoseRetargeter>();
        if (retargeter != null) retargeter.RecalibrateRoot();
    }

    // Được gọi mỗi khi có gói UDP mới (có thể vài lần giữa 2 frame Unity)
    private void HandleAction(ActionPacket p)
    {
        _lastPacketTime = Time.time;
        _pktCount++;

        bool hasPose = p.kpts != null && p.kpts.Length > 0;
        _lastHasPose = hasPose;
        if (useAbsolutePosition)
        {
            if (hasPose) UpdateAbsolute(p);
        }
        else
        {
            // Ảnh webcam không lật gương -> bước sang PHẢI ngoài đời làm x ảnh GIẢM (âm), cần đảo dấu cho khớp PoseRetargeter & +X màn hình
            float dx = (flipX ? p.move_dx : -p.move_dx);
            float dz = (flipZ ? -p.move_dz : p.move_dz);
            float mult = p.crouch ? crouchSpeedMultiplier : 1f;
            _pendingMove += new Vector3(dx, 0, dz) * mult;
        }

        // Lùi mốc thời điểm sự kiện về đúng lúc chụp ảnh từ webcam (bù trễ động MediaPipe + UDP từng frame)
        float eventTime = Time.time - Mathf.Clamp(p.packetAge, 0f, 0.35f);

        if (p.events != null)
        {
            foreach (var e in p.events)
            {
                _lastEvent = e;
                _lastEventTime = Time.time;
                switch (e)
                {
                    case "jump":
                        LastJumpTime = Mathf.Max(LastJumpTime, eventTime);
                        if (_controller.isGrounded)
                        {
                            _velocity.y = jumpForce;
                            if (animator != null) animator.SetTrigger(JumpHash);
                        }
                        break;
                    case "punch":
                        LastPunchTime = Mathf.Max(LastPunchTime, eventTime);
                        if (animator != null) animator.SetTrigger(PunchHash);
                        break;
                    case "kick":
                        LastKickTime = Mathf.Max(LastKickTime, eventTime);
                        if (animator != null) animator.SetTrigger(KickHash);
                        break;
                }
            }
        }

        // Crouch là trạng thái liên tục đọc tại thời điểm Unity nhận gói -> dùng Time.time để giữ nguyên cửa sổ crouchGrace
        IsCrouching = p.crouch;
        if (p.crouch) LastCrouchTime = Time.time;
        if (animator != null) animator.SetBool(CrouchHash, p.crouch);
    }

    void UpdateAbsolute(ActionPacket p)
    {
        if (_calibrating)
        {
            if (_calCount == 0) _calStart = Time.time;
            _sumX += p.pos_x;
            _sumZ += p.pos_z;
            _calCount++;
            if (_calCount >= 5 && Time.time - _calStart >= calibrationSeconds)
            {
                _refX = _sumX / _calCount;
                _refZ = _sumZ / _calCount;
                _calibrating = false;
                IsCalibrated = true;
            }
            return;
        }

        // Ảnh webcam không lật gương: bước sang PHẢI ngoài đời làm pos_x GIẢM -> đảo dấu để nhân vật đi sang +X (khớp PoseRetargeter & DodgeRight).
        // pos_z: lớn = xa camera hơn (nên lại gần => z nhân vật tăng).
        _offX = -(p.pos_x - _refX) * lateralGain * (flipX ? -1f : 1f);
        _offZ = -(p.pos_z - _refZ) * depthGain * (flipZ ? -1f : 1f);
    }

    void Update()
    {
        // Mất tín hiệu từ action_server (tắt script / rút camera): bỏ trạng thái cúi đang kẹt
        if (IsCrouching && Time.time - _lastPacketTime > staleTimeout)
        {
            IsCrouching = false;
            if (animator != null) animator.SetBool(CrouchHash, false);
        }

        if (_controller.isGrounded && _velocity.y < 0)
            _velocity.y = -2f;
        _velocity.y += gravity * Time.deltaTime;

        Vector3 pos = transform.position;
        if (useAbsolutePosition)
        {
            float tx = _origin.x + Mathf.Clamp(_offX, -maxLateralOffset, maxLateralOffset);
            float tz = _origin.z + Mathf.Clamp(_offZ, -maxDepthOffset, maxDepthOffset);
            float k = 1f - Mathf.Exp(-positionSmoothing * Time.deltaTime);   // độc lập FPS
            _pendingMove = new Vector3((tx - pos.x) * k, 0f, (tz - pos.z) * k);
        }
        else
        {
            // Chế độ cộng dồn cũ: giữ nhân vật trong khoảng cho phép quanh vị trí xuất phát
            _pendingMove.x = Mathf.Clamp(pos.x + _pendingMove.x, _origin.x - maxLateralOffset, _origin.x + maxLateralOffset) - pos.x;
            _pendingMove.z = Mathf.Clamp(pos.z + _pendingMove.z, _origin.z - maxDepthOffset, _origin.z + maxDepthOffset) - pos.z;
        }

        // CharacterController.Move nhận ĐỘ DỊCH (mét) chứ không phải vận tốc (m/s)
        Vector3 move = _pendingMove + new Vector3(0f, _velocity.y * Time.deltaTime, 0f);
        _controller.Move(move);
        _pendingMove = Vector3.zero;

        if (showDebugHud) UpdateHudText();
    }

    void UpdateHudText()
    {
        float now = Time.unscaledTime;
        if (now - _pktRateStart >= 1f)
        {
            _pktRate = _pktCount / (now - _pktRateStart);
            _pktCount = 0;
            _pktRateStart = now;
        }
        if (now < _hudNextUpdate) return;      // dựng chuỗi 10 lần/giây là đủ
        _hudNextUpdate = now + 0.1f;

        bool stale = Time.time - _lastPacketTime > staleTimeout;
        float off = transform.position.x - _origin.x;
        float ago = Time.time - _lastEventTime;
        string latStr = (receiver != null && receiver.PipelineLatencyMs > 0f) ? $" (~{receiver.PipelineLatencyMs:F0} ms)" : "";
        _hudText =
            (stale ? "UDP: MẤT TÍN HIỆU (chạy action_server.py chưa?)" : $"UDP: {_pktRate:F0} gói/s{latStr}") +
            $"   Người: {(_lastHasPose ? "có" : "KHÔNG THẤY")}" +
            (useAbsolutePosition ? $"   Căn mốc: {(IsCalibrated ? "xong" : "đang căn...")}" : "") +
            $"\nLệch ngang: {off:+0.00;-0.00} m   Cúi: {(IsCrouching ? "CÓ" : "không")}   Trên không: {(IsGrounded ? "không" : "CÓ")}" +
            $"\nSự kiện gần nhất: {_lastEvent}" + (ago < 99f ? $" ({ago:F1}s trước)" : "");
    }

    void OnGUI()
    {
        if (!showDebugHud || _hudText.Length == 0) return;
        if (_hudStyle == null)
        {
            _hudStyle = new GUIStyle(GUI.skin.box) { fontSize = 15, alignment = TextAnchor.UpperLeft, wordWrap = false };
            _hudStyle.normal.textColor = Color.white;
            _hudStyle.padding = new RectOffset(8, 8, 6, 6);
        }
        GUI.Box(new Rect(10, Screen.height - 82, 560, 72), _hudText, _hudStyle);
    }
}
