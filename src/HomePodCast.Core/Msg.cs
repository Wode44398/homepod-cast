namespace HomePodCast;

/// <summary>
/// 代码里拼出来的句子（报错、事件日志、诊断报告）的中英两份。跟界面语言走，由 App 的 <c>Loc</c> 在初始化和切语言时设置。
/// 界面上的固定文字不在这里，在 <c>Localization/Strings.*.xaml</c> 和页面的 <c>i18n.js</c>。
///
/// 英文那句里不要出现 authentication / busy：<c>AirplayStreamController.Explain</c> 拿这两个词认设备返回的错误。
/// </summary>
public static class Msg
{
    public static bool English { get; set; }

    public static string T(string zh, string en) => English ? en : zh;
}
