namespace HomePodCast.Core.Discovery;

/// <summary>设备图标类别，给 UI 挑图标用（不参与协议）。</summary>
public enum DeviceIconKind
{
    /// <summary>认不出来的机型。</summary>
    Unknown,
    HomePod,
    HomePodMini,
    AppleTv,
    AirPortExpress,
    Mac,
    /// <summary>第三方 AirPlay 接收端（Shairport、乐播投屏、各种音箱）。</summary>
    ThirdPartySpeaker,
}

/// <summary>
/// 把 TXT 的 <c>am</c>（model）映射成人类可读名称与图标类别。
///
/// 机型串来自设备自报，第三方接收端会**伪装**成 Apple 机型
/// （本局域网那台乐播投屏就报 <c>AppleTV3,2</c>），所以这里只负责显示，
/// 绝不能拿机型串去推断协议能力——能力一律看 <c>ft</c> 位图。
/// </summary>
public static class AirplayModel
{
    /// <summary>同 <see cref="DisplayName(string?)"/>，英文界面用。</summary>
    public static string EnglishName(string? model) => string.IsNullOrWhiteSpace(model)
        ? "Unknown Device"
        : DisplayName(model).Replace("（一代）", " (1st generation)").Replace("（二代）", " (2nd generation)").Replace("（", " (").Replace("）", ")");

    /// <summary>把 <c>am</c> 映射成中文显示名。认不出来时原样返回机型串。</summary>
    public static string DisplayName(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return "未知设备";
        return model.Trim() switch
        {
            // AudioAccessory 一族全是 HomePod 系列。1,1 / 1,2 是初代（1,2 见于部分地区版本）。
            "AudioAccessory1,1" or "AudioAccessory1,2" => "HomePod（一代）",
            "AudioAccessory5,1" => "HomePod mini",
            "AudioAccessory6,1" => "HomePod（二代）",
            var m when m.StartsWith("AudioAccessory", StringComparison.Ordinal) => $"HomePod（{m}）",
            var m when m.StartsWith("AppleTV", StringComparison.Ordinal) => $"Apple TV（{m}）",
            var m when m.StartsWith("AirPort", StringComparison.Ordinal) => $"AirPort Express（{m}）",
            var m when m.StartsWith("Macmini", StringComparison.Ordinal)
                    || m.StartsWith("MacBook", StringComparison.Ordinal)
                    || m.StartsWith("iMac", StringComparison.Ordinal)
                    || m.StartsWith("Mac", StringComparison.Ordinal) => $"Mac（{m}）",
            var m => m,
        };
    }

    /// <summary>把 <c>am</c> 映射成图标类别。</summary>
    public static DeviceIconKind IconKind(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return DeviceIconKind.Unknown;
        string m = model.Trim();
        if (m.StartsWith("AudioAccessory5", StringComparison.Ordinal)) return DeviceIconKind.HomePodMini;
        if (m.StartsWith("AudioAccessory", StringComparison.Ordinal)) return DeviceIconKind.HomePod;
        if (m.StartsWith("AppleTV", StringComparison.Ordinal)) return DeviceIconKind.AppleTv;
        if (m.StartsWith("AirPort", StringComparison.Ordinal)) return DeviceIconKind.AirPortExpress;
        if (m.StartsWith("Macmini", StringComparison.Ordinal)
            || m.StartsWith("MacBook", StringComparison.Ordinal)
            || m.StartsWith("iMac", StringComparison.Ordinal)
            || m.StartsWith("MacPro", StringComparison.Ordinal)) return DeviceIconKind.Mac;
        return DeviceIconKind.ThirdPartySpeaker;
    }
}
