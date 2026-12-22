// UdpActionReceiver.cs
// Lắng nghe UDP từ action_server.py (Python + MediaPipe Pose), parse JSON,
// và phát sự kiện tư thế mới nhất cho PoseRetargeter.
//
// Gắn script này vào 1 GameObject bất kỳ trong scene (ví dụ: "NetworkManager").

using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using UnityEngine;

[Serializable]
public struct ActionPacket
{
    public double ts;
    public float[] kpts;      // 12 khớp x [x, y, z, visibility] = 48 số (mét, gốc ở giữa hông - MediaPipe world landmarks)
    public float move_dx;     // mét, độ dịch ngang THỰC trong frame này (dương = sang phải theo ảnh camera)
    public float move_dz;     // mét, độ dịch sâu THỰC trong frame này (dương = lại gần camera)
    public float pos_x;       // mét, vị trí ngang TUYỆT ĐỐI so với trục camera (dương = bên phải ảnh); chỉ hợp lệ khi có kpts
    public float pos_z;       // khoảng cách tương đối tới camera (lớn = xa); chỉ dùng hiệu so với mốc căn
    public bool crouch;       // trạng thái liên tục: đang cúi hay không
    public string[] events;   // sự kiện rời rạc trong frame này: "jump" | "punch" | "kick" (thường rỗng)
    [NonSerialized] public float packetAge; // giây từ lúc chụp ảnh (ts) tới lúc Unity xử lý gói tin (bù trễ động)
}

public class UdpActionReceiver : MonoBehaviour
{
    [Header("Kết nối")]
    public int listenPort = 5065;

    [Header("Trạng thái (chỉ đọc)")]
    public double lastPacketTime;
    public bool hasPose;
    public float PipelineLatencyMs { get; private set; } // độ trễ trung bình (ms) từ lúc chụp ảnh -> MediaPipe -> UDP -> Unity

    // Số giây (thời gian thực) kể từ gói tin gần nhất - ActionServerLauncher dùng để biết camera đã chạy chưa
    public float SecondsSinceLastPacket { get { return Time.realtimeSinceStartup - _lastReceiveRealtime; } }
    private float _lastReceiveRealtime = -999f;
    private bool _hasLatencySample;
    private static readonly long UnixEpochTicks = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;

    // Sự kiện: PoseRetargeter đăng ký nghe khi có gói tin mới
    public event Action<ActionPacket> OnActionReceived;

    private UdpClient _udpClient;
    private Thread _receiveThread;
    private volatile bool _running;

    private struct QueuedPacket
    {
        public ActionPacket Packet;
        public long EnqueueTicksUtc;
    }

    // Hàng đợi thread-safe để chuyển dữ liệu từ thread nền -> main thread
    private readonly ConcurrentQueue<QueuedPacket> _queue = new ConcurrentQueue<QueuedPacket>();
    private const int MaxQueueSize = 8;
    private const double StaleEventAgeSeconds = 0.35;

    void Start()
    {
        try
        {
            _udpClient = new UdpClient();
            // Cho phép bind lại cổng dù còn 1 socket cũ (từ phiên Play trước) chưa được hệ điều hành giải phóng hết.
            _udpClient.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udpClient.Client.Bind(new IPEndPoint(IPAddress.Any, listenPort));
        }
        catch (Exception ex)
        {
            Debug.LogError(
                $"[UdpActionReceiver] Không mở được cổng {listenPort}: {ex.Message}\n"
                + "Kiểm tra xem có tiến trình Unity/script khác đang giữ cổng này không (xem netstat), "
                + "hoặc đổi sang listenPort khác."
            );
            return; // Không khởi động thread nếu bind thất bại
        }

        _running = true;
        _receiveThread = new Thread(ReceiveLoop) { IsBackground = true };
        _receiveThread.Start();
        Debug.Log($"[UdpActionReceiver] Đang lắng nghe cổng {listenPort}...");
    }

    private void ReceiveLoop()
    {
        var endpoint = new IPEndPoint(IPAddress.Any, listenPort);
        while (_running)
        {
            try
            {
                byte[] data = _udpClient.Receive(ref endpoint);
                string json = System.Text.Encoding.UTF8.GetString(data);
                ActionPacket packet = JsonUtility.FromJson<ActionPacket>(json);
                _queue.Enqueue(new QueuedPacket { Packet = packet, EnqueueTicksUtc = DateTime.UtcNow.Ticks });

                // Main thread bị khựng (load nhạc, GC...) thì chỉ giữ tối đa MaxQueueSize gói mới nhất (~0,25 s)
                // để không phát lại hàng loạt sự kiện cũ với Time.time hiện tại.
                while (_queue.Count > MaxQueueSize) _queue.TryDequeue(out _);
            }
            catch (SocketException)
            {
                // Xảy ra khi Close() được gọi lúc đang Receive() -> bỏ qua khi đang dừng
                if (_running) Debug.LogWarning("[UdpActionReceiver] SocketException khi đang nhận dữ liệu.");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[UdpActionReceiver] Lỗi parse gói tin: {ex.Message}");
            }
        }
    }

    void Update()
    {
        // Xử lý tất cả gói tin đã nhận được kể từ frame trước, trên main thread
        long nowTicks = DateTime.UtcNow.Ticks;
        double nowUnix = (nowTicks - UnixEpochTicks) / (double)TimeSpan.TicksPerSecond;
        while (_queue.TryDequeue(out QueuedPacket item))
        {
            ActionPacket packet = item.Packet;
            double queueAge = Math.Max(0.0, (nowTicks - item.EnqueueTicksUtc) / (double)TimeSpan.TicksPerSecond);
            double totalAge = queueAge;

            // Dùng trường ts (thời điểm chụp ảnh từ Python) để đo chính xác độ trễ xử lý thực của từng frame
            if (packet.ts > 1e9)
            {
                double wallAge = nowUnix - packet.ts;
                // Chỉ dùng nếu hợp lệ trong [0, 1s] (cùng máy, không lệch đồng hồ hệ thống)
                if (wallAge >= 0.0 && wallAge <= 1.0)
                {
                    totalAge = Math.Max(wallAge, queueAge);
                    float ms = (float)(totalAge * 1000.0);
                    PipelineLatencyMs = _hasLatencySample ? Mathf.Lerp(PipelineLatencyMs, ms, 0.15f) : ms;
                    _hasLatencySample = true;
                }
            }

            packet.packetAge = Mathf.Clamp((float)totalAge, 0f, 0.5f);

            // Gói quá cũ (> 0,35 s do suy luận chậm / main thread đứng) -> bỏ sự kiện rời rạc cũ, chỉ giữ tư thế mới nhất
            if (totalAge > StaleEventAgeSeconds && packet.events != null && packet.events.Length > 0)
                packet.events = Array.Empty<string>();

            lastPacketTime = packet.ts;
            _lastReceiveRealtime = Time.realtimeSinceStartup;
            hasPose = packet.kpts != null && packet.kpts.Length > 0;
            OnActionReceived?.Invoke(packet);
        }
    }

    void OnDestroy()
    {
        _running = false;
        _udpClient?.Close();      // làm Receive() thoát ra
        _receiveThread?.Join(200);
    }
}