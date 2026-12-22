using System.Buffers.Binary;
using System.Diagnostics;
using HomePodCast.Audio.Capture;
using HomePodCast.Audio.Dsp;

namespace HomePodCast.App.Services;

// 只在推往 HomePod 的 PCM 包内注入短声。电脑扬声器绝不播放测试音。
// 用实际发出的每个脉冲的预定播放时刻做参考。声学残差含麦克风延迟，只用于跨轮对齐。
internal sealed class AcousticTrial
{
    private const int Frames = AudioPipeline.FramesPerPacket;
    private const int Bytes = AudioPipeline.PacketBytes;
    private const int BurstPackets = 11;
    private readonly int[] _starts;
    private readonly byte[] _wave;
    private readonly double[] _scheduled;
    private readonly float[] _mic = new float[48000 * 10];
    private int _packet, _sent, _count;
    private long _origin;
    private volatile bool _invalid;
    public bool Sent => Volatile.Read(ref _sent) == _starts.Length;

    public AcousticTrial(int pulses, Random random)
    {
        _scheduled = new double[pulses];
        _starts = new int[pulses];
        int n = 32;
        for (int i = 0; i < pulses; i++)
        {
            _starts[i] = n;
            n += random.Next(43, 64);
        }
        _wave = new byte[Bytes * (_starts[^1] + BurstPackets)];
        foreach (int start in _starts)
        {
            double lowPass = 0;
            for (int j = 0; j < BurstPackets * Frames; j++)
            {
                // 柔和的带限噪声，峰值不超过满幅 8%，两端 5 ms 渐变。绝不改设备或系统音量。
                double ramp = Math.Min(1d, Math.Min(j, BurstPackets * Frames - 1 - j) / 220d);
                lowPass += 0.44 * (random.NextDouble() * 2 - 1 - lowPass);
                short v = (short)(lowPass * 2600 * ramp);
                int offset = start * Bytes + j * 4;
                BinaryPrimitives.WriteInt16BigEndian(_wave.AsSpan(offset), v);
                BinaryPrimitives.WriteInt16BigEndian(_wave.AsSpan(offset + 2), v);
            }
        }
    }

    // 采集线程独占写入。引用在轮次之间切换。只拷贝，不分配。
    public void Fill(Span<byte> packet, long leadFrames) =>
        FillAt(packet, leadFrames, Stopwatch.GetTimestamp() * 1000d / Stopwatch.Frequency);

    internal void FillAt(Span<byte> packet, long leadFrames, double nowMs)
    {
        int index = _packet++;
        if (index >= _wave.Length / Bytes) { packet.Clear(); return; }
        _wave.AsSpan(index * Bytes, Bytes).CopyTo(packet);
        int i = _sent;
        if (i < _starts.Length && index == _starts[i])
        {
            _scheduled[i] = nowMs + leadFrames / 44.1;
            Volatile.Write(ref _sent, i + 1);
        }
    }

    public void Record(ReadOnlySpan<float> samples, in CapturedAudioInfo info)
    {
        int n = _count;
        if (n == 0)
        {
            if (info.Qpc100ns <= 0) return;
            _origin = info.Qpc100ns;
        }
        else if (info.IsDiscontinuity || (info.Qpc100ns > 0 &&
                 Math.Abs((info.Qpc100ns - _origin) / 10000d - n / 48d) > 25))
            _invalid = true;
        if (n + samples.Length > _mic.Length) { _invalid = true; return; }
        samples.CopyTo(_mic.AsSpan(n));
        Volatile.Write(ref _count, n + samples.Length);
    }

    public AcousticEvidence Assess(double? reference)
    {
        int count = Volatile.Read(ref _count);
        if (!Sent || count < 48000 || _invalid) return default;
        var expected = _scheduled.Select(d => d - _origin / 10000d).ToArray();
        return Analyze(_mic.AsSpan(0, count), expected, reference);
    }

    internal static AcousticEvidence Analyze(ReadOnlySpan<float> mic, double[] expected, double? reference)
    {
        if (expected.Length < 5 || mic.Length < 48000) return default;
        // 每毫秒一个 RMS。用本轮的噪声底和高分位数确定门限。
        float[] env = new float[mic.Length / 48];
        for (int i = 0; i < env.Length; i++)
        {
            double power = 0;
            foreach (float x in mic.Slice(i * 48, 48)) power += x * x;
            env[i] = (float)Math.Sqrt(power / 48);
        }
        float[] sorted = (float[])env.Clone();
        Array.Sort(sorted);
        float top = sorted[sorted.Length * 95 / 100], floor = sorted[sorted.Length / 4];
        if (!float.IsFinite(top) || top < Math.Max(0.000025f, floor * 3)) return default;
        float high = floor + (top - floor) * 0.32f, low = floor + (top - floor) * 0.16f;
        var heard = new List<int>();
        int quiet = 0;
        for (int i = 0; i + 86 < env.Length; i++)
        {
            if (env[i] < low) { quiet++; continue; }
            if (env[i] < high) continue;
            if (quiet >= 40)
            {
                // 只有起点对上仍可能中途断音。脉冲中段也要连续有声。
                int strong = 0, gap = 0, longest = 0;
                for (int k = i + 6; k < i + 80; k++)
                {
                    if (env[k] >= low) { strong++; gap = 0; }
                    else longest = Math.Max(longest, ++gap);
                }
                if (strong >= 60 && longest <= 9) heard.Add(i);
            }
            quiet = 0;
        }
        return Match(expected, heard, reference);
    }

    internal static AcousticEvidence Match(double[] expected, List<int> heard, double? reference)
    {
        if (expected.Length < 5 || heard.Count > expected.Length * 3) return default;
        // 在整串不等间隔的脉冲上寻找同一个偏移。每个起点最多用一次，漏响计入分母。
        var best = new List<double>();
        foreach (double t in expected)
        foreach (int onset in heard)
        {
            double offset = onset - t;
            if (offset is < 30 or > 1250 || (reference.HasValue && Math.Abs(offset - reference.Value) > 14)) continue;
            var hits = new List<double>();
            int j = 0;
            foreach (double time in expected)
            {
                while (j < heard.Count && heard[j] < time + offset - 8) j++;
                if (j < heard.Count && heard[j] <= time + offset + 8) hits.Add(heard[j++] - time);
            }
            if (hits.Count > best.Count) best = hits;
        }
        if (best.Count == 0) return default;
        best.Sort();
        double median = best[best.Count / 2];
        int agree = best.Count(v => Math.Abs(v - median) <= 8);
        return new(agree, expected.Length, median);
    }
}

internal readonly record struct AcousticEvidence(int Heard, int Sent, double Offset)
{
    public bool Passed => Sent >= 5 && Heard >= Sent - (Sent >= 10 ? 1 : 0);
}
