using HomePodCast.App.Contracts;
using HomePodCast.App.Localization;
using HomePodCast.Core.Discovery;

namespace HomePodCast.App.ViewModels;

/// <summary>
/// 设备列表里的一行（ui-spec 2.1）。
///
/// 徽章与置灰规则全在这里，视图只做绑定，不做判断 ——
/// 这样「仅限家庭 → 整行不可点」这条规则只有一处实现，不会漏。
/// </summary>
public sealed class DeviceItemViewModel : ObservableObject
{
    public DeviceItemViewModel(DiscoveredDevice device)
    {
        Device = device;
    }

    public DiscoveredDevice Device { get; }

    public string Id => Device.Id;
    public string Name => Device.Name;

    /// <summary>副标题：机型 + IP。</summary>
    public string Subtitle => $"{Device.ModelText} · {Device.Address}";

    /// <summary>
    /// 屏幕阅读器念的那一句。不设 <c>AutomationProperties.Name</c> 时 UIA 会回退到
    /// 对项调 <c>ToString()</c>，念出来是类名（实测 "HomePodCast.App.ViewModels.DeviceItemViewModel"）。
    /// 连不上的设备要把原因一起念出来，否则用户只知道"点不动"却不知道为什么。
    /// </summary>
    public string AccessibleName => IsSelectable
        ? Msg.T($"{Name}，{Subtitle}", $"{Name}, {Subtitle}")
        : Msg.T($"{Name}，{Subtitle}，{Loc.T("S.Badge.HomeOnly")}", $"{Name}, {Subtitle}, {Loc.T("S.Badge.HomeOnly")}");

    public DeviceIconKind IconKind => Device.IconKind;

    // ---- 徽章 ----
    public bool IsAirPlay2 => Device.Generation == AirPlayGeneration.AirPlay2;
    public string GenerationBadge => Loc.T(IsAirPlay2 ? "S.Badge.AirPlay2" : "S.Badge.AirPlay1");
    public bool ShowPasswordBadge => Device.RequiresPassword;
    public bool ShowHomeOnlyBadge => Device.HomeMembersOnly;
    public string PasswordBadge => Loc.T("S.Badge.NeedPassword");
    public string HomeOnlyBadge => Loc.T("S.Badge.HomeOnly");

    /// <summary>「仅限家庭」的行不可点。「需密码」的行可点，点了给提示。</summary>
    public bool IsSelectable => Device.IsSelectable;

    /// <summary>置灰行下面那句「怎么改」的指路话（ui-spec 2.1 原文）。</summary>
    public string? Hint => Device.HomeMembersOnly
        ? Loc.T("S.Devices.HomeOnlyHint")
        : Device.RequiresPassword ? Loc.T("S.Devices.PasswordUnsupported") : null;

    public bool ShowHint => Hint is not null;

    /// <summary>语言切换后刷新所有派生字符串。</summary>
    public void RefreshStrings()
    {
        OnPropertyChanged(nameof(GenerationBadge));
        OnPropertyChanged(nameof(PasswordBadge));
        OnPropertyChanged(nameof(HomeOnlyBadge));
        OnPropertyChanged(nameof(Hint));
        OnPropertyChanged(nameof(ShowHint));
    }
}
