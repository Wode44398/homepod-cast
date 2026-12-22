using HomePodCast.App.Interop;

namespace HomePodCast.App.Services;

internal static partial class SelfCheck
{
    /// <summary>托盘图标的一次点击会送来两条通知：只算一次（见 <see cref="ClickCoalescer"/>）。</summary>
    private static void CheckClickCoalescer()
    {
        var c = new ClickCoalescer(500);
        bool first = c.Accept(10_000);
        bool echo = c.Accept(10_004);      // 同一次点击的第二条通知
        bool second = c.Accept(10_350);    // 双击的第二下
        bool next = c.Accept(10_500);      // 过了间隔：新的一次点击
        bool echo2 = c.Accept(10_503);
        Check("tray: 一次点击的两条通知只算一次", first && !echo);
        Check("tray: 双击不会开了又关", !second);
        Check("tray: 过了双击间隔，下一次点击照常算数", next && !echo2);
        Check("tray: 去重间隔取系统双击间隔（200–900 ms）",
              ClickCoalescer.ForSystemDoubleClick().WindowMs is >= 200 and <= 900);
    }
}
