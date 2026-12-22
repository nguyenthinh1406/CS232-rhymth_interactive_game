// ObstacleSpawner.cs
// Sinh chướng ngại vật ở phía trước người chơi (+Z) và cho chúng trôi về phía người chơi.
// Chưa có model 3D thì tự dựng khối hộp placeholder (mỗi loại 1 màu + kích thước riêng),
// có thể thay bằng prefab của bạn ở mục "Prefab tuỳ chọn".
//
// Hiện tại: chế độ TỰ SINH ngẫu nhiên theo chu kỳ (autoSpawn) để test va chạm ngay.
// Sau này khi có beatmap: tắt autoSpawn, rồi gọi SpawnObstacle(type) đúng thời điểm
// (beatTime - leadTime) cho từng nốt nhạc, vật sẽ tới người chơi đúng vào nhịp.
//
// Gắn vào 1 GameObject bất kỳ (ví dụ "GameManager"), kéo nhân vật vào ô Player.

using System.Collections.Generic;
using UnityEngine;

public class ObstacleSpawner : MonoBehaviour
{
    [System.Serializable]
    public struct PrefabEntry
    {
        public ObstacleType type;
        public GameObject prefab;
    }

    [Header("Tham chiếu")]
    public PlayerActionController player;

    [Header("Chuyển động")]
    [Tooltip("Tốc độ vật thể trôi về phía người chơi (m/s)")]
    public float speed = 6f;
    [Tooltip("Số giây từ lúc vật xuất hiện đến lúc tới người chơi. Khoảng cách sinh = speed x leadTime")]
    public float leadTime = 3f;
    [Tooltip("Bật: đoạn nhạc dồn dập thì vật bay nhanh hơn, đoạn êm thì chậm hơn (theo speed_mult trong beatmap). " +
             "Vật vẫn chạm người chơi đúng giờ, chỉ khác độ lao tới nhìn thấy")]
    public bool speedFollowsMusic = true;

    [Header("Tự sinh để test")]
    public bool autoSpawn = true;
    public float spawnInterval = 3f;
    public float firstSpawnDelay = 2f;

    [Header("Hướng trái/phải")]
    [Tooltip("Bật nếu 'né trái' mà bạn phải bước sang phải trên màn hình (do hướng camera game)")]
    public bool invertLeftRight = false;

    [Header("Độ khó / chấm điểm")]
    [Tooltip("Phải lệch khỏi tâm ít nhất bao nhiêu mét thì tính là đã né trái/phải")]
    public float dodgeThreshold = 0.5f;
    [Tooltip("Nhảy trong vòng bao nhiêu giây trước lúc vật tới thì tính là nhảy đúng lúc")]
    public float jumpWindow = 0.5f;
    [Tooltip("Khoan dung (giây) khi vừa đứng dậy khỏi tư thế cúi")]
    public float crouchGrace = 0.15f;
    [Tooltip("Tường vào trong khoảng này (mét) trước người chơi thì cú đấm mới tính")]
    public float punchReach = 1.5f;
    [Tooltip("Cho phép cú đấm xảy ra sớm hơn lúc tường vào tầm tối đa bao nhiêu giây")]
    public float punchLead = 0.25f;
    [Tooltip("Bù độ trễ webcam + xử lý ảnh (giây): chấm điểm muộn hơn thời điểm vật chạm một chút")]
    public float judgeLatency = 0.15f;

    [Header("Cửa sổ chấm điểm kiểu osu (nhảy / đấm)")]
    [Tooltip("Lệch tối đa (giây) so với thời điểm lý tưởng để được PERFECT")]
    public float perfectWindow = 0.12f;
    [Tooltip("Lệch tối đa (giây) để được GREAT; lệch hơn nữa (nhưng còn trong cửa sổ) là GOOD")]
    public float greatWindow = 0.25f;
    [Tooltip("Cho phép nhảy/đấm MUỘN hơn thời điểm lý tưởng tối đa bao nhiêu giây")]
    public float lateWindow = 0.15f;

    [Header("Kích thước placeholder")]
    public float obstacleWidth = 3f;
    [Tooltip("Độ cao (từ chân người chơi) của thanh chắn phải cúi")]
    public float crouchBarHeight = 1.5f;

    [Header("Vạch chỉ dẫn trên sàn")]
    [Tooltip("Hiện vạch chấm điểm tại Z, vạch tâm và 2 vạch ngưỡng né trái/phải (±dodgeThreshold) kèm con trỏ vị trí người chơi")]
    public bool showFloorGuides = true;

    [Header("Prefab tuỳ chọn (để trống = dùng khối hộp placeholder)")]
    public PrefabEntry[] prefabs;

    private float _centerX;   // X chính giữa = vị trí xuất phát của người chơi
    private float _judgeZ;    // Z người chơi (nơi chấm điểm)
    private float _floorY;    // cao độ chân người chơi
    private float _timer;
    private bool _calibrated;
    private readonly Dictionary<ObstacleType, Material> _matCache = new Dictionary<ObstacleType, Material>();
    private readonly List<Obstacle> _activeObstacles = new List<Obstacle>();
    private GameObject _guidesRoot;
    private Transform _playerMarker;
    private Renderer _playerMarkerRenderer;
    private MaterialPropertyBlock _markerMpb;
    private readonly List<Material> _guideMats = new List<Material>();
    private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
    private static readonly int ColorId = Shader.PropertyToID("_Color");

    // RhythmConductor chờ cờ này (nhân vật đã chạm đất, đã chốt mốc) rồi mới bắt đầu phát nhạc
    public bool IsCalibrated => _calibrated;

    // Còn vật cản nào chưa chấm điểm hay không (RhythmConductor dùng để không kết thúc bài trước khi chấm vật cuối)
    public bool HasUnjudgedObstacles
    {
        get
        {
            for (int i = _activeObstacles.Count - 1; i >= 0; i--)
            {
                var o = _activeObstacles[i];
                if (o == null) { _activeObstacles.RemoveAt(i); continue; }
                if (!o.IsJudged) return true;
            }
            return false;
        }
    }

    // Chỉ vật cản CHƯA CHẤM có hitTime nhỏ nhất cùng loại mới được tiêu thụ sự kiện nhảy/đấm,
    // tránh vật đứng sau "cướp" mất cú đấm/nhảy của vật đứng trước khi 2 vật cách nhau < cửa sổ chấm.
    public bool IsEarliestUnjudged(Obstacle ob)
    {
        if (ob == null || ob.IsJudged) return false;
        for (int i = _activeObstacles.Count - 1; i >= 0; i--)
        {
            var other = _activeObstacles[i];
            if (other == null) { _activeObstacles.RemoveAt(i); continue; }
            if (other == ob || other.IsJudged || other.type != ob.type) continue;
            if (other.HitTime < ob.HitTime - 1e-4f) return false;
        }
        return true;
    }

    public void UnregisterObstacle(Obstacle ob)
    {
        _activeObstacles.Remove(ob);
    }

    void Start()
    {
        if (player == null)
        {
            Debug.LogError("[ObstacleSpawner] Chưa kéo nhân vật vào ô Player.");
            enabled = false;
            return;
        }

        // Độ trễ đã hiệu chỉnh ở lần chạy trước (LatencyCalibrator lưu vào PlayerPrefs)
        if (PlayerPrefs.HasKey(LatencyCalibrator.PrefKey))
            judgeLatency = Mathf.Clamp(PlayerPrefs.GetFloat(LatencyCalibrator.PrefKey), 0f, 0.75f);

        CaptureOrigin(); // tạm thời; sẽ chốt lại chính xác khi nhân vật chạm đất lần đầu
        _timer = -firstSpawnDelay;
    }

    void CaptureOrigin()
    {
        // Luôn lấy X/Z từ gốc của PlayerActionController để khớp tuyệt đối ngay cả khi nhân vật dịch chuyển trước lúc chạm đất
        Vector3 origin = player.Origin;
        _centerX = origin.x;
        _judgeZ = origin.z;
        _floorY = player.transform.position.y;
    }

    void Update()
    {
        // Nhân vật có thể đang rơi xuống sàn lúc mới Play -> chờ chạm đất rồi mới chốt mốc tâm/sàn
        if (!_calibrated)
        {
            if (!player.IsGrounded) return;
            CaptureOrigin();
            _calibrated = true;
            if (showFloorGuides) BuildFloorGuides();
        }

        if (_playerMarker != null) UpdatePlayerMarker();

        if (!autoSpawn) return;

        _timer += Time.deltaTime;
        if (_timer >= spawnInterval)
        {
            _timer = 0f;
            var values = (ObstacleType[])System.Enum.GetValues(typeof(ObstacleType));
            SpawnObstacle(values[Random.Range(0, values.Length)]);
        }
    }

    // Chế độ tự sinh (test): vật tới người chơi sau đúng leadTime giây tính từ lúc sinh.
    public Obstacle SpawnObstacle(ObstacleType type)
    {
        return Spawn(type, Time.time + leadTime, null);
    }

    // Chế độ theo nhạc: vật chạm người chơi đúng vào hitSongTime (giây, theo đồng hồ bài nhạc).
    public Obstacle SpawnAtSongTime(ObstacleType type, float hitSongTime, RhythmConductor conductor, float speedMult = 1f)
    {
        return Spawn(type, hitSongTime, conductor, speedMult);
    }

    Obstacle Spawn(ObstacleType type, float hitTime, RhythmConductor conductor, float speedMult = 1f)
    {
        // Tốc độ riêng của vật này: leadTime không đổi nên vật nhanh hơn sẽ được sinh ở xa hơn
        float sp = speed * ((speedFollowsMusic && speedMult > 0f) ? speedMult : 1f);

        float now = (conductor != null) ? conductor.SongTime : Time.time;
        float spawnZ = _judgeZ + sp * (hitTime - now);

        GameObject go = TryInstantiatePrefab(type);
        if (go == null) go = BuildPlaceholder(type);

        // Prefab/placeholder đã tự đặt X, Y; ta chỉ đặt Z
        Vector3 p = go.transform.position;
        go.transform.position = new Vector3(p.x, p.y, spawnZ);

        var ob = go.GetComponent<Obstacle>();
        if (ob == null) ob = go.AddComponent<Obstacle>();
        ob.Init(type, this, player, conductor, hitTime, _judgeZ, _centerX, sp);
        _activeObstacles.Add(ob);
        return ob;
    }

    GameObject TryInstantiatePrefab(ObstacleType type)
    {
        if (prefabs == null) return null;
        foreach (var e in prefabs)
        {
            if (e.type == type && e.prefab != null)
            {
                Vector3 pos = new Vector3(_centerX, _floorY, _judgeZ);
                return Instantiate(e.prefab, pos, Quaternion.identity);
            }
        }
        return null;
    }

    // ---------- Khối hộp placeholder ----------
    GameObject BuildPlaceholder(ObstacleType type)
    {
        float x = _centerX;
        float w = obstacleWidth, h, d = 0.4f, centerY;
        Color color;

        // Vật chặn 1 bên: đặt lệch sang phía NGƯỢC với hướng cần né, chừa khoảng trống phía né
        float sideSign = (type == ObstacleType.DodgeLeft) ? 1f : -1f;
        if (invertLeftRight) sideSign = -sideSign;

        switch (type)
        {
            case ObstacleType.Jump:
                h = 0.4f; centerY = _floorY + h / 2f; color = new Color(1f, 0.9f, 0.2f);          // vàng
                break;
            case ObstacleType.Crouch:
                h = 0.4f; centerY = _floorY + crouchBarHeight; color = new Color(0.2f, 0.9f, 1f); // lục lam
                break;
            case ObstacleType.DodgeLeft:
            case ObstacleType.DodgeRight:
                w = 2.4f; h = 2.2f; centerY = _floorY + h / 2f;
                x = _centerX + sideSign * 0.9f;
                color = (type == ObstacleType.DodgeLeft) ? new Color(1f, 0.55f, 0.1f) : new Color(0.9f, 0.3f, 1f); // cam / tím
                break;
            default: // PunchWall
                w = obstacleWidth + 1f; h = 2.4f; d = 0.3f; centerY = _floorY + h / 2f;
                color = new Color(0.55f, 0.6f, 0.75f);                                           // xám xanh
                break;
        }

        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.name = $"Obstacle_{type}";
        go.transform.position = new Vector3(x, centerY, 0f);
        go.transform.localScale = new Vector3(w, h, d);

        // Chấm bằng logic, không cần Collider
        var col = go.GetComponent<Collider>();
        if (col != null) Destroy(col);

        var r = go.GetComponent<Renderer>();
        r.sharedMaterial = GetPlaceholderMaterial(type, color, r);

        return go;
    }

    // Mỗi loại dùng chung 1 Material (bản cũ tạo Material mới cho từng vật cản và không bao giờ huỷ).
    // Shader.Find có thể trả về null trong bản build (shader bị loại khi build) -> dự phòng bằng
    // chính Material mặc định của khối hộp vừa tạo, luôn đúng với pipeline đang dùng.
    Material GetPlaceholderMaterial(ObstacleType type, Color color, Renderer source)
    {
        Material m;
        if (_matCache.TryGetValue(type, out m) && m != null) return m;

        Shader sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        m = (sh != null) ? new Material(sh) : new Material(source.sharedMaterial);
        m.color = color;
        _matCache[type] = m;
        return m;
    }

    // ---------- Vạch chỉ dẫn trên sàn ----------
    void BuildFloorGuides()
    {
        if (_guidesRoot != null) Destroy(_guidesRoot);
        _guidesRoot = new GameObject("FloorGuides");
        float y = _floorY + 0.015f;

        // Vạch ngang tại mặt phẳng chấm điểm Z
        MakeGuideBar("JudgeLine", new Vector3(_centerX, y, _judgeZ),
                     new Vector3(obstacleWidth + 1f, 0.02f, 0.08f), new Color(0.65f, 0.95f, 1f));
        // Vạch tâm dọc
        MakeGuideBar("CenterLine", new Vector3(_centerX, y, _judgeZ),
                     new Vector3(0.04f, 0.02f, 1.4f), new Color(0.9f, 0.9f, 0.9f));
        // 2 vạch ngưỡng né trái/phải (±dodgeThreshold), màu khớp với vật cản DodgeLeft (cam) / DodgeRight (tím)
        float leftSign = invertLeftRight ? 1f : -1f;
        MakeGuideBar("DodgeLeftLine", new Vector3(_centerX + leftSign * dodgeThreshold, y, _judgeZ),
                     new Vector3(0.07f, 0.02f, 1.6f), new Color(1f, 0.55f, 0.1f));
        MakeGuideBar("DodgeRightLine", new Vector3(_centerX - leftSign * dodgeThreshold, y, _judgeZ),
                     new Vector3(0.07f, 0.02f, 1.6f), new Color(0.9f, 0.3f, 1f));

        // Con trỏ di chuyển theo X hiện tại của nhân vật trên vạch chấm
        var marker = MakeGuideBar("PlayerMarker", new Vector3(_centerX, y + 0.015f, _judgeZ),
                                  new Vector3(0.22f, 0.03f, 0.22f), Color.white);
        _playerMarker = marker.transform;
        _playerMarkerRenderer = marker.GetComponent<Renderer>();
        _markerMpb = new MaterialPropertyBlock();
    }

    GameObject MakeGuideBar(string barName, Vector3 pos, Vector3 scale, Color color)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.name = barName;
        go.transform.SetParent(_guidesRoot.transform, false);
        go.transform.position = pos;
        go.transform.localScale = scale;
        var col = go.GetComponent<Collider>();
        if (col != null) Destroy(col);

        var r = go.GetComponent<Renderer>();
        Shader sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        Material m = (sh != null) ? new Material(sh) : new Material(r.sharedMaterial);
        m.color = color;
        _guideMats.Add(m);
        r.sharedMaterial = m;
        return go;
    }

    void UpdatePlayerMarker()
    {
        float px = player.transform.position.x;
        _playerMarker.position = new Vector3(px, _floorY + 0.03f, _judgeZ);
        if (_playerMarkerRenderer == null) return;
        float absOff = Mathf.Abs(px - _centerX);
        Color c = absOff >= dodgeThreshold + 0.2f ? new Color(0.3f, 0.9f, 1f) :
                  absOff >= dodgeThreshold        ? new Color(0.25f, 1f, 0.35f) : Color.white;
        _playerMarkerRenderer.GetPropertyBlock(_markerMpb);
        _markerMpb.SetColor(BaseColorId, c);
        _markerMpb.SetColor(ColorId, c);
        _playerMarkerRenderer.SetPropertyBlock(_markerMpb);
    }

    void OnDestroy()
    {
        foreach (var kv in _matCache)
            if (kv.Value != null) Destroy(kv.Value);
        _matCache.Clear();
        foreach (var m in _guideMats)
            if (m != null) Destroy(m);
        _guideMats.Clear();
        if (_guidesRoot != null) Destroy(_guidesRoot);
    }

    // ---------- Test thủ công: chuột phải vào component trong Inspector (lúc đang Play) ----------
    [ContextMenu("Spawn: Jump")] void TestJump() => SpawnObstacle(ObstacleType.Jump);
    [ContextMenu("Spawn: Crouch")] void TestCrouch() => SpawnObstacle(ObstacleType.Crouch);
    [ContextMenu("Spawn: DodgeLeft")] void TestDodgeLeft() => SpawnObstacle(ObstacleType.DodgeLeft);
    [ContextMenu("Spawn: DodgeRight")] void TestDodgeRight() => SpawnObstacle(ObstacleType.DodgeRight);
    [ContextMenu("Spawn: PunchWall")] void TestPunchWall() => SpawnObstacle(ObstacleType.PunchWall);
}