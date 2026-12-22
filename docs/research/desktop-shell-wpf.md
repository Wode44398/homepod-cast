# Windows 桌面外壳技术方案（WPF / .NET 10）

面向对象：接手实现 `src/HomePodCast.App` 的工程师。
写作日期：2026-09-06。验证机器：Windows 11 Pro 26200（25H2），.NET SDK 10.0.400 + WindowsDesktop.App 10.0.11。

> **本文中的标注约定**
> - **[实测]** = 在本机 .NET 10 上编译并运行验证过，日志见文末「验证记录」。
> - **[官方文档]** = 已核对 learn.microsoft.com / dotnet-wpf 源码，附链接。
> - **[未验证]** = 推断或社区经验，没有当场跑通，落地时请自己确认。

一份完整可编译的脚手架已经在这台机器上编译并运行验证过。**验证过的源文件已落盘到**
`docs\research\code\shell\`：

```
code/shell/
├─ HomePodCast.App.csproj.sample   # 脚手架用的 csproj（正文 §7.4 是精修版）
├─ app.manifest
├─ ChromeWindow.xaml               # WindowChrome 自定义标题栏（仅编译验证）
├─ Interop/
│  ├─ NativeMethods.cs
│  ├─ IconLoader.cs
│  ├─ TrayIcon.cs
│  └─ WindowEffects.cs
└─ Services/
   ├─ SingleInstance.cs
   ├─ StartupManager.cs
   └─ LevelMeterBridge.cs
```
本文正文同样包含全部源码，两者一致。

---

## 0. 结论速览

| 项 | 结论 |
|---|---|
| 框架 | **WPF, `net10.0-windows`**。WinUI 3 与 Avalonia 均被否 |
| 现代观感 | `ThemeMode="System"`（.NET 9+ 内置 Fluent 主题）**白送 Mica + 暗色标题栏**，只需自己补圆角 |
| 托盘 | **手写 P/Invoke**，不引 WinForms、不引 Hardcodet。约 260 行，已跑通 |
| 托盘宿主窗口 | 必须是**普通顶层窗口（隐藏）**，绝不能是 message-only 窗口 |
| 单实例 | `Mutex` + `RegisterWindowMessage` + `PostMessage(HWND_BROADCAST)`；新实例先调 `AllowSetForegroundWindow(ASFW_ANY)` |
| 自启 | `HKCU\...\CurrentVersion\Run`，路径取 `Environment.ProcessPath` |
| 发布 | **framework-dependent + PublishSingleFile + R2R → 单个 1.38 MB exe，零解压**（实测） |
| MVVM | `CommunityToolkit.Mvvm` 8.4.0（源生成器） |
| 音频→UI | 音频线程只写字段，UI 侧 `CompositionTarget.Rendering` 拉取。**禁止**每个音频缓冲区 `Dispatcher.BeginInvoke` |

---

## 1. 框架选型：WPF

### 推荐：WPF，TFM = `net10.0-windows`

理由，按重要性排序：

1. **本机运行时就位。** `Microsoft.WindowsDesktop.App 10.0.11` 已装，framework-dependent 发布出来是**一个 1.38 MB 的 exe**，不需要用户装任何东西 [实测]。
2. **.NET 9 起 WPF 内置 Fluent 主题**，`ThemeMode` 一个属性就拿到 Win11 的 Mica 背景 + 暗色非客户区 + Win11 控件样式，且**在 Win10 上自动降级为不透明背景**（降级逻辑写死在 Fluent 的 `Window.xaml` 里，见 §3.4）[官方文档 + 源码]。
3. **`HwndSource` 是一等公民。** 托盘、单实例广播、DWM 都要 HWND 和 WndProc；WPF 的 `HwndSource` / `AddHook` 是最短路径。WinUI 3 里拿 HWND 要绕 `WindowNative.GetWindowHandle`，且没有等价的托管消息钩子。
4. **音频线程无约束。** WPF 的 UI 线程是普通 STA 线程，后台音频线程可以随便设 `Thread.Priority`、跑 `MMCSS`、用 `Task`。三个框架在这点上其实都行，但 WPF 的 `CompositionTarget.Rendering` 给了一个**天然与合成器同频的 UI 拉取点**（§9），另外两家要自己造。
5. `PublishSingleFile` 在 WPF 下**零警告通过** [实测]（IL3000/IL3001 一个都没报，因为脚手架里没有 `Assembly.Location`）。

### 否掉 WinUI 3 的具体缺陷

- **需要 Windows App SDK。** 本机没有，要额外拉 NuGet + 运行时。unpackaged self-contained 才能做到"单文件"，而 [官方文档](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps) 说得很清楚：unpackaged + self-contained 的 `PublishSingleFile` 是**把所有依赖塞进 exe，首次启动解压到临时目录**——就是我们在 self-contained WPF 上实测到的那个 59 MB + `%TEMP%\.net\` 解压行为，比 framework-dependent WPF 的 1.38 MB 零解压差一个量级。
- 还要处理 `WindowsAppSdkUndockedRegFreeWinRTInitialize`、`WindowsAppSdkDeploymentManagerInitialize` 这些部署开关 [官方文档]。
- **Windows App SDK 1.8 对 .NET 10 的官方支持状态我没查到明确声明** → 见 open questions。
- WinUI 3 没有内置托盘 API，一样得手写 P/Invoke——**这块工作量三家完全相同，不构成选型理由**。
- 换来的好处（真 WinUI 控件库、更好的合成器动画）对一个"设备列表 + 电平表 + 设置"的小工具不值这个部署代价。

### 否掉 Avalonia 的具体缺陷

- Mica / 圆角 / 暗色标题栏在 Avalonia 上是它自己的 `TransparencyLevelHint` 抽象，**不是直接调 DWM**；要精确控制 `DWMSBT_MAINWINDOW` 还是得自己 P/Invoke，等于 WPF 的工作量加上一层要绕开的抽象。
- 跨平台是它的核心价值，而本项目是**纯 Windows**（AirPlay 发送端 + 系统音频捕获都要 WASAPI），跨平台价值为零。
- framework-dependent 发布依赖 `Microsoft.NETCore.App` 而非 `WindowsDesktop.App`，本机有；但 Avalonia 自己的原生渲染后端（SkiaSharp）**必须随包发布**，单文件会退化成"解压式单文件"，同样输给 WPF。

---

## 2. 托盘图标：手写 P/Invoke

### 2.1 选型：手写 vs Hardcodet.NotifyIcon.Wpf

**推荐手写。** Hardcodet（MIT）是好库，但：

- 它把 WPF `ContextMenu` / `Popup` / `ToolTip` 的定位逻辑全包了，代价是一层你调不动的抽象；本项目要在托盘菜单里塞设备列表和音量条，迟早要改它。
- 手写版本 260 行，本文给全，且**已在本机跑通**。
- 唯一真正难的两点（`TaskbarCreated` 重注册、`ContextMenu` 的 DPI/前台焦点）本文都给了答案。

**什么时候该用 Hardcodet**：如果你只要"图标 + 一个三项菜单"且不想读 Win32 文档，直接 `dotnet add package Hardcodet.NotifyIcon.Wpf`，省两天。本文的坑清单对它同样适用（它内部也踩过这些）。

### 2.2 五个必须知道的事实

1. **宿主窗口不能是 message-only。**
   [官方文档](https://learn.microsoft.com/en-us/windows/win32/winmsg/window-features)（Window Features → Message-Only Windows）原文：
   > "A message-only window enables you to send and receive messages. It is not visible, has no z-order, cannot be enumerated, and **does not receive broadcast messages**."

   而 `TaskbarCreated` 是**广播**给所有顶层窗口的 [官方文档](https://learn.microsoft.com/en-us/windows/win32/shell/taskbar)。所以宿主必须是"普通顶层窗口，只是从不 `ShowWindow`"。加 `WS_EX_TOOLWINDOW`（0x80）让它不进 Alt+Tab。
   同一条限制也命中单实例的 `HWND_BROADCAST`（§5）——两件事共用一个宿主窗口正好。

2. **`sizeof(NOTIFYICONDATAW)` = 976（x64）** [实测]。直接 `Marshal.SizeOf<NOTIFYICONDATAW>()`，别硬编码，也别用 `NOTIFYICONDATA_V*_SIZE` 那套兼容值——那是给 XP 之前用的。
   `sizeof(NOTIFYICONIDENTIFIER)` = 40 [实测]。

3. **`NIM_SETVERSION` 必须是 `NIM_ADD` 之后的独立一次调用**，`uVersion = NOTIFYICON_VERSION_4 = 4`。版本 4 下参数打包变了 [官方文档]：
   ```
   LOWORD(lParam) = 通知码 (WM_CONTEXTMENU / NIN_SELECT / ...)
   HIWORD(lParam) = 图标 ID（16 位）
   GET_X_LPARAM(wParam) = 屏幕 X 锚点（像素）
   GET_Y_LPARAM(wParam) = 屏幕 Y 锚点（像素）
   ```
   注意：坐标在 **wParam**，通知码在 **lParam**，跟 v3 完全相反。这是最常见的抄错点。

4. **版本 4 会关掉标准 tooltip**，必须同时加 `NIF_SHOWTIP (0x80)` 才有 tooltip [官方文档]。

5. **不要用 `guidItem` 标识图标。** 文档明说：GUID 注册时绑定了二进制文件路径，**文件一移动图标就不显示了**，除非新旧文件被同一家公司 Authenticode 签名 [官方文档]。单文件 exe 天天被用户挪来挪去 → 用 `hWnd + uID`。

### 2.3 图标加载：不要用 `LoadIconMetric` + `Marshal.GetHINSTANCE`

网上最流行的写法是
```csharp
IntPtr hinst = Marshal.GetHINSTANCE(typeof(X).Module);
LoadIconMetric(hinst, MAKEINTRESOURCE(id), LIM_SMALL, out h);   // ← 错
```
这在 .NET Core 上行不通：`GetHINSTANCE` 给的是**托管程序集**的 HINSTANCE，里面没有 Win32 图标资源（`<ApplicationIcon>` 是塞进 apphost `.exe` 的，资源 ID 是 SDK 内部实现细节）；而 `PublishSingleFile` 下托管程序集根本没有模块基址，`Marshal.GetHINSTANCE` 返回 -1 [官方文档：single-file API incompatibility 表]。

**正确做法**：把 `.ico` 作为托管 `EmbeddedResource` 打包，运行时自己解析 ICONDIR 挑最合适的一帧，交给 `CreateIconFromResourceEx`。三种发布模式（framework-dependent / self-contained / single-file）行为完全一致 [实测：single-file 与普通输出都成功]。代码见 §2.5 `IconLoader`。

`.ico` 请至少放 16/20/24/32/48/64/256 七档；托盘要的尺寸是 `GetSystemMetrics(SM_CXSMICON/SM_CYSMICON)`，在 150% DPI 下是 24×24（实测托盘图标矩形 48×72 像素，是包含内边距的槽位）。

### 2.4 暗色模式下的图标

Windows **不会**帮你换托盘图标。任务栏在浅色/深色主题下背景不同，单色图标必须自己切。

```csharp
// 读 HKCU\...\Themes\Personalize\SystemUsesLightTheme
//   （注意：任务栏跟的是 SystemUsesLightTheme，不是 AppsUseLightTheme）
// WM_SETTINGCHANGE 且 lParam 字符串 == "ImmersiveColorSet" 时重新读取并 SwapIcon
```
> **[未验证]** 我核对了 `AppsUseLightTheme` 的存在（用于窗口暗色），但 `SystemUsesLightTheme` 控制任务栏这一点是社区共识，没在官方文档里找到明文。落地时两个键都读一下比较保险。

另外 **`WM_DPICHANGED` 之后要重新加载图标**（`SM_CXSMICON` 变了）。还有一个反直觉点：[官方文档](https://learn.microsoft.com/en-us/windows/win32/shell/taskbar) 明确写着

> "On Windows 10, the taskbar also broadcasts this message [TaskbarCreated] when the DPI of the primary display changes."

也就是说主屏 DPI 变化会触发 `TaskbarCreated`，你的重注册路径自然会跑一遍——顺手在那里重载图标即可。

### 2.5 完整代码

#### `Interop/NativeMethods.cs`

```csharp
using System.Runtime.InteropServices;

namespace HomePodCast.App.Interop;

internal static class Win32
{
    // ---- window messages ----
    public const int WM_NULL          = 0x0000;
    public const int WM_DESTROY       = 0x0002;
    public const int WM_CLOSE         = 0x0010;
    public const int WM_SETTINGCHANGE = 0x001A;
    public const int WM_CONTEXTMENU   = 0x007B;
    public const int WM_MOUSEMOVE     = 0x0200;
    public const int WM_LBUTTONDOWN   = 0x0201;
    public const int WM_LBUTTONUP     = 0x0202;
    public const int WM_LBUTTONDBLCLK = 0x0203;
    public const int WM_RBUTTONUP     = 0x0205;
    public const int WM_DPICHANGED    = 0x02E0;
    public const int WM_THEMECHANGED  = 0x031A;

    // Shell_NotifyIcon v4 通知码 (shellapi.h: NIN_* = WM_USER + n)
    public const int WM_USER               = 0x0400;
    public const int NIN_SELECT            = WM_USER + 0;  // 0x0400
    public const int NIN_KEYSELECT         = WM_USER + 1;  // 0x0401
    public const int NIN_BALLOONSHOW       = WM_USER + 2;  // 0x0402
    public const int NIN_BALLOONHIDE       = WM_USER + 3;  // 0x0403
    public const int NIN_BALLOONTIMEOUT    = WM_USER + 4;  // 0x0404
    public const int NIN_BALLOONUSERCLICK  = WM_USER + 5;  // 0x0405
    public const int NIN_POPUPOPEN         = WM_USER + 6;  // 0x0406
    public const int NIN_POPUPCLOSE        = WM_USER + 7;  // 0x0407

    // ---- Shell_NotifyIcon ----
    public const int NIM_ADD = 0x00, NIM_MODIFY = 0x01, NIM_DELETE = 0x02,
                     NIM_SETFOCUS = 0x03, NIM_SETVERSION = 0x04;

    public const uint NIF_MESSAGE  = 0x01, NIF_ICON  = 0x02, NIF_TIP  = 0x04,
                      NIF_STATE    = 0x08, NIF_INFO  = 0x10, NIF_GUID = 0x20,
                      NIF_REALTIME = 0x40, NIF_SHOWTIP = 0x80;

    public const uint NIS_HIDDEN = 0x01, NIS_SHAREDICON = 0x02;

    public const uint NIIF_NONE = 0x00, NIIF_INFO = 0x01, NIIF_WARNING = 0x02,
                      NIIF_ERROR = 0x03, NIIF_USER = 0x04, NIIF_NOSOUND = 0x10,
                      NIIF_LARGE_ICON = 0x20, NIIF_RESPECT_QUIET_TIME = 0x80;

    public const uint NOTIFYICON_VERSION = 3, NOTIFYICON_VERSION_4 = 4;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct NOTIFYICONDATAW              // x64 实测 sizeof = 976
    {
        public uint   cbSize;
        public IntPtr hWnd;
        public uint   uID;
        public uint   uFlags;
        public uint   uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint   dwState;
        public uint   dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint   uVersionOrTimeout;       // union { UINT uTimeout; UINT uVersion; }
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]  public string szInfoTitle;
        public uint   dwInfoFlags;
        public Guid   guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool Shell_NotifyIconW(int dwMessage, ref NOTIFYICONDATAW lpData);

    [StructLayout(LayoutKind.Sequential)]
    public struct NOTIFYICONIDENTIFIER          // x64 实测 sizeof = 40
    { public uint cbSize; public IntPtr hWnd; public uint uID; public Guid guidItem; }

    [DllImport("shell32.dll")]
    public static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER id, out RECT loc);

    [StructLayout(LayoutKind.Sequential)] public struct RECT  { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int x, y; }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int nIndex);
    public const int SM_CXSMICON = 49, SM_CYSMICON = 50;

    // ---- 消息 / 窗口 ----
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    public static readonly IntPtr HWND_BROADCAST = new(0xFFFF);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] public static extern bool AllowSetForegroundWindow(uint pid);

    /// <summary>winuser.h: #define ASFW_ANY ((DWORD)-1)  —— 该常量值未在 learn 上列出，取自 SDK 头文件约定</summary>
    public const uint ASFW_ANY = 0xFFFFFFFF;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    public const int SW_HIDE = 0, SW_SHOW = 5, SW_RESTORE = 9;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr p);
    public const uint MSGFLT_ALLOW = 1;

    // ---- DWM（常量值全部核对自 learn.microsoft.com/dwmapi）----
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE          = 20;  // Win11 22000+ 文档化
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE_PRE20H1  = 19;  // 仅 build 18985..19040
    public const int DWMWA_WINDOW_CORNER_PREFERENCE         = 33;  // Win11 22000+
    public const int DWMWA_BORDER_COLOR                     = 34;  // Win11 22000+
    public const int DWMWA_CAPTION_COLOR                    = 35;  // Win11 22000+
    public const int DWMWA_TEXT_COLOR                       = 36;  // Win11 22000+
    public const int DWMWA_VISIBLE_FRAME_BORDER_THICKNESS   = 37;
    public const int DWMWA_SYSTEMBACKDROP_TYPE              = 38;  // Win11 22621+

    public const uint DWMWA_COLOR_NONE    = 0xFFFFFFFE;
    public const uint DWMWA_COLOR_DEFAULT = 0xFFFFFFFF;

    // DWM_SYSTEMBACKDROP_TYPE
    public const int DWMSBT_AUTO = 0, DWMSBT_NONE = 1,
                     DWMSBT_MAINWINDOW = 2,      // Mica
                     DWMSBT_TRANSIENTWINDOW = 3, // Acrylic
                     DWMSBT_TABBEDWINDOW = 4;    // Mica Alt

    // DWM_WINDOW_CORNER_PREFERENCE
    public const int DWMWCP_DEFAULT = 0, DWMWCP_DONOTROUND = 1,
                     DWMWCP_ROUND = 2, DWMWCP_ROUNDSMALL = 3;

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int pv, int cb);
    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, ref int pv, int cb);

    [StructLayout(LayoutKind.Sequential)]
    public struct MARGINS { public int cxLeftWidth, cxRightWidth, cyTopHeight, cyBottomHeight; }

    [DllImport("dwmapi.dll")]
    public static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS m);
}
```

#### `Interop/IconLoader.cs`

```csharp
using System.IO;
using System.Runtime.InteropServices;

namespace HomePodCast.App.Interop;

/// <summary>
/// 把 .ico 字节流按目标尺寸转成 HICON，不依赖 System.Drawing / WinForms，不落盘。
/// 在 framework-dependent / self-contained / single-file 三种发布下行为一致。
/// </summary>
public static class IconLoader
{
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconFromResourceEx(
        byte[] presbits, uint dwResSize, [MarshalAs(UnmanagedType.Bool)] bool fIcon,
        uint dwVer, int cxDesired, int cyDesired, uint flags);

    private const uint LR_DEFAULTCOLOR = 0x0000;
    private const uint ICON_VERSION    = 0x00030000;

    public static IntPtr FromIcoBytes(ReadOnlySpan<byte> ico, int cx, int cy)
    {
        // ICONDIR: WORD reserved(0), WORD type(1=icon), WORD count
        if (ico.Length < 6) throw new ArgumentException("not an .ico", nameof(ico));
        int count = BitConverter.ToUInt16(ico[4..6]);
        if (count == 0) throw new ArgumentException("empty .ico", nameof(ico));

        int bestIdx = -1, bestScore = int.MaxValue;
        for (int i = 0; i < count; i++)
        {
            int e = 6 + i * 16;                     // ICONDIRENTRY 固定 16 字节
            if (e + 16 > ico.Length) break;
            int w = ico[e]     == 0 ? 256 : ico[e];     // 0 表示 256
            int h = ico[e + 1] == 0 ? 256 : ico[e + 1];
            int score = (w == cx && h == cy) ? 0                    // 优先精确匹配
                      : (w >= cx && h >= cy) ? 1000 + (w - cx)      // 其次最小的放大帧
                      :                        100000 + (cx - w);
            if (score < bestScore) { bestScore = score; bestIdx = i; }
        }
        if (bestIdx < 0) throw new ArgumentException("no usable frame", nameof(ico));

        int  be   = 6 + bestIdx * 16;
        uint size = BitConverter.ToUInt32(ico[(be +  8)..(be + 12)]);
        uint off  = BitConverter.ToUInt32(ico[(be + 12)..(be + 16)]);
        if (off + size > (uint)ico.Length) throw new ArgumentException("truncated .ico", nameof(ico));

        byte[] frame = ico.Slice((int)off, (int)size).ToArray();
        IntPtr hicon = CreateIconFromResourceEx(frame, size, true, ICON_VERSION, cx, cy, LR_DEFAULTCOLOR);
        if (hicon == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return hicon;
    }

    public static IntPtr TrayIconFromIcoBytes(ReadOnlySpan<byte> ico) =>
        FromIcoBytes(ico, Win32.GetSystemMetrics(Win32.SM_CXSMICON),
                          Win32.GetSystemMetrics(Win32.SM_CYSMICON));

    public static byte[] LoadEmbedded(string resourceName)
    {
        using var s = typeof(IconLoader).Assembly.GetManifestResourceStream(resourceName)
                      ?? throw new InvalidOperationException($"embedded resource '{resourceName}' not found");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
```

配套 csproj：
```xml
<ItemGroup>
  <EmbeddedResource Include="Assets\app.ico" LogicalName="HomePodCast.app.ico" />
</ItemGroup>
```

#### `Interop/TrayIcon.cs`

```csharp
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using static HomePodCast.App.Interop.Win32;

namespace HomePodCast.App.Interop;

public sealed class TrayIcon : IDisposable
{
    private const int  TrayCallbackMessage = WM_USER + 0x40;   // 0x0440，应用私有
    private const uint IconId = 1;

    private readonly HwndSource _host;
    private readonly uint _wmTaskbarCreated;
    private IntPtr _hIcon;
    private bool _added, _disposed;
    private string _tooltip = string.Empty;

    /// <summary>左键单击 / 键盘 Enter / 空格</summary>
    public event EventHandler? Activated;
    /// <summary>右键 / 键盘上下文菜单键。参数是屏幕锚点，单位是【物理像素】</summary>
    public event EventHandler<Point>? ContextMenuRequested;
    public event EventHandler? BalloonClicked;

    public TrayIcon()
    {
        var p = new HwndSourceParameters("HomePodCast.TrayHost")
        {
            Width = 0, Height = 0, PositionX = 0, PositionY = 0,
            // WS_OVERLAPPED，不带 WS_VISIBLE，不带 WS_CHILD，ParentWindow 保持 Zero
            //  → 这是一个「顶层但从不显示」的窗口，因此能收到广播消息。
            //    绝不要传 HWND_MESSAGE：message-only 窗口收不到 TaskbarCreated。
            WindowStyle = 0,
            ExtendedWindowStyle = 0x00000080,   // WS_EX_TOOLWINDOW：不进 Alt+Tab
            ParentWindow = IntPtr.Zero,
            UsesPerPixelOpacity = false,
        };
        _host = new HwndSource(p);
        _host.AddHook(WndProc);

        _wmTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");

        // 万一将来以管理员身份运行而 Explorer 不是，UIPI 会吃掉广播。免费保险。
        ChangeWindowMessageFilterEx(_host.Handle, _wmTaskbarCreated, MSGFLT_ALLOW, IntPtr.Zero);
    }

    public IntPtr Handle => _host.Handle;

    public string Tooltip
    {
        get => _tooltip;
        set { _tooltip = value ?? string.Empty; if (_added) Modify(NIF_TIP); }
    }

    public void SetIconFromEmbedded(string resourceName)
        => SwapIcon(IconLoader.TrayIconFromIcoBytes(IconLoader.LoadEmbedded(resourceName)));

    public void SetIconFromIcoBytes(ReadOnlySpan<byte> ico)
        => SwapIcon(IconLoader.TrayIconFromIcoBytes(ico));

    private void SwapIcon(IntPtr h)
    {
        IntPtr old = _hIcon;
        _hIcon = h;
        if (_added) Modify(NIF_ICON);
        if (old != IntPtr.Zero) DestroyIcon(old);      // 先换后毁，避免中间态没图标
    }

    public void Show()
    {
        if (_added) return;
        var data = NewData(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        if (!Shell_NotifyIconW(NIM_ADD, ref data))
            return;                                     // Explorer 还没起来；TaskbarCreated 会重试

        // NIM_SETVERSION 必须是 NIM_ADD 之后的独立调用
        var ver = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _host.Handle, uID = IconId,
            szTip = string.Empty, szInfo = string.Empty, szInfoTitle = string.Empty,
            uVersionOrTimeout = NOTIFYICON_VERSION_4,
        };
        Shell_NotifyIconW(NIM_SETVERSION, ref ver);
        _added = true;
    }

    public void Hide()
    {
        if (!_added) return;
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _host.Handle, uID = IconId,
            szTip = string.Empty, szInfo = string.Empty, szInfoTitle = string.Empty,
        };
        Shell_NotifyIconW(NIM_DELETE, ref data);
        _added = false;
    }

    public void ShowBalloon(string title, string text,
                            uint infoFlags = NIIF_INFO, bool realtime = false)
    {
        if (!_added) return;
        var data = NewData(NIF_INFO | (realtime ? NIF_REALTIME : 0));
        data.szInfoTitle  = Truncate(title, 63);
        data.szInfo       = Truncate(text, 255);
        data.dwInfoFlags  = infoFlags | NIIF_RESPECT_QUIET_TIME;
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    private void Modify(uint flags) { var d = NewData(flags); Shell_NotifyIconW(NIM_MODIFY, ref d); }

    private NOTIFYICONDATAW NewData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _host.Handle, uID = IconId, uFlags = flags,
        uCallbackMessage = TrayCallbackMessage, hIcon = _hIcon,
        szTip = Truncate(_tooltip, 127),
        szInfo = string.Empty, szInfoTitle = string.Empty,
        uVersionOrTimeout = NOTIFYICON_VERSION_4,
    };

    private static string Truncate(string s, int max)
        => string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max]);

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg == _wmTaskbarCreated)
        {
            // Explorer 重启（或 Win10+ 主屏 DPI 变化）：之前加的图标全没了，重加。
            _added = false;
            Show();
            handled = true;
            return IntPtr.Zero;
        }

        if (msg != TrayCallbackMessage) return IntPtr.Zero;

        // NOTIFYICON_VERSION_4 打包方式
        int notification = LoWord(lParam);
        // int iconId    = HiWord(lParam);      // 只有一个图标，不用管
        int x = LoWordSigned(wParam);
        int y = HiWordSigned(wParam);

        switch (notification)
        {
            case NIN_SELECT:
            case NIN_KEYSELECT:
            case WM_LBUTTONUP:
                Activated?.Invoke(this, EventArgs.Empty); handled = true; break;

            case WM_CONTEXTMENU:
            case WM_RBUTTONUP:
                ContextMenuRequested?.Invoke(this, new Point(x, y)); handled = true; break;

            case NIN_BALLOONUSERCLICK:
                BalloonClicked?.Invoke(this, EventArgs.Empty); handled = true; break;
        }
        return IntPtr.Zero;
    }

    private static int LoWord(IntPtr v)       => (int)((long)v & 0xFFFF);
    private static int LoWordSigned(IntPtr v) => unchecked((short)((long)v & 0xFFFF));
    private static int HiWordSigned(IntPtr v) => unchecked((short)(((long)v >> 16) & 0xFFFF));

    /// <summary>图标屏幕矩形（像素）。图标被折叠进溢出区时返回 false。</summary>
    public bool TryGetIconRect(out Rect rectPixels)
    {
        var id = new NOTIFYICONIDENTIFIER
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
            hWnd = _host.Handle, uID = IconId,
        };
        if (Shell_NotifyIconGetRect(ref id, out RECT r) == 0)   // S_OK
        {
            rectPixels = new Rect(r.left, r.top, r.right - r.left, r.bottom - r.top);
            return true;
        }
        rectPixels = default;
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Hide();
        if (_hIcon != IntPtr.Zero) { DestroyIcon(_hIcon); _hIcon = IntPtr.Zero; }
        _host.RemoveHook(WndProc);
        _host.Dispose();
    }
}
```

#### 右键菜单：`TrayContextMenu`

两个坑，都在这段里处理掉了：

1. **菜单点外面不消失。** WPF `ContextMenu` 是 `Popup`，需要宿主窗口是前台窗口才能拿到焦点。经典解法（KB 135788，原本是给 `TrackPopupMenu` 的，对 WPF Popup 同样有效）：显示前 `SetForegroundWindow(宿主)`，显示后 `PostMessage(宿主, WM_NULL, 0, 0)`。
2. **DPI 单位错配。** 托盘给的是**物理像素**，`Popup.HorizontalOffset/VerticalOffset` 在 `PlacementMode.AbsolutePoint` 下是**设备无关单位（DIP）**。150% DPI 下不换算菜单会偏出去 1/3 屏。用宿主 `HwndSource.CompositionTarget.TransformFromDevice` 换算。

```csharp
public static class TrayContextMenu
{
    public static void ShowAt(ContextMenu menu, IntPtr trayHostHwnd, Point anchorPixels)
    {
        var src = HwndSource.FromHwnd(trayHostHwnd);
        Point dip = anchorPixels;
        if (src?.CompositionTarget is { } ct)
            dip = ct.TransformFromDevice.Transform(anchorPixels);   // 像素 → DIP

        SetForegroundWindow(trayHostHwnd);

        menu.Placement        = PlacementMode.AbsolutePoint;
        menu.HorizontalOffset = dip.X;
        menu.VerticalOffset   = dip.Y;
        menu.StaysOpen        = false;
        menu.IsOpen           = true;

        PostMessageW(trayHostHwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
    }
}
```

> **[未验证]** `TransformFromDevice` 用的是**宿主窗口所在屏幕**的 DPI。多显示器 + 每屏不同 DPI 时，若托盘在另一块屏上，换算会偏。稳妥做法是用 `TryGetIconRect()` 拿到图标矩形，`MonitorFromRect` 找到那块屏，`GetDpiForMonitor` 取真实 DPI 再换算。本机是单一 DPI，没能验证这条路径。

---

## 3. 窗口观感：Mica / 暗色 / 圆角 / 自定义标题栏

### 3.1 核心结论：绝大部分白送，别自己造

`.NET 9` 起 WPF 内置 Fluent 主题。在 `App.xaml` 上加一个属性：

```xml
<Application ... ThemeMode="System">
```
csproj 里配套 `<NoWarn>$(NoWarn);WPF0001</NoWarn>`（`Application.ThemeMode` 带 `[Experimental("WPF0001")]`，在 `windowsdesktop-10.0` / `11.0` 上**仍然是 Experimental** [官方文档](https://learn.microsoft.com/en-us/dotnet/api/system.windows.application.thememode?view=windowsdesktop-10.0)）。

**实测读回 DWM 属性确认它真的生效了**：

```
PROBE sbt=2 darkAttr=1 corner=2 compTargetBg=#00FFFFFF
      windowBackground=#00FFFFFF styleSet=True allowsTransparency=False
```
- `sbt=2` = `DWMSBT_MAINWINDOW`（Mica）✔ WPF 自己设的
- `darkAttr=1` = `DWMWA_USE_IMMERSIVE_DARK_MODE` 已开 ✔ WPF 自己设的（系统当时是暗色）
- `corner=2` = `DWMWCP_ROUND` ✔ **这一个是我自己调的，WPF 不管圆角**
- `compTargetBg` / `windowBackground` 都是 `#00FFFFFF`（全透明）

### 3.2 WPF 内部到底做了什么（源码，决定你能不能踩雷）

`WindowBackdropManager.cs`（[dotnet/wpf](https://github.com/dotnet/wpf/blob/main/src/Microsoft.DotNet.Wpf/src/PresentationFramework/System/Windows/Appearance/WindowBackdropManager.cs)）关键逻辑：

```csharp
internal static bool SetBackdrop(Window window, WindowBackdropType backdropType)
{
    if (window is null || !IsSupported(backdropType)
        || window.AllowsTransparency        // ← AllowsTransparency=true 直接放弃
        || !IsBackdropEnabled) return false;
    ...
}

private static bool ApplyBackdrop(IntPtr hwnd, WindowBackdropType t)
{
    UpdateGlassFrame(hwnd, t);              // DwmExtendFrameIntoClientArea(-1,-1,-1,-1)
    ... DwmSetWindowAttributeSystemBackdropType(hwnd, DWMSBT_MAINWINDOW);
}

private static bool RemoveBackground(IntPtr hwnd)
{
    ... windowSource.CompositionTarget.BackgroundColor = Colors.Transparent;
}

internal static bool IsBackdropEnabled => _isBackdropEnabled ??=
    Utility.IsWindows11_22H2OrNewer &&      // Build >= 22621
    !FrameworkAppContextSwitches.DisableFluentThemeWindowBackdrop;
```

`Utilities.cs` 的版本闸门（**都是拿 `Environment.OSVersion.Version.Build` 直接比数字**）：
```csharp
public static bool IsOSWindows11OrNewer  => _osVersion.Build >= 22000;
public static bool IsWindows11_22H2OrNewer => _osVersion.Build >= 22621;
```

`Window.SetImmersiveDarkMode` 的闸门是 `IsOSWindows11OrNewer`（22000），而 `NativeMethods` 里那个 `Assert.IsTrue(Utility.IsWindows11_22H2OrNewer)` 只在 Debug 生效。

> **重要且反直觉**：`Environment.OSVersion.Version.Build` 在 .NET Core 上返回**真实 build**（走 `RtlGetVersion`），**不受 app.manifest 的 `<supportedOS>` 影响**。本机实测返回 `10.0.26200.0`，而我的 manifest 里只声明到 Win10 GUID。所以这些闸门不需要 manifest 配合。

### 3.3 三个会静默毁掉 Mica 的写法

1. **`<Window Background="...">`** — Fluent 的 `DefaultWindowStyle` 用 `<Setter Property="Background" Value="Transparent"/>` 让 Mica 透出来；你在 Window 上写本地值会**赢过 Style setter**，Mica 就被挡住了。要底色请在内层 `Border`/`Grid` 上加半透明画刷。
2. **`<Window Style="...">`** — `ThemeManager.ApplyStyleOnWindow` 里写着 `if (window.Style == null)` 才套 Fluent 样式。你自己设 Style，就同时失去 Transparent 背景**和** Win10 自动降级。要改样式请 `BasedOn` Fluent 的 `DefaultWindowStyle`。
3. **`AllowsTransparency="True"`** — `SetBackdrop` 第一行就 `return false`。想要自定义形状就别指望 Mica，二选一。

### 3.4 Win10 降级：自动的，但有一个 build 空洞

Fluent 的 `Styles/Window.xaml` 里有三个 DataTrigger 把 `Background` 换回不透明 `WindowBackground`：
```xml
<DataTrigger Binding="{Binding Path=(SystemParameters.HighContrast)}" Value="True">…</DataTrigger>
<DataTrigger Binding="{Binding Path=(ms:FrameworkAppContextSwitches.DisableFluentThemeWindowBackdrop)}" Value="True">…</DataTrigger>
<DataTrigger Binding="{Binding Path=(standard:Utility.IsOSWindows11OrNewer)}" Value="False">…</DataTrigger>
```

于是：
- **Win10（< 22000）**：背景自动变不透明，控件仍是 Fluent 样式，暗色标题栏不生效（`SetImmersiveDarkMode` 的闸门是 22000）。观感 = 「Win11 风格控件 + Win10 标题栏」，可接受，无需额外代码。
- **Win11 21H2（22000 ≤ build < 22621）**：⚠️ **这是个洞**。降级 trigger 判的是 `>= 22000` → 不触发，背景保持 `Transparent`；但 backdrop 判的是 `>= 22621` → 不应用。结果是**客户区完全透明**。
  修补（写进 `SourceInitialized`）：
  ```csharp
  if (WindowEffects.IsWin11 && !WindowEffects.IsWin11_22H2)
      SetResourceReference(BackgroundProperty, "ApplicationBackgroundBrush");
  ```
  > **[未验证]** 我没有 22000–22620 的机器复现，这是读源码推出来的。但补丁本身零风险。

### 3.5 手动 DWM：`WindowEffects`

用于 Fluent 覆盖不到的场景（次级窗口、想要 Acrylic 而不是 Mica、自定义 chrome 的窗口）。
**调用顺序有讲究**，注释里写清了原因。

```csharp
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using static HomePodCast.App.Interop.Win32;

namespace HomePodCast.App.Interop;

public enum Backdrop
{
    None     = DWMSBT_NONE,
    Mica     = DWMSBT_MAINWINDOW,
    Acrylic  = DWMSBT_TRANSIENTWINDOW,
    MicaAlt  = DWMSBT_TABBEDWINDOW,
}

public static class WindowEffects
{
    private static readonly Version Os = Environment.OSVersion.Version;

    // .NET Core 走 RtlGetVersion，返回真实 build，不受 manifest supportedOS 影响。
    public static bool IsWin10       => Os.Build >= 10240;
    public static bool IsWin11       => Os.Build >= 22000;   // 圆角、暗色标题栏
    public static bool IsWin11_22H2  => Os.Build >= 22621;   // 系统 backdrop

    public static void Apply(Window w, Backdrop backdrop = Backdrop.Mica,
                             bool? dark = null, int corner = DWMWCP_DEFAULT)
    {
        IntPtr h = new WindowInteropHelper(w).EnsureHandle();
        ApplyCore(h, w, backdrop, dark ?? IsSystemDark(), corner);
    }

    /// <summary>已有 HWND 时（Window.SourceInitialized 里）直接调这个。</summary>
    public static void ApplyCore(IntPtr hwnd, Window? w, Backdrop backdrop, bool dark, int corner)
    {
        if (hwnd == IntPtr.Zero) return;

        // 顺序很重要：
        // 1) 先设暗色 —— 它会重绘非客户区。放在 backdrop 之后做会闪一帧浅色标题栏。
        SetDarkMode(hwnd, dark);

        // 2) 圆角（Win11 以下静默忽略）。
        SetCorner(hwnd, corner);

        // 3) 最后 backdrop。它只有在窗口的重定向表面透明时才可见，
        //    所以要先把 CompositionTarget 涂透明 + 把玻璃框扩到整个客户区。
        if (backdrop != Backdrop.None && IsWin11_22H2
            && !SystemParameters.HighContrast && w?.AllowsTransparency != true)
        {
            var src = HwndSource.FromHwnd(hwnd);
            if (src?.CompositionTarget is { } ct) ct.BackgroundColor = Colors.Transparent;

            var m = new MARGINS { cxLeftWidth = -1, cxRightWidth = -1,
                                  cyTopHeight = -1, cyBottomHeight = -1 };   // sheet of glass
            DwmExtendFrameIntoClientArea(hwnd, ref m);

            int v = (int)backdrop;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref v, sizeof(int));
        }
        else
        {
            var src = HwndSource.FromHwnd(hwnd);
            if (src?.CompositionTarget is { } ct) ct.BackgroundColor = SystemColors.WindowColor;

            var m = new MARGINS();
            DwmExtendFrameIntoClientArea(hwnd, ref m);

            int v = DWMSBT_NONE;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref v, sizeof(int));
        }
    }

    public static void SetDarkMode(IntPtr hwnd, bool dark)
    {
        if (hwnd == IntPtr.Zero) return;
        int v = dark ? 1 : 0;
        // 属性 20 在 Win11 22000+ 是文档化的；在 Win10 20H1..22H2 (19041..19045)
        // 同一个 id 也能用但没文档；只有短命的 18985..19040 用的是 19。
        if (DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref v, sizeof(int)) != 0)
        {
            v = dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_PRE20H1, ref v, sizeof(int));
        }
    }

    public static void SetCorner(IntPtr hwnd, int pref)
    {
        if (hwnd == IntPtr.Zero || !IsWin11) return;
        int v = pref;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref v, sizeof(int));
    }

    /// <summary>COLORREF 是 0x00BBGGRR，不是 ARGB —— 抄错这里边框会变成奇怪的颜色。</summary>
    public static void SetBorderColor(IntPtr hwnd, Color c)
    {
        if (hwnd == IntPtr.Zero || !IsWin11) return;
        int colorref = c.R | (c.G << 8) | (c.B << 16);
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref colorref, sizeof(int));
    }

    public static bool IsSystemDark()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int i && i == 0;
        }
        catch { return false; }
    }
}
```

### 3.6 自定义标题栏（WindowChrome）

**建议 v1 先不做。** `ThemeMode="System"` 给的原生标题栏 + 暗色 + Mica 已经是纯正 Win11 观感，零风险。自定义标题栏要自己实现最大化/还原/贴边/多屏/高对比度/RTL，收益有限。

真要做，下面这份编译通过 [实测编译，**视觉效果未上眼验证**]：

```xml
<Window x:Class="HomePodCast.App.ChromeWindow"
        xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:shell="clr-namespace:System.Windows.Shell;assembly=PresentationFramework"
        Title="HomePod Cast" Width="760" Height="480">
  <shell:WindowChrome.WindowChrome>
    <!-- CaptionHeight 必须等于你画的标题栏视觉高度（DIP），否则拖动/双击最大化的
         感应带和看到的标题栏对不上。
         GlassFrameThickness 至少有一边非零，否则 WPF 不再向 DWM 要框架，
         Win11 的圆角和投影会一起消失。"0,32,0,0" 保住投影同时藏掉系统标题栏。
         ResizeBorderThickness 单位是 DIP，是用户能抓住拖拽改大小的那圈。 -->
    <shell:WindowChrome CaptionHeight="32"
                        GlassFrameThickness="0,32,0,0"
                        ResizeBorderThickness="8"
                        CornerRadius="0"
                        UseAeroCaptionButtons="False"
                        NonClientFrameEdges="None"/>
  </shell:WindowChrome.WindowChrome>

  <Grid>
    <Grid.RowDefinitions>
      <RowDefinition Height="32"/>
      <RowDefinition Height="*"/>
    </Grid.RowDefinitions>

    <!-- 标题栏：这里的一切默认可拖动，
         除非子元素标了 IsHitTestVisibleInChrome="True" -->
    <Grid Background="Transparent">
      <TextBlock Text="HomePod Cast" VerticalAlignment="Center" Margin="12,0,0,0" FontSize="12"/>
      <StackPanel Orientation="Horizontal" HorizontalAlignment="Right"
                  shell:WindowChrome.IsHitTestVisibleInChrome="True">
        <Button x:Name="BtnMin"   Content="&#xE921;" FontFamily="Segoe Fluent Icons" Width="46" Height="32"/>
        <Button x:Name="BtnMax"   Content="&#xE922;" FontFamily="Segoe Fluent Icons" Width="46" Height="32"/>
        <Button x:Name="BtnClose" Content="&#xE8BB;" FontFamily="Segoe Fluent Icons" Width="46" Height="32"/>
      </StackPanel>
    </Grid>

    <ContentPresenter Grid.Row="1"/>
  </Grid>
</Window>
```

要点：
- `Background="Transparent"` 而不是不设 —— 不设的话 `Grid` 没有命中测试面，拖不动。
- 图标字体在 Win11 上是 **Segoe Fluent Icons**，Win10 上是 **Segoe MDL2 Assets**，字形码位不同（最小化 `E921` 两边都有，但不是所有字形都通用）。做降级。
- WindowChrome 自己也在管 `DwmExtendFrameIntoClientArea`（通过 `GlassFrameThickness`），而 `WindowEffects.ApplyCore` 也调它。**两者会互相覆盖**，谁后调谁赢。上面代码在 `SourceInitialized` 里调 `ApplyCore`，也就是 WPF 应用 chrome 之后 → 我们的 `-1,-1,-1,-1` 生效。
  > **[未验证]** 这个覆盖顺序在 `WindowState` 变化后会不会被 WindowChrome 重置，我没验证。若发现最大化后 Mica 消失，就在 `StateChanged` 里重调一次 `ApplyCore`。

---

## 4. 最小化到托盘的正确行为

### 设计（可配置）

| 用户动作 | 默认行为 | 可配置 |
|---|---|---|
| 关闭按钮 X | **隐藏到托盘** | `CloseButtonExits=true` 改成真退出 |
| 最小化按钮 | 隐藏到托盘 | 也可以保留为普通最小化 |
| 托盘左键 | 显示 / 隐藏切换 | — |
| 托盘菜单「退出」 | 真退出 | — |

必须设 `ShutdownMode="OnExplicitShutdown"`，否则主窗口一 `Hide()`，WPF 默认的 `OnLastWindowClose` 会把进程干掉。**代价**：`Shutdown()` 必须自己显式调，包括第二实例退出那条路径。

### `ShowInTaskbar` 的坑

改 `Window.ShowInTaskbar` 会让 WPF **销毁并重建 HWND**（因为 `WS_EX_APPWINDOW`/`WS_EX_TOOLWINDOW` 只能在创建时定；[官方文档](https://learn.microsoft.com/en-us/windows/win32/shell/taskbar) 也说要改样式必须先 `SW_HIDE`）。后果：
- 所有 `SourceInitialized` 里做的 DWM 设置（Mica、圆角、暗色）**全部丢失**
- `HwndSource.AddHook` 挂的钩子全部失效

**规避**：先 `Hide()` 再改 `ShowInTaskbar`；恢复时先改 `ShowInTaskbar=true` 再 `Show()`。或者更省事：**根本不改 `ShowInTaskbar`**——窗口 `Hide()` 之后本来就没有任务栏按钮。我倾向后者。

### 从托盘恢复：前台窗口限制

`SetForegroundWindow` 的允许条件（[官方文档](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setforegroundwindow) 原文枚举）：

> 全部满足：调用进程是桌面应用（非 UWP）；前台进程没有调过 `LockSetForegroundWindow`；没有活动菜单。
> 且至少满足一条：前台锁定超时已过 / **调用进程就是前台进程** / 调用进程由前台进程启动 / 当前没有前台窗口 / **调用进程收到了最后一次输入事件** / 前台或调用进程正在被调试。

对我们来说：
- **托盘点击恢复** → 用户刚点了我们的托盘图标，"调用进程收到了最后一次输入事件"成立 → 直接 `SetForegroundWindow` 就行。
- **第二实例唤起** → 见 §5，靠新实例调 `AllowSetForegroundWindow`。

失败时系统会**闪任务栏按钮**，这是设计如此。**不要**去抄 `AttachThreadInput` + `SetForegroundWindow` 那套 hack：它偷焦点、在新版 Windows 上不稳定、且会被用户感知为流氓行为。

```csharp
public static class WindowActivation
{
    public static void ForceShow(Window w)
    {
        if (!w.IsVisible) w.Show();
        if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;

        IntPtr h = new WindowInteropHelper(w).Handle;
        if (h != IntPtr.Zero)
        {
            ShowWindow(h, SW_RESTORE);
            SetForegroundWindow(h);     // 失败就失败，系统会闪任务栏，别硬抢
        }
        w.Activate();
        w.Focus();
    }
}
```

---

## 5. 单实例

### 方案：`Mutex` 闸门 + `RegisterWindowMessage` 广播唤起

选它而不是命名管道：不需要传参、20 行、在第一实例还没建主窗口时也能工作。
两个必须处理的点：
1. `HWND_BROADCAST` **只到顶层窗口** → 接收方就是 §2 的托盘宿主窗口（顶层但隐藏），刚好复用。
2. 接收方自己叫不动 `SetForegroundWindow` → **新实例**（此刻它是前台进程，用户刚双击的）在广播**之前**调 `AllowSetForegroundWindow(ASFW_ANY)`。

**实测通过**：第二实例启动 → 第一实例日志出现 `WAKE received`，第二实例立即退出，第一实例存活。

```csharp
using System.Threading;
using System.Windows.Interop;
using static HomePodCast.App.Interop.Win32;

namespace HomePodCast.App.Services;

public sealed class SingleInstance : IDisposable
{
    // Local\ 把 mutex 限定在登录会话内 → 多用户同机各跑各的实例，
    // 这对 per-user 的应用是正确行为。要全机唯一才用 Global\（需要权限）。
    private const string MutexName =
        @"Local\HomePodCast.SingleInstance.{6E5A2F41-9C2B-4E64-9A6E-7C2E1B4A55D1}";
    private const string WakeMessageName =
        "HomePodCast.WakeUp.{6E5A2F41-9C2B-4E64-9A6E-7C2E1B4A55D1}";

    private readonly Mutex _mutex;
    private bool _owned;

    /// <summary>实测值 0xC301（RegisterWindowMessage 返回 0xC000..0xFFFF 区间）</summary>
    public static uint WakeMessage { get; } = RegisterWindowMessageW(WakeMessageName);

    private SingleInstance(Mutex m, bool owned) { _mutex = m; _owned = owned; }
    public bool IsFirstInstance => _owned;

    public static SingleInstance Acquire()
    {
        var m = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            // 上一个实例被强杀留下 abandoned mutex 的情况
            try { if (m.WaitOne(TimeSpan.Zero)) createdNew = true; }
            catch (AbandonedMutexException) { createdNew = true; }
        }
        return new SingleInstance(m, createdNew);
    }

    /// <summary>由【第二个】实例在退出前调用。</summary>
    public static void SignalExistingInstance()
    {
        // 此刻我们是前台进程（用户刚启动我们），所以这一调用被允许成功，
        // 从而把「抢前台」的权限授予出去，第一实例才能真正弹到前面。
        AllowSetForegroundWindow(ASFW_ANY);
        PostMessageW(HWND_BROADCAST, WakeMessage, IntPtr.Zero, IntPtr.Zero);
    }

    public static bool IsWakeMessage(int msg) => (uint)msg == WakeMessage;

    public void Dispose()
    {
        if (_owned) { try { _mutex.ReleaseMutex(); } catch { } _owned = false; }
        _mutex.Dispose();
    }
}
```

接收端（挂在托盘宿主窗口上）：
```csharp
HwndSource.FromHwnd(_tray.Handle)!.AddHook(
    (IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
    {
        if (SingleInstance.IsWakeMessage(msg)) { ShowMain(); handled = true; }
        return IntPtr.Zero;
    });
```

**注意 `Mutex` 必须被根引用住**（存成字段），否则 GC 回收 → 句柄关闭 → 单实例失效。上面 `App` 持有 `_instance` 字段就是干这个的。

**要传命令行参数怎么办**：把 `PostMessage` 换成 `NamedPipeServerStream`（管道名同一个 GUID），`AllowSetForegroundWindow` 那行保留。`WM_COPYDATA` 也行但要处理 UIPI 和跨位数指针，不如管道干净。

---

## 6. 开机自启

### 推荐：`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`

三选一的实际差别：

| 方案 | 优点 | 缺点 | 判决 |
|---|---|---|---|
| **HKCU Run** | 零依赖、一个字符串、用户能在设置里管、卸载就是删一个值 | 无法提权启动（我们也不需要） | ✅ 采用 |
| 任务计划程序 | 能提权免 UAC、能设延迟启动 | 要 COM（`TaskScheduler` COM）或 shell 出 `schtasks.exe`；任务在 shell 正常启动序列**之外**跑，可能抢在 Explorer 建好托盘之前（虽然 `TaskbarCreated` 能兜底）；用户在「启动应用」里看不到，观感像流氓软件 | ❌ |
| 启动文件夹 .lnk | 用户直观 | 要 `IShellLink` COM 写快捷方式；exe 一移动 .lnk 就失效；单文件应用经常被挪 | ❌ |

### 单文件下的路径

**`Environment.ProcessPath`**。[官方文档](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview) 的 single-file API 兼容表明确说：
- `Assembly.Location` → **返回空字符串**
- `AppContext.BaseDirectory` → 自解压模式下指向 `%TEMP%\.net\<app>` 解压目录，不是 exe 所在目录
- 推荐 `Environment.ProcessPath`（.NET 6+）

**实测**：single-file 发布运行时 `Environment.ProcessPath` = `...\pub-fd\HomePodCast.exe`，正确。

### 检测当前状态：只看 Run 键会说谎

任务管理器 /「设置 → 启动应用」里的开关状态**不在** Run 键里，而在
`HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run`。

**本机实测的实际数据**（这是未文档化的，我是直接读注册表看出来的）：
```
AMDNoiseSuppression = 02-00-00-00-00-00-00-00-00-00-00-00   (12 字节, 启用)
OneDrive            = 02-00-00-00-00-00-00-00-00-00-00-00   (启用)
Docker Desktop      = 01-00-00-00-00-00-00-00-00-00-00-00   (被用户禁用)
```
规律：12 字节 `REG_BINARY`，`byte[0]` 的 **bit0 置位 = 已禁用**（观察到 0x02=启用、0x01=禁用）；`byte[4..12]` 是禁用时刻的 `FILETIME`（启用时全零）。

> **[未验证 / 未文档化]** 这套编码没有官方文档。**只读不写**——写它等于替用户做决定，而且格式随时可能变。读它是为了你的「开机自启」勾选框不对用户撒谎。

### 代码

```csharp
using Microsoft.Win32;

namespace HomePodCast.App.Services;

public static class StartupManager
{
    private const string RunKey      = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName   = "HomePodCast";
    private const string StartArgs   = "--minimized";

    /// <summary>PublishSingleFile 下也正确（Assembly.Location 会返回空串）。</summary>
    public static string ExecutablePath =>
        Environment.ProcessPath ?? Environment.GetCommandLineArgs()[0];

    private static string CommandLine => $"\"{ExecutablePath}\" {StartArgs}";   // 路径带空格必须加引号

    public static bool IsEnabled()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        if (run?.GetValue(ValueName) is not string cmd || cmd.Length == 0) return false;
        return IsApproved();
    }

    /// <summary>Run 项存在但被用户在任务管理器里关了 —— UI 上要有区别提示。</summary>
    public static bool IsBlockedByUser()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        if (run?.GetValue(ValueName) is not string) return false;
        return !IsApproved();
    }

    private static bool IsApproved()
    {
        using var k = Registry.CurrentUser.OpenSubKey(ApprovedKey);
        if (k?.GetValue(ValueName) is not byte[] b || b.Length == 0) return true;  // 没记录 = 启用
        return (b[0] & 0x01) == 0;
    }

    public static void Enable()
    {
        using var run = Registry.CurrentUser.CreateSubKey(RunKey, writable: true)
                        ?? throw new InvalidOperationException("cannot open HKCU Run key");
        run.SetValue(ValueName, CommandLine, RegistryValueKind.String);
    }

    /// <summary>卸载时也调这个。</summary>
    public static void Disable()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        run?.DeleteValue(ValueName, throwOnMissingValue: false);
        // 顺手清掉 approved 记录，否则下次 Enable() 会被旧的「用户禁用」状态静默压住
        using var app = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
        app?.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>exe 被挪过位置时修正 Run 里的旧路径。每次启动调一下。</summary>
    public static void RefreshPathIfStale()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        if (run?.GetValue(ValueName) is string cmd
            && !string.Equals(cmd, CommandLine, StringComparison.OrdinalIgnoreCase))
            run.SetValue(ValueName, CommandLine, RegistryValueKind.String);
    }

    public static bool LaunchedAtStartup(string[] args) =>
        Array.Exists(args, a => string.Equals(a, StartArgs, StringComparison.OrdinalIgnoreCase));
}
```

`--minimized` 的作用：开机启动时只出托盘不弹窗；用户手动双击时才显示主窗口。

---

## 7. 发布

### 7.1 实测结果

| 配置 | 产物 | 大小 | 首启解压 |
|---|---|---|---|
| framework-dependent + SingleFile + R2R | **1 个文件** | **1.38 MB** | **无** |
| self-contained + SingleFile + `IncludeNativeLibrariesForSelfExtract` + 压缩 | 1 个文件 | 58.93 MB | 有，落到 `%TEMP%\.net\HomePodCast\` |

两种都**实际运行验证过**（托盘出现、`Environment.ProcessPath` 正确、无异常）。

### 7.2 推荐：framework-dependent

- 用户机上已有 `Microsoft.WindowsDesktop.App 10.0.11` → 1.38 MB 单文件、零解压、启动最快。
- **WPF 的原生依赖（`wpfgfx_cor3.dll`、`PresentationNative_cor3.dll`、`D3DCompiler_47_cor3.dll`）在 framework-dependent 下来自共享框架，因此不需要 `IncludeNativeLibrariesForSelfExtract`，也就没有解压目录**。这是 framework-dependent 相对 self-contained 的关键优势，不只是体积。
- self-contained 只在「要发给完全没有 .NET 10 桌面运行时的机器」时才用。

### 7.3 `PublishSingleFile` 在 WPF 下的限制

- **必须指定 RID**（`-r win-x64`），单文件天然是平台相关的。
- 脚手架**零 IL3000/IL3001 警告** [实测]——因为没用 `Assembly.Location` / `Assembly.CodeBase`。你自己写代码时守住这条即可。
- **`Trimming` 不要开**：WPF 不支持裁剪（大量反射 + XAML 运行时解析），开了会在运行时炸。
- `EnableCompressionInSingleFile` 只对 self-contained 有意义（framework-dependent 本来就只有你自己的 IL），且**会增加启动时间**（要解压到内存）。
- `DebugType=embedded` 把 PDB 塞进程序集，否则单文件旁边会躺一个 `.pdb`。

### 7.4 csproj（完整，照抄）

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <UseWPF>true</UseWPF>
    <Nullable>enable</Nullable>
    <LangVersion>latest</LangVersion>
    <ImplicitUsings>enable</ImplicitUsings>
    <RootNamespace>HomePodCast.App</RootNamespace>
    <AssemblyName>HomePodCast</AssemblyName>

    <!-- Application.ThemeMode 带 [Experimental("WPF0001")] -->
    <NoWarn>$(NoWarn);WPF0001</NoWarn>

    <ApplicationManifest>app.manifest</ApplicationManifest>
    <ApplicationIcon>Assets\app.ico</ApplicationIcon>

    <!-- 版本 / 文件属性 -->
    <Version>0.1.0</Version>
    <AssemblyVersion>0.1.0.0</AssemblyVersion>
    <FileVersion>0.1.0.0</FileVersion>
    <InformationalVersion>0.1.0-dev</InformationalVersion>
    <Product>HomePod Cast</Product>
    <Company>HomePod Cast</Company>
    <Copyright>Copyright (c) 2026</Copyright>
    <AssemblyTitle>HomePod Cast</AssemblyTitle>

    <!-- 单文件发布默认值（命令行仍可覆盖） -->
    <PublishSingleFile>true</PublishSingleFile>
    <SelfContained>false</SelfContained>
    <RuntimeIdentifier>win-x64</RuntimeIdentifier>
    <PublishReadyToRun>true</PublishReadyToRun>
    <DebugType>embedded</DebugType>
    <SatelliteResourceLanguages>zh-Hans;en</SatelliteResourceLanguages>

    <!-- 桌面应用用工作站 GC + 并发，别用 ServerGC（会吃内存且对 UI 延迟无益） -->
    <ServerGarbageCollection>false</ServerGarbageCollection>
    <ConcurrentGarbageCollection>true</ConcurrentGarbageCollection>
    <TieredPGO>true</TieredPGO>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="CommunityToolkit.Mvvm" Version="8.4.0" />
  </ItemGroup>

  <ItemGroup>
    <EmbeddedResource Include="Assets\app.ico" LogicalName="HomePodCast.app.ico" />
  </ItemGroup>

</Project>
```

发布命令（本机必须用全路径 dotnet）：
```powershell
# 推荐：单文件、依赖共享框架、R2R
%USERPROFILE%\.dotnet\dotnet.exe publish src\HomePodCast.App\HomePodCast.App.csproj `
  -c Release -r win-x64 --self-contained false `
  -p:PublishSingleFile=true -p:PublishReadyToRun=true -p:DebugType=embedded `
  -o publish\win-x64

# 备用：自包含（发给没装 .NET 10 桌面运行时的机器）
%USERPROFILE%\.dotnet\dotnet.exe publish src\HomePodCast.App\HomePodCast.App.csproj `
  -c Release -r win-x64 --self-contained true `
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true -p:DebugType=embedded `
  -o publish\win-x64-sc
```

### 7.5 TFM 选择的一个真坑 [实测]

```
<TargetFramework>net10.0-windows</TargetFramework>
<SupportedOSPlatformVersion>10.0.19041.0</SupportedOSPlatformVersion>
```
→ **编译失败**：
```
error NETSDK1135: SupportedOSPlatformVersion 10.0.19041.0 不能高于 TargetPlatformVersion 7.0
```
裸 `net10.0-windows` 的 `TargetPlatformVersion` 默认是 **7.0**。要用更高的 `SupportedOSPlatformVersion` 必须把 TFM 写成 `net10.0-windows10.0.19041.0`（会拉入 Windows SDK 投影 / CsWinRT）。

- `net10.0-windows10.0.19041.0` 在本机**能还原并编译通过** [实测]。
- **但**除非你要用 WinRT API（比如 `SystemMediaTransportControls` 做媒体键/播放覆盖层 —— 对 AirPlay 发送端很可能要用），否则**用裸 `net10.0-windows`**，产物更小、依赖更少。
- 代价：CA1416 平台兼容性分析器会按 Windows 7 基线判，`DwmSetWindowAttribute` 之类不会给你警告（本来也不会，因为是自己的 DllImport）。版本闸门靠自己写的 `WindowEffects.IsWin11*`。

### 7.6 app.manifest

```xml
<?xml version="1.0" encoding="utf-8"?>
<assembly manifestVersion="1.0" xmlns="urn:schemas-microsoft-com:asm.v1">
  <assemblyIdentity version="1.0.0.0" name="HomePodCast.app" />

  <trustInfo xmlns="urn:schemas-microsoft-com:asm.v2">
    <security>
      <requestedPrivileges xmlns="urn:schemas-microsoft-com:asm.v3">
        <!-- 绝不要 requireAdministrator：提权后 UIPI 会挡掉来自普通权限进程的
             HWND_BROADCAST（单实例唤起会失效），而且这个应用不需要任何管理员权限。 -->
        <requestedExecutionLevel level="asInvoker" uiAccess="false" />
      </requestedPrivileges>
    </security>
  </trustInfo>

  <compatibility xmlns="urn:schemas-microsoft-com:compatibility.v1">
    <application>
      <supportedOS Id="{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}" /><!-- Win10/11 -->
      <supportedOS Id="{1f676c76-80e1-4239-95bb-83d0f6d0da78}" /><!-- Win8.1   -->
    </application>
  </compatibility>

  <application xmlns="urn:schemas-microsoft-com:asm.v3">
    <windowsSettings>
      <!-- 两个都写：新系统读 dpiAwareness，旧系统读 dpiAware -->
      <dpiAware      xmlns="http://schemas.microsoft.com/SMI/2005/WindowsSettings">true/pm</dpiAware>
      <dpiAwareness  xmlns="http://schemas.microsoft.com/SMI/2016/WindowsSettings">PerMonitorV2</dpiAwareness>
      <longPathAware xmlns="http://schemas.microsoft.com/SMI/2016/WindowsSettings">true</longPathAware>
      <activeCodePage xmlns="http://schemas.microsoft.com/SMI/2019/WindowsSettings">UTF-8</activeCodePage>
    </windowsSettings>
  </application>
</assembly>
```

- **PerMonitorV2 是必须的**：托盘坐标是像素、DWM 是像素，非 DPI 感知进程会被系统位图拉伸，Mica 边缘糊、托盘菜单错位。
- WPF 从 .NET Core 3.0 起原生支持 PerMonitorV2，不需要额外 `AppContext` 开关。
- `<supportedOS>` **不影响** `Environment.OSVersion`（.NET Core 走 `RtlGetVersion`）[实测：manifest 只声明到 Win10 GUID，仍返回 26200]，但**影响** `GetVersionEx` 和一些 shell 行为，该写还是写。

---

## 8. UI 架构

### 推荐：`CommunityToolkit.Mvvm` 8.4.0

- 纯源生成器（`[ObservableProperty]` / `[RelayCommand]` / `[NotifyPropertyChangedFor]`），**运行时零反射**，对单文件/R2R 友好。
- MIT，微软自家维护。
- 已在本机 .NET 10 上还原编译通过 [实测]。

不手写的理由很简单：手写 `INotifyPropertyChanged` 在 20 个属性以后就是纯噪音，而这个包不引入任何框架约束（不是 Prism 那种全家桶），随时能退出。

**不要引 DI 容器。** 这个应用的对象图是「一个 AirPlay 会话 + 一个设备发现器 + 一个音频捕获器 + 三四个 VM」，`App` 里手工 new 就够了。引 `Microsoft.Extensions.DependencyInjection` 只会让单文件启动多几十毫秒、让对象生命周期变得不明显。

### 目录结构

```
src/HomePodCast.App/
├─ HomePodCast.App.csproj
├─ app.manifest
├─ App.xaml / App.xaml.cs           # 组合根：单实例 → 托盘 → 主窗口
├─ Assets/
│  └─ app.ico                       # 16/20/24/32/48/64/256 七档
├─ Interop/
│  ├─ NativeMethods.cs              # 全部 P/Invoke 与常量，一个文件
│  ├─ IconLoader.cs                 # .ico → HICON
│  ├─ TrayIcon.cs                   # 托盘 + TrayContextMenu
│  └─ WindowEffects.cs              # Mica / 暗色 / 圆角 / 边框色
├─ Services/
│  ├─ SingleInstance.cs
│  ├─ StartupManager.cs
│  ├─ SettingsStore.cs              # JSON → %LOCALAPPDATA%\HomePodCast\settings.json
│  └─ LevelMeterBridge.cs           # 音频线程 → UI（见 §9）
├─ ViewModels/
│  ├─ ShellViewModel.cs
│  ├─ DeviceViewModel.cs
│  └─ SettingsViewModel.cs
├─ Views/
│  ├─ MainWindow.xaml / .cs
│  ├─ DevicesPage.xaml
│  └─ SettingsPage.xaml
└─ Controls/
   └─ LevelMeter.cs                 # 自绘 OnRender，别用 Shape/Rectangle 堆
```

`HomePodCast.Core`（协议/状态机）与 `HomePodCast.Audio`（WASAPI 捕获、编码）**不引用任何 WPF 程序集**——这条纪律要守住，否则将来做 headless 测试或 CLI 就废了。

### App 组合根

```csharp
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using HomePodCast.App.Interop;
using HomePodCast.App.Services;

namespace HomePodCast.App;

public partial class App : Application
{
    private SingleInstance? _instance;
    private TrayIcon? _tray;
    private MainWindow? _main;
    private ContextMenu? _menu;

    /// <summary>false = X 收进托盘；true = X 真退出。存进 settings.json。</summary>
    public bool CloseButtonExits { get; set; }

    private void OnStartup(object sender, StartupEventArgs e)
    {
        _instance = SingleInstance.Acquire();          // 字段持有，别让 GC 收走 Mutex
        if (!_instance.IsFirstInstance)
        {
            SingleInstance.SignalExistingInstance();
            Shutdown();                                 // ShutdownMode=OnExplicitShutdown 必须显式调
            return;
        }

        StartupManager.RefreshPathIfStale();

        _tray = new TrayIcon { Tooltip = "HomePod Cast" };
        _tray.SetIconFromEmbedded("HomePodCast.app.ico");
        _tray.Activated            += (_, _)  => ToggleMain();
        _tray.ContextMenuRequested += (_, pt) => TrayContextMenu.ShowAt(BuildMenu(), _tray!.Handle, pt);
        _tray.Show();

        // 单实例唤起消息复用托盘宿主窗口（顶层 → 能收广播）
        HwndSource.FromHwnd(_tray.Handle)!.AddHook(
            (IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
            {
                if (SingleInstance.IsWakeMessage(msg)) { ShowMain(); handled = true; }
                return IntPtr.Zero;
            });

        _main = new MainWindow();
        if (!StartupManager.LaunchedAtStartup(e.Args)) ShowMain();
    }

    private ContextMenu BuildMenu()
    {
        if (_menu is not null) return _menu;
        _menu = new ContextMenu();
        var open = new MenuItem { Header = "打开 HomePod Cast" };
        open.Click += (_, _) => ShowMain();
        var quit = new MenuItem { Header = "退出" };
        quit.Click += (_, _) => Shutdown();
        _menu.Items.Add(open);
        _menu.Items.Add(new Separator());
        _menu.Items.Add(quit);
        return _menu;
    }

    private void ShowMain()   { _main ??= new MainWindow(); WindowActivation.ForceShow(_main); }
    private void ToggleMain() =>
        (_main is { IsVisible: true, WindowState: not WindowState.Minimized }
            ? (Action)HideMain : ShowMain)();

    internal void HideMain() => _main?.Hide();

    private void OnExit(object sender, ExitEventArgs e)
    {
        _tray?.Dispose();         // 不 Dispose 会在托盘留一个「幽灵图标」直到用户鼠标划过
        _instance?.Dispose();
    }
}
```

`App.xaml`：
```xml
<Application x:Class="HomePodCast.App.App"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             ThemeMode="System"
             ShutdownMode="OnExplicitShutdown"
             Startup="OnStartup"
             Exit="OnExit">
  <Application.Resources>
    <ResourceDictionary>
      <!-- ThemeMode 已经加载 PresentationFramework.Fluent。
           不要再手动 merge Fluent.xaml：手动加的会压过 ThemeMode 加的那份，
           从而失去跟随系统明暗切换的能力（官方 using-fluent.md 明确说明）。 -->
    </ResourceDictionary>
  </Application.Resources>
</Application>
```

---

## 9. 音频线程 ↔ UI 线程

### 规则：音频线程绝不碰 Dispatcher

电平表 60 fps 的错误做法是每个音频缓冲区 `Dispatcher.BeginInvoke`。44.1 kHz / 512 帧 ≈ **86 Hz**，每次 `BeginInvoke` 分配一个 `DispatcherOperation` + 闭包，还会和输入消息抢 `DispatcherPriority.Normal` 队列 → 拖动窗口时卡顿、GC Gen0 压力、电平表反而更新不齐。

**正确模式：音频线程只写共享字段，UI 侧按帧拉取。**

`CompositionTarget.Rendering` 每个合成帧在 UI 线程触发一次（跟随显示器刷新，本机 = 你要的 60 fps 上限），是天然的拉取点，且**不分配**。

```csharp
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace HomePodCast.App.Services;

public sealed class LevelMeterBridge : ObservableObject, IDisposable
{
    private int _peakBits, _rmsBits;      // float 的原始位；Volatile 读写在 ARM64 上也正确
    private bool _hooked;
    private float _displayPeak, _displayRms;

    /// <summary>音频线程调用。无锁、无分配、无 Dispatcher。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Publish(float peak, float rms)
    {
        Volatile.Write(ref _peakBits, BitConverter.SingleToInt32Bits(peak));
        Volatile.Write(ref _rmsBits,  BitConverter.SingleToInt32Bits(rms));
    }

    /// <summary>绑定给 UI。只在 UI 线程写。</summary>
    public float Peak { get => _displayPeak; private set => SetProperty(ref _displayPeak, value); }
    public float Rms  { get => _displayRms;  private set => SetProperty(ref _displayRms,  value); }

    public void Attach() { if (!_hooked) { CompositionTarget.Rendering += OnRendering; _hooked = true; } }
    public void Detach() { if (_hooked)  { CompositionTarget.Rendering -= OnRendering; _hooked = false; } }

    private void OnRendering(object? sender, EventArgs e)
    {
        float peak = BitConverter.Int32BitsToSingle(Volatile.Read(ref _peakBits));
        float rms  = BitConverter.Int32BitsToSingle(Volatile.Read(ref _rmsBits));

        // 弹道（快起慢落）放在 UI 线程做：不管合成器实际跑多少帧，观感一致。
        const float attack = 0.6f, release = 0.08f;
        Peak = _displayPeak + (peak - _displayPeak) * (peak > _displayPeak ? attack : release);
        Rms  = _displayRms  + (rms  - _displayRms)  * (rms  > _displayRms  ? attack : release);
    }

    public void Dispose() => Detach();
}
```

### 配套纪律

1. **`Attach()` 只在电平表可见时调**，窗口隐藏到托盘时 `Detach()`。`CompositionTarget.Rendering` 挂着就会让 WPF 每帧都跑一次渲染回调，窗口不可见时纯属烧 CPU。
   ```csharp
   IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) _bridge.Attach(); else _bridge.Detach(); }
   ```
2. **电平表控件自绘**：继承 `FrameworkElement` 重写 `OnRender`，用缓存的 `Brush`/`Pen`（都 `Freeze()`）画矩形。不要用 `Rectangle` + `Height` 绑定 —— 那会触发完整的 measure/arrange，每帧都做布局。
3. **非每帧状态**（连接状态、当前曲目、错误文本）可以走 Dispatcher，但用 `DispatcherPriority.Background` 且做合并，绝不用 `Invoke`（同步，会把音频线程卡在 UI 队列后面）：
   ```csharp
   public static void Post(Action a) =>
       Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.Background, a);
   ```
4. **音频线程本身**：`Thread.IsBackground = true`，优先级不要靠 `Thread.Priority`（对 WASAPI 独占/低延迟没用），要用 **MMCSS**（`AvSetMmThreadCharacteristics("Pro Audio", ...)`）。这属于音频模块的范畴，此处只提醒别用 `ThreadPool`/`Task` 跑音频回调 —— 线程池线程会被别的工作抢走。
5. **绝不在音频回调里分配**：无 `new`、无装箱、无 LINQ、无 `string` 插值。日志也不行（用 lock-free 环形缓冲把日志条目丢给别的线程写）。

---

## 10. 验证记录

### 环境
```
OS       Windows 11 Pro 26200 (Environment.OSVersion.Version = 10.0.26200.0)
SDK      %USERPROFILE%\.dotnet\dotnet.exe  10.0.400
Runtime  Microsoft.NETCore.App 10.0.11 / Microsoft.WindowsDesktop.App 10.0.11
```
（PATH 上的 `dotnet` 是 6.0.417，编不动 net10.0 —— 全程用全路径。）

### 编译
```
Shell -> ...\bin\Debug\net10.0-windows\HomePodCast.dll
已成功生成。 0 个警告 0 个错误
```
包含 `TrayIcon` / `IconLoader` / `WindowEffects` / `SingleInstance` / `StartupManager` /
`LevelMeterBridge` / `MainWindow` / `ChromeWindow`（WindowChrome 自定义标题栏）全部源码。

### 运行时自检日志（实测原文）
```
--- start pid=93244 args=[] exe=...\HomePodCast.exe os=10.0.26200.0
    sizeof(NOTIFYICONDATAW)=976 sizeof(NOTIFYICONIDENTIFIER)=40
    themeMode=System dark=True
first=True wakeMsg=0xC301
tray hwnd=0xD80676 rectOk=True rect=4664,1368,48,72
PROBE sbt=2 darkAttr=1 corner=2 compTargetBg=#00FFFFFF
      windowBackground=#00FFFFFF styleSet=True allowsTransparency=False
```

### 单实例（实测原文）
```
22:25:53.692 --- start pid=93412 ...
22:25:53.699 first=True  wakeMsg=0xC301
22:25:53.856 tray hwnd=0x1401308 rectOk=True rect=4664,1368,48,72
22:25:57.725 --- start pid=94952 ...        ← 第二个实例
22:25:57.734 first=False wakeMsg=0xC301
22:25:57.747 WAKE received                  ← 第一个实例收到广播
```
第二实例立即退出，第一实例存活。**证明隐藏的顶层 `HwndSource` 确实能收到 `HWND_BROADCAST`。**

### 发布
```
framework-dependent + SingleFile + R2R  → HomePodCast.exe  1.38 MB  （目录里只有这一个文件）
  运行验证：托盘出现，Environment.ProcessPath = ...\pub-fd\HomePodCast.exe
self-contained + SingleFile + 压缩      → HomePodCast.exe 58.93 MB
  运行验证：托盘出现，解压到 %TEMP%\.net\HomePodCast\
```

### 注册表实测
```
HKCU\...\Explorer\StartupApproved\Run:
  OneDrive       = 02-00-00-00-00-00-00-00-00-00-00-00   (启用)
  Docker Desktop = 01-00-00-00-00-00-00-00-00-00-00-00   (禁用)
```

---

## 11. 坑清单（给赶时间的人）

1. 托盘宿主窗口**不能**是 message-only（`HWND_MESSAGE`）—— 收不到 `TaskbarCreated`，也收不到单实例广播。用「隐藏的顶层窗口 + `WS_EX_TOOLWINDOW`」。
2. v4 协议下**坐标在 `wParam`、通知码在 `lParam`**，跟 v3 相反。
3. v4 不加 `NIF_SHOWTIP` 就没有 tooltip。
4. `NIM_SETVERSION` 必须是 `NIM_ADD` 之后的**独立调用**。
5. 别用 `guidItem` —— exe 一移动图标就消失。
6. 别用 `Marshal.GetHINSTANCE` + `LoadIconMetric` 加载图标 —— 托管程序集没有 Win32 图标资源，单文件下更是直接返回 -1。自己解析 `.ico` + `CreateIconFromResourceEx`。
7. `<Window Background="...">` 会**静默**盖掉 Fluent 的 `Transparent`，Mica 消失。要底色就加内层 `Border`。
8. `<Window Style="...">` 会让 `ThemeManager` 整个跳过（源码里是 `if (window.Style == null)`），连 Win10 自动降级一起丢。
9. `AllowsTransparency="True"` 和 Mica 互斥。
10. **Win11 21H2（22000–22620）背景会全透明** —— 降级 trigger 判 22000，backdrop 判 22621，中间有洞。手动补 `Background`。
11. `ShutdownMode` 忘了设 `OnExplicitShutdown`，主窗口一 `Hide()` 进程就没了。
12. 改 `ShowInTaskbar` 会重建 HWND，`SourceInitialized` 里做的 DWM 设置和 `AddHook` 全丢。最好别改。
13. `Mutex` 必须用字段持有，被 GC 收走单实例就失效。
14. 第二实例必须在广播**之前**调 `AllowSetForegroundWindow(ASFW_ANY)`，否则第一实例只会闪任务栏。
15. `SupportedOSPlatformVersion > 7.0` 需要带版本号的 TFM，裸 `net10.0-windows` 会报 `NETSDK1135`。
16. 单文件下 `Assembly.Location` 是空串、`AppContext.BaseDirectory` 指向解压目录 —— 自启路径必须用 `Environment.ProcessPath`。
17. 只读 `Run` 键判断自启状态会说谎，还要读 `StartupApproved\Run`（只读别写）。
18. WPF 项目开 `ImplicitUsings` **不包含 `System.IO`**（实测 `MemoryStream` 找不到），要显式 `using System.IO;`。
19. WPF 不支持 `PublishTrimmed`，别开。
20. `App.OnExit` 里忘了 `_tray.Dispose()` → 托盘留幽灵图标，要鼠标划过才消失。
21. 托盘菜单坐标是**像素**，`Popup` 偏移是 **DIP**，不换算在高 DPI 下菜单会飞出去。
22. `DWMWA_BORDER_COLOR` 收的是 **COLORREF（0x00BBGGRR）**，不是 ARGB。

---

## 12. 参考

- [DWMWINDOWATTRIBUTE (dwmapi.h)](https://learn.microsoft.com/en-us/windows/win32/api/dwmapi/ne-dwmapi-dwmwindowattribute)
- [DWM_SYSTEMBACKDROP_TYPE](https://learn.microsoft.com/en-us/windows/win32/api/dwmapi/ne-dwmapi-dwm_systembackdrop_type)
- [DWM_WINDOW_CORNER_PREFERENCE](https://learn.microsoft.com/en-us/windows/win32/api/dwmapi/ne-dwmapi-dwm_window_corner_preference)
- [NOTIFYICONDATA](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/ns-shellapi-notifyicondataa)
- [Shell_NotifyIconGetRect](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-shell_notifyicongetrect)
- [The Taskbar (TaskbarCreated / v4 消息)](https://learn.microsoft.com/en-us/windows/win32/shell/taskbar)
- [Window Features (Message-Only Windows)](https://learn.microsoft.com/en-us/windows/win32/winmsg/window-features)
- [SetForegroundWindow](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-setforegroundwindow) / [AllowSetForegroundWindow](https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-allowsetforegroundwindow)
- [Application.ThemeMode](https://learn.microsoft.com/en-us/dotnet/api/system.windows.application.thememode?view=windowsdesktop-10.0)
- [dotnet/wpf — using-fluent.md](https://github.com/dotnet/wpf/blob/main/Documentation/docs/using-fluent.md)
- [dotnet/wpf — WindowBackdropManager.cs](https://github.com/dotnet/wpf/blob/main/src/Microsoft.DotNet.Wpf/src/PresentationFramework/System/Windows/Appearance/WindowBackdropManager.cs)
- [dotnet/wpf — Styles/Window.xaml (Fluent)](https://github.com/dotnet/wpf/blob/main/src/Microsoft.DotNet.Wpf/src/Themes/PresentationFramework.Fluent/Styles/Window.xaml)
- [Single-file deployment overview](https://learn.microsoft.com/en-us/dotnet/core/deploying/single-file/overview)
- [What's new in WPF for .NET 10](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/whats-new/net100)
- [Windows App SDK self-contained deployment](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/self-contained-deploy/deploy-self-contained-apps)
