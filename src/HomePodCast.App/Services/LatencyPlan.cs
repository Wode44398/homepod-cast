using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomePodCast.App.Contracts;

namespace HomePodCast.App.Services;

// 帧数仍按 v2 的五个值持久化，以便回退。只有这个映射能将档位翻译为本次会话的生效值。
internal sealed record LatencyPlan(bool Acoustic, int FloorMs, int ReserveMs, DateTimeOffset Created)
{
    public bool Valid(DateTimeOffset now) => FloorMs is >= -216 and <= 320 &&
        ReserveMs is >= 24 and <= 240 && Created <= now.AddMinutes(5) &&
        Created >= now.AddDays(Acoustic ? -30 : -3);

    public int Resolve(int preset, int liveGuard = 0)
    {
        int index = -1;
        for (int i = 0; i < LatencyPresets.All.Count; i++)
            if (preset == LatencyPresets.All[i].Frames) { index = i; break; }
        if (index < 0) return preset;  // 诊断命令行允许任意提前量
        // 在实测下限上加保护余量。较高档额外为网络突发积压留空间，弱网拉开各档间距。
        int step = Math.Clamp(ReserveMs + 16, 48, 70);
        double scale = index switch { 0 => 0, 1 => 1, 2 => 2.5, 3 => 7.5, _ => 17.5 };
        int ms = FloorMs + ReserveMs + Math.Clamp(liveGuard, 0, 160) + (int)Math.Round(step * scale);
        return (int)Math.Round(ms * 44.1);
    }

    // 不能从设备上报值直接推导播放下限。静默模式只使用有界先验，并给未知设备留出更多空间。
    public static LatencyPlan Combine(int? verifiedFloor, int? arrivalMs, NetworkProbeResult link,
                                      int feedbackMs, double leadTailMs, long retries, long faults)
    {
        bool ping = double.IsFinite(link.P95RttMs) && double.IsFinite(link.PacketLossPercent);
        double rtt = ping ? Math.Max(link.P95RttMs, feedbackMs * 0.5) : Math.Max(24, feedbackMs);
        double lossPenalty = ping ? Math.Clamp(link.PacketLossPercent * 6, 0, 90) : 20;
        double risk = (link.IsWired ? 0 : 12) + Math.Min(90, rtt) + lossPenalty
                      + Math.Clamp(leadTailMs, 0, 60)
                      + Math.Min(40, Math.Max(0, retries) * 4d) + (faults > 0 ? 48 : 0);
        int floor = verifiedFloor ?? (arrivalMs is >= 20 and <= 500
            ? Math.Clamp(arrivalMs.Value - 250, -144, 250) : -48);
        int guard = (int)Math.Clamp(Math.Ceiling((risk + (verifiedFloor.HasValue ? 16 : 56)) / 8) * 8, 24, 240);
        return new(verifiedFloor.HasValue, floor, guard, DateTimeOffset.UtcNow);
    }
}

internal sealed class LiveGuard(int initialMs = 0)
{
    private int _bad, _good;
    public int ExtraMs { get; private set; } = Math.Clamp(initialMs, 0, 160);
    public int Update(bool stressed)
    {
        if (stressed)
        {
            _good = 0;
            if (++_bad >= 2) { ExtraMs = Math.Min(160, ExtraMs + 32); _bad = 0; }
        }
        else
        {
            _bad = 0;
            if (++_good >= 6) { ExtraMs = Math.Max(0, ExtraMs - 16); _good = 0; }
        }
        return ExtraMs;
    }
}

internal sealed class LatencyProfiles(string? directory = null)
{
    private readonly string _directory = directory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), SettingsStore.ProfileName, "Latency-v1");

    // 缓存键里不使用进程 PID、设备昵称。仅保存摘要及校准参数，不写入录音、端点名或网络地址。
    public static string? Key(DiscoveredDevice device, WasapiAudioSourceProvider source, string backend, int rate)
    {
        try
        {
            var selection = source.Selection;
            string? endpoint = selection?.EndpointId ?? source.Endpoints.FirstOrDefault(e => e.IsDefault && !e.IsCapture)?.Id;
            var local = PingNetworkProbe.GetLocalAddressFor(device.Address, null);
            if (local is null || endpoint is null || selection is null) return null;
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                var ip = nic.GetIPProperties();
                if (!ip.UnicastAddresses.Any(a => a.Address.Equals(local))) continue;
                return Fingerprint(device, selection.Kind, endpoint, backend, rate,
                    $"{nic.Id}|{local}|{string.Join(",", ip.GatewayAddresses.Select(g => g.Address))}");
            }
        }
        catch (Exception) { /* 路由切换时允许临时校准，但不跨会话复用。 */ }
        return null;
    }

    internal static string Fingerprint(DiscoveredDevice device, AudioSourceKind kind, string endpoint,
                                       string backend, int rate, string route)
    {
        string parts = JsonSerializer.Serialize(new { device.Id, device.Model, device.Firmware, kind, endpoint, backend, rate, route });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(parts)));
    }

    public LatencyPlan? Load(string? key)
    {
        if (key is null) return null;
        try
        {
            string path = Path.Combine(_directory, key + ".json");
            if (!File.Exists(path)) return null;
            var plan = JsonSerializer.Deserialize<LatencyPlan>(File.ReadAllText(path));
            return plan?.Valid(DateTimeOffset.UtcNow) == true ? plan : null;
        }
        catch (Exception) { return null; }
    }

    public bool Save(string? key, LatencyPlan? plan)
    {
        if (key is null) return false;
        try
        {
            Directory.CreateDirectory(_directory);
            string path = Path.Combine(_directory, key + ".json");
            if (plan is null) { File.Delete(path); return true; }
            if (!plan.Valid(DateTimeOffset.UtcNow)) return false;
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(plan));
            File.Move(path + ".tmp", path, true);
            return true;
        }
        catch (Exception) { return false; }
    }
}
