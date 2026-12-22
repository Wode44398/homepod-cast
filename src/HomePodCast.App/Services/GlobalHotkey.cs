using System.Windows.Input;
using static HomePodCast.App.Interop.Win32;

namespace HomePodCast.App.Services;

/// <summary>
/// 全局热键（ui-spec 第 6 节，默认 Ctrl+Shift+H）。
///
/// 注册在托盘宿主窗口上，而不是主窗口 —— 主窗口会被隐藏甚至还没创建，
/// 而 RegisterHotKey 绑的是 HWND，窗口一销毁热键就没了。
///
/// **必须带 MOD_NOREPEAT**：不带的话按住不放会以键盘重复速率狂发 WM_HOTKEY，
/// 窗口会疯狂显示/隐藏。
/// </summary>
public sealed class GlobalHotkey : IDisposable
{
    private const int HotkeyId = 0xB001;

    private readonly IntPtr _hwnd;
    private bool _registered;

    public GlobalHotkey(IntPtr hostHwnd) => _hwnd = hostHwnd;

    /// <summary>注册成功返回 true。返回 false 通常意味着组合被别的程序占了，要提示用户换一个。</summary>
    public bool Register(string gesture)
    {
        Unregister();
        if (!TryParse(gesture, out uint mods, out uint vk)) return false;
        _registered = RegisterHotKey(_hwnd, HotkeyId, mods | MOD_NOREPEAT, vk);
        return _registered;
    }

    public void Unregister()
    {
        if (!_registered) return;
        UnregisterHotKey(_hwnd, HotkeyId);
        _registered = false;
    }

    /// <summary>在托盘宿主窗口的 WndProc 里调一下。</summary>
    public static bool IsOurHotkey(int msg, IntPtr wParam)
        => msg == WM_HOTKEY && (int)wParam == HotkeyId;

    /// <summary>解析 "Ctrl+Shift+H" 这样的串。认不出来返回 false，绝不抛。</summary>
    public static bool TryParse(string gesture, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(gesture)) return false;

        foreach (string raw in gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl" or "control": modifiers |= MOD_CONTROL; break;
                case "shift": modifiers |= MOD_SHIFT; break;
                case "alt": modifiers |= MOD_ALT; break;
                case "win" or "windows": modifiers |= MOD_WIN; break;
                default:
                    if (!Enum.TryParse<Key>(raw, ignoreCase: true, out var key)) return false;
                    int vk = KeyInterop.VirtualKeyFromKey(key);
                    if (vk == 0) return false;
                    virtualKey = (uint)vk;
                    break;
            }
        }

        // 只有修饰键没有主键的组合注册不上（系统会返回失败），提前拦掉。
        return virtualKey != 0 && modifiers != 0;
    }

    public void Dispose() => Unregister();
}
