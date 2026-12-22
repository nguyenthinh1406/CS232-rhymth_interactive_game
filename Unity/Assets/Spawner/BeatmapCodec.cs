// BeatmapCodec.cs
// Đọc/ghi beatmap với định dạng nén nhị phân CBM1 (Delta Encoding + Varint LEB128 + Quantization + SoA + GZip)
// đồng thời tương thích ngược hoàn toàn với beatmap JSON thuần (.json) và JSON nén GZip (.json.gz).
// Khớp byte-cho-byte với hàm encode_cbm / decode_cbm trong beatmap_generator.py.

using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using UnityEngine;

public static class BeatmapCodec
{
    private static readonly string[] TypeNames = { "Jump", "Crouch", "DodgeLeft", "DodgeRight", "PunchWall" };
    private static readonly string[] DiffNames = { "easy", "normal", "hard" };

    /// <summary>
    /// Nạp beatmap từ file (.cbm, .json.gz hoặc .json). Tự nhận diện định dạng theo header (magic bytes).
    /// </summary>
    public static Beatmap LoadFile(string path)
    {
        byte[] blob = File.ReadAllBytes(path);
        return Decode(blob);
    }

    public static Beatmap Decode(byte[] blob)
    {
        if (blob == null || blob.Length < 2)
            throw new InvalidDataException("File beatmap rỗng.");

        // 1) Định dạng nén nhị phân CBM1: 4 byte magic "CBM1" + 1 byte mã độ khó + luồng GZip
        if (blob.Length >= 6 &&
            blob[0] == (byte)'C' && blob[1] == (byte)'B' && blob[2] == (byte)'M' && blob[3] == (byte)'1')
        {
            return DecodeCbm(blob);
        }

        // 2) JSON nén GZip thuần (magic 0x1F 0x8B)
        if (blob[0] == 0x1F && blob[1] == 0x8B)
        {
            using (var ms = new MemoryStream(blob))
            using (var gz = new GZipStream(ms, CompressionMode.Decompress))
            using (var sr = new StreamReader(gz, Encoding.UTF8))
            {
                return JsonUtility.FromJson<Beatmap>(sr.ReadToEnd());
            }
        }

        // 3) JSON UTF-8 thuần (tương thích ngược)
        string json = Encoding.UTF8.GetString(blob);
        return JsonUtility.FromJson<Beatmap>(json);
    }

    public static Beatmap DecodeCbm(byte[] blob)
    {
        byte[] data;
        using (var ms = new MemoryStream(blob, 5, blob.Length - 5))
        using (var gz = new GZipStream(ms, CompressionMode.Decompress))
        using (var outMs = new MemoryStream())
        {
            gz.CopyTo(outMs);
            data = outMs.ToArray();
        }

        using (var ms = new MemoryStream(data))
        using (var br = new BinaryReader(ms, Encoding.UTF8))
        {
            ushort nameLen = br.ReadUInt16();
            string audioFile = Encoding.UTF8.GetString(br.ReadBytes(nameLen));

            byte diffCode = br.ReadByte();
            string difficulty;
            if (diffCode == 255)
            {
                ushort dlen = br.ReadUInt16();
                difficulty = Encoding.UTF8.GetString(br.ReadBytes(dlen));
            }
            else
            {
                difficulty = diffCode < DiffNames.Length ? DiffNames[diffCode] : "normal";
            }

            ushort bpmX100 = br.ReadUInt16();
            uint durMs = br.ReadUInt32();
            ushort anaCs = br.ReadUInt16();
            br.ReadUInt32(); // seed (dự phòng)
            br.ReadUInt16(); // pace_x1000 (dự phòng)

            int beatCount = (int)ReadVarint(br);
            var beats = new float[beatCount];
            long curMs = 0;
            for (int i = 0; i < beatCount; i++)
            {
                curMs += (long)ReadVarint(br);
                beats[i] = curMs / 1000f;
            }

            int obsCount = (int)ReadVarint(br);
            var obsTimes = new float[obsCount];
            curMs = 0;
            for (int i = 0; i < obsCount; i++)
            {
                curMs += (long)ReadVarint(br);
                obsTimes[i] = curMs / 1000f;
            }

            byte[] types = br.ReadBytes(obsCount);
            byte[] energies = br.ReadBytes(obsCount);
            byte[] brights = br.ReadBytes(obsCount);
            byte[] intens = br.ReadBytes(obsCount);
            byte[] speeds = br.ReadBytes(obsCount);
            if (types.Length != obsCount || speeds.Length != obsCount)
                throw new InvalidDataException("Dữ liệu CBM1 không đủ byte.");

            var obstacles = new BeatmapObstacle[obsCount];
            for (int i = 0; i < obsCount; i++)
            {
                byte tc = types[i];
                obstacles[i] = new BeatmapObstacle
                {
                    time = obsTimes[i],
                    type = tc < TypeNames.Length ? TypeNames[tc] : TypeNames[0],
                    energy = energies[i] / 255f,
                    brightness = brights[i] / 255f,
                    intensity = intens[i] / 255f,
                    speed_mult = speeds[i] / 100f,
                };
            }

            return new Beatmap
            {
                audio_file = audioFile,
                bpm = bpmX100 / 100f,
                duration = durMs / 1000f,
                difficulty = difficulty,
                analysis_seconds = anaCs / 100f,
                beats = beats,
                obstacles = obstacles,
            };
        }
    }

    public static byte[] EncodeCbm(Beatmap map)
    {
        if (map == null) throw new ArgumentNullException(nameof(map));
        byte diffCode = DiffToCode(map.difficulty);

        byte[] raw;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8))
        {
            byte[] audioBytes = Encoding.UTF8.GetBytes(map.audio_file ?? "");
            int audioLen = Math.Min(audioBytes.Length, 65535);
            bw.Write((ushort)audioLen);
            bw.Write(audioBytes, 0, audioLen);

            bw.Write(diffCode);
            if (diffCode == 255)
            {
                byte[] db = Encoding.UTF8.GetBytes(map.difficulty ?? "normal");
                int dlen = Math.Min(db.Length, 65535);
                bw.Write((ushort)dlen);
                bw.Write(db, 0, dlen);
            }

            bw.Write((ushort)Mathf.Clamp(Mathf.RoundToInt(map.bpm * 100f), 0, 65535));
            bw.Write((uint)Math.Max(0L, (long)Math.Round(map.duration * 1000.0)));
            bw.Write((ushort)Mathf.Clamp(Mathf.RoundToInt(map.analysis_seconds * 100f), 0, 65535));
            bw.Write(0u);       // seed
            bw.Write((ushort)1000); // pace = 1.0

            float[] beats = map.beats ?? Array.Empty<float>();
            WriteVarint(bw, (uint)beats.Length);
            long prevMs = 0;
            for (int i = 0; i < beats.Length; i++)
            {
                long m = Math.Max(0L, (long)Math.Round(beats[i] * 1000.0));
                long d = Math.Max(0L, m - prevMs);
                WriteVarint(bw, (ulong)d);
                prevMs += d;
            }

            BeatmapObstacle[] obs = map.obstacles ?? Array.Empty<BeatmapObstacle>();
            WriteVarint(bw, (uint)obs.Length);
            prevMs = 0;
            for (int i = 0; i < obs.Length; i++)
            {
                long m = Math.Max(0L, (long)Math.Round(obs[i].time * 1000.0));
                long d = Math.Max(0L, m - prevMs);
                WriteVarint(bw, (ulong)d);
                prevMs += d;
            }

            for (int i = 0; i < obs.Length; i++) bw.Write(TypeToCode(obs[i].type));
            for (int i = 0; i < obs.Length; i++) bw.Write((byte)Mathf.Clamp(Mathf.RoundToInt(obs[i].energy * 255f), 0, 255));
            for (int i = 0; i < obs.Length; i++) bw.Write((byte)Mathf.Clamp(Mathf.RoundToInt(obs[i].brightness * 255f), 0, 255));
            for (int i = 0; i < obs.Length; i++) bw.Write((byte)Mathf.Clamp(Mathf.RoundToInt(obs[i].intensity * 255f), 0, 255));
            for (int i = 0; i < obs.Length; i++) bw.Write((byte)Mathf.Clamp(Mathf.RoundToInt(obs[i].speed_mult * 100f), 0, 255));

            bw.Flush();
            raw = ms.ToArray();
        }

        using (var outMs = new MemoryStream())
        {
            outMs.WriteByte((byte)'C');
            outMs.WriteByte((byte)'B');
            outMs.WriteByte((byte)'M');
            outMs.WriteByte((byte)'1');
            outMs.WriteByte(diffCode);
            using (var gz = new GZipStream(outMs, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            {
                gz.Write(raw, 0, raw.Length);
            }
            return outMs.ToArray();
        }
    }

    /// <summary>
    /// Kiểm tra nhanh độ khó từ header file mà không cần giải nén toàn bộ (CBM1 chỉ đọc đúng 5 byte đầu).
    /// </summary>
    public static bool HeaderMatchesDifficulty(string path, string difficulty)
    {
        try
        {
            using (var fs = File.OpenRead(path))
            {
                byte[] head = new byte[5];
                int read = fs.Read(head, 0, head.Length);
                if (read >= 5 &&
                    head[0] == (byte)'C' && head[1] == (byte)'B' && head[2] == (byte)'M' && head[3] == (byte)'1')
                {
                    byte expected = DiffToCode(difficulty);
                    return head[4] == expected;
                }
            }

            // Fallback cho file JSON thuần
            using (var sr = new StreamReader(path, Encoding.UTF8))
            {
                char[] buf = new char[512];
                int n = sr.Read(buf, 0, buf.Length);
                string s = new string(buf, 0, n);
                return s.IndexOf($"\"difficulty\":\"{difficulty}\"", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       s.IndexOf($"\"difficulty\": \"{difficulty}\"", StringComparison.OrdinalIgnoreCase) >= 0;
            }
        }
        catch { return false; }
    }

    static byte DiffToCode(string diff)
    {
        if (string.Equals(diff, "easy", StringComparison.OrdinalIgnoreCase)) return 0;
        if (string.Equals(diff, "normal", StringComparison.OrdinalIgnoreCase)) return 1;
        if (string.Equals(diff, "hard", StringComparison.OrdinalIgnoreCase)) return 2;
        return 255;
    }

    static byte TypeToCode(string type)
    {
        for (int i = 0; i < TypeNames.Length; i++)
            if (string.Equals(type, TypeNames[i], StringComparison.OrdinalIgnoreCase)) return (byte)i;
        return 0;
    }

    static void WriteVarint(BinaryWriter bw, ulong n)
    {
        while (true)
        {
            byte b = (byte)(n & 0x7Fu);
            n >>= 7;
            if (n != 0) bw.Write((byte)(b | 0x80u));
            else { bw.Write(b); return; }
        }
    }

    static ulong ReadVarint(BinaryReader br)
    {
        ulong val = 0;
        int shift = 0;
        while (true)
        {
            byte b = br.ReadByte();
            val |= (ulong)(b & 0x7Fu) << shift;
            if ((b & 0x80u) == 0) return val;
            shift += 7;
            if (shift > 35) throw new InvalidDataException("Varint trong CBM1 không hợp lệ.");
        }
    }
}
