using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using HomePodCast.App.Contracts;

namespace HomePodCast.App.Controls;

/// <summary>
/// 双声道电平表（ui-spec 2.3）。60fps，带 1.5 秒峰值保持与 1 秒削波红点。
///
/// **实现的核心约束：每帧不能分配任何堆对象。**
/// 所以：
/// <list type="bullet">
/// <item>不用 OnRender + DrawingContext —— 每次 InvalidateVisual 都会重录一遍
///   绘制指令表，那是每帧几百字节的垃圾，60fps 下 Gen0 会被喂饱。</item>
/// <item>用 <see cref="WriteableBitmap"/>：像素写进一个**只在尺寸变化时重建**的 int[]，
///   再一次 WritePixels 交给合成器。WritePixels(Int32Rect, Array, int, int) 这个重载
///   不分配。OnRender 只在尺寸变化时跑一次（把这张位图画进来），之后每帧只改像素 ——
///   WriteableBitmap 自己会通知渲染系统重传纹理，不需要 InvalidateVisual。</item>
/// <item>渐变色按 x 预先算成两张查找表（亮/暗各一），每帧只是拷贝整数。</item>
/// </list>
///
/// **不要继承 <see cref="Image"/>。** 实测过：Source 为 null 的 Image，
/// 它的 ArrangeOverride 会返回 0×0（尺寸由内容决定），于是 SizeChanged 永远不触发、
/// Rebuild 永远不跑、Source 永远是 null —— 死锁在「没内容所以没尺寸，没尺寸所以不生成内容」上，
/// 表现是电平表位置一片空白但不报任何错。继承 FrameworkElement 自己量尺寸就没这个问题。
///
/// 数据是**拉**过来的（<see cref="ILevelSource.Read"/>），不是音频线程推的 ——
/// 原因见 ILevelSource 的注释。
/// </summary>
public sealed class LevelMeter : FrameworkElement
{
    /// <summary>刻度下限。低于它的电平一律画成 0 长度。</summary>
    private const double MinDb = -60.0;
    /// <summary>渐变的拐点：绿→黄在 -6 dBFS。</summary>
    private const double KneeDb = -6.0;
    /// <summary>ui-spec：>-0.1 dBFS 算削波。</summary>
    private const float ClipThreshold = 0.98855f; // 10^(-0.1/20)
    private static readonly TimeSpan PeakHold = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan ClipHold = TimeSpan.FromSeconds(1.0);

    /// <summary>刻度线位置（dBFS），ui-spec 2.3 指定的五档。</summary>
    private static readonly double[] Ticks = [-60, -40, -20, -6, 0];

    public static readonly DependencyProperty SourceProviderProperty =
        DependencyProperty.Register(nameof(SourceProvider), typeof(ILevelSource), typeof(LevelMeter),
            new PropertyMetadata(null));

    /// <summary>电平数据源。为 null 时表停在零位。</summary>
    public ILevelSource? SourceProvider
    {
        get => (ILevelSource?)GetValue(SourceProviderProperty);
        set => SetValue(SourceProviderProperty, value);
    }

    private WriteableBitmap? _bmp;
    private int[] _buf = [];
    private int _pw, _ph;               // 位图的像素尺寸
    private int[] _lutBright = [];      // x → 亮色（RMS 段）
    private int[] _lutDim = [];         // x → 暗色（峰值段）
    private int _trackColor, _tickColor, _peakColor;
    private bool _hooked;

    // 弹道与保持状态（全是值类型字段，不产生分配）
    private float _lDisp, _rDisp, _lRms, _rRms;
    private float _lHold, _rHold;
    private DateTime _lHoldAt = DateTime.MinValue, _rHoldAt = DateTime.MinValue;
    private DateTime _lClipAt = DateTime.MinValue, _rClipAt = DateTime.MinValue;

    public LevelMeter()
    {
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);
        Loaded += (_, _) => { Rebuild(); Hook(); };
        Unloaded += (_, _) => Unhook();
        SizeChanged += (_, _) => Rebuild();
        IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) Hook(); else Unhook(); };
    }

    /// <summary>
    /// 占满给的宽度、用显式 Height 决定高度。不能返回 0 ——
    /// 返回 0 就永远拿不到尺寸，也就永远画不出来（见类注释）。
    /// </summary>
    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width;
        double h = double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height;
        return new Size(w, h);
    }

    /// <summary>只在尺寸/主题变化时跑；每帧的像素更新由 WriteableBitmap 自己通知渲染系统。</summary>
    protected override void OnRender(DrawingContext dc)
    {
        if (_bmp is null) return;
        dc.DrawImage(_bmp, new Rect(0, 0, ActualWidth, ActualHeight));
    }

    private void Hook()
    {
        if (_hooked || !IsVisible) return;
        CompositionTarget.Rendering += OnRendering;
        _hooked = true;
    }

    private void Unhook()
    {
        if (!_hooked) return;
        // 忘了摘钩子的话，窗口隐藏到托盘之后这个回调还在每帧跑，白烧一个核心。
        CompositionTarget.Rendering -= OnRendering;
        _hooked = false;
    }

    /// <summary>主题切换时重算颜色查找表（颜色 token 换了一整本字典）。</summary>
    public void RefreshTheme() => Rebuild();

    private void Rebuild()
    {
        double dpiScaleX = 1, dpiScaleY = 1;
        var dpi = VisualTreeHelper.GetDpi(this);
        if (dpi.DpiScaleX > 0) { dpiScaleX = dpi.DpiScaleX; dpiScaleY = dpi.DpiScaleY; }

        int w = Math.Max(1, (int)Math.Round(ActualWidth * dpiScaleX));
        int h = Math.Max(1, (int)Math.Round(ActualHeight * dpiScaleY));
        if (w <= 1 || h <= 1) return;

        if (_bmp is null || _pw != w || _ph != h)
        {
            _pw = w; _ph = h;
            // 用 Bgra32（**非**预乘）而不是 Pbgra32：底槽、刻度这些颜色都是半透明的
            // （#1FFFFFFF 之类），预乘格式要求 RGB ≤ A，直接把直通 ARGB 写进 Pbgra32
            // 是非法组合 —— 不报错，只是画出来什么都看不见。
            _bmp = new WriteableBitmap(w, h, 96 * dpiScaleX, 96 * dpiScaleY, PixelFormats.Bgra32, null);
            _buf = new int[w * h];
            InvalidateVisual();   // 换了位图对象才需要重录一次绘制指令
        }

        BuildLuts(w);
    }

    private void BuildLuts(int w)
    {
        int low = Argb("Color.MeterLow", 0xFF34C759);
        int mid = Argb("Color.MeterMid", 0xFFFFD60A);
        int high = Argb("Color.MeterHigh", 0xFFFF453A);
        _trackColor = Argb("Color.MeterTrack", 0x1FFFFFFF);
        _tickColor = Argb("Color.MeterTick", 0x40FFFFFF);
        _peakColor = Argb("Color.MeterPeak", 0xFFFFFFFF);

        if (_lutBright.Length != w) { _lutBright = new int[w]; _lutDim = new int[w]; }

        for (int x = 0; x < w; x++)
        {
            double db = MinDb + (x / (double)Math.Max(1, w - 1)) * (0 - MinDb);
            int c = db <= KneeDb
                ? Lerp(low, mid, (db - MinDb) / (KneeDb - MinDb))
                : Lerp(mid, high, (db - KneeDb) / (0 - KneeDb));
            _lutBright[x] = c;
            _lutDim[x] = Scale(c, 0.45);
        }
    }

    private static int Argb(string key, uint fallback)
    {
        if (Application.Current?.TryFindResource(key) is Color c)
            return (c.A << 24) | (c.R << 16) | (c.G << 8) | c.B;
        return unchecked((int)fallback);
    }

    private static int Lerp(int a, int b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        int ar = (a >> 16) & 0xFF, ag = (a >> 8) & 0xFF, ab = a & 0xFF;
        int br = (b >> 16) & 0xFF, bg = (b >> 8) & 0xFF, bb = b & 0xFF;
        int r = (int)(ar + (br - ar) * t);
        int g = (int)(ag + (bg - ag) * t);
        int bl = (int)(ab + (bb - ab) * t);
        return unchecked((int)0xFF000000) | (r << 16) | (g << 8) | bl;
    }

    /// <summary>把颜色朝黑压暗，用于「峰值区」比「RMS 区」暗一档。</summary>
    private static int Scale(int c, double k)
    {
        int r = (int)(((c >> 16) & 0xFF) * k);
        int g = (int)(((c >> 8) & 0xFF) * k);
        int b = (int)((c & 0xFF) * k);
        return unchecked((int)0xFF000000) | (r << 16) | (g << 8) | b;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (_bmp is null || _buf.Length == 0) { Rebuild(); if (_bmp is null) return; }

        LevelSample s = SourceProvider?.Read() ?? LevelSample.Silence;
        DateTime now = DateTime.UtcNow;

        // 弹道：快起慢落。系数是按 60fps 调的；掉帧时表现会略慢，但不会错。
        const float attack = 0.55f, release = 0.10f;
        _lDisp += (s.LeftPeak - _lDisp) * (s.LeftPeak > _lDisp ? attack : release);
        _rDisp += (s.RightPeak - _rDisp) * (s.RightPeak > _rDisp ? attack : release);
        _lRms += (s.LeftRms - _lRms) * (s.LeftRms > _lRms ? attack : release);
        _rRms += (s.RightRms - _rRms) * (s.RightRms > _rRms ? attack : release);

        if (_lDisp >= _lHold) { _lHold = _lDisp; _lHoldAt = now; }
        else if (now - _lHoldAt > PeakHold) _lHold = _lDisp;
        if (_rDisp >= _rHold) { _rHold = _rDisp; _rHoldAt = now; }
        else if (now - _rHoldAt > PeakHold) _rHold = _rDisp;

        if (s.LeftPeak >= ClipThreshold) _lClipAt = now;
        if (s.RightPeak >= ClipThreshold) _rClipAt = now;
        bool lClip = now - _lClipAt < ClipHold;
        bool rClip = now - _rClipAt < ClipHold;

        Draw(lClip, rClip);

        _bmp.WritePixels(new Int32Rect(0, 0, _pw, _ph), _buf, _pw * 4, 0);
    }

    private void Draw(bool lClip, bool rClip)
    {
        int w = _pw, h = _ph;
        Array.Clear(_buf);

        // 两条条 + 中间 2px 间隙 + 底部 3px 刻度带。
        int gap = Math.Max(2, h / 12);
        int scaleBand = Math.Max(3, h / 8);
        int barH = Math.Max(2, (h - gap - scaleBand) / 2);
        int y0 = 0;
        int y1 = barH + gap;

        DrawBar(y0, barH, _lDisp, _lRms, _lHold, lClip, w);
        DrawBar(y1, barH, _rDisp, _rRms, _rHold, rClip, w);

        // 刻度线：只画竖线，dB 数字由 XAML 里的 TextBlock 负责（位图里画文字不划算）。
        int tickTop = y1 + barH + 1;
        int tickBottom = Math.Min(h, tickTop + scaleBand - 1);
        foreach (double db in Ticks)
        {
            int x = DbToX(db, w);
            if (x < 0 || x >= w) continue;
            for (int y = tickTop; y < tickBottom; y++) _buf[y * w + x] = _tickColor;
        }
    }

    private void DrawBar(int top, int height, float peak, float rms, float hold, bool clip, int w)
    {
        int bottom = top + height;
        int peakX = LinToX(peak, w);
        int rmsX = LinToX(rms, w);
        int holdX = LinToX(hold, w);

        for (int y = top; y < bottom; y++)
        {
            int row = y * w;
            // 底槽
            for (int x = 0; x < w; x++) _buf[row + x] = _trackColor;
            // 峰值段（暗）
            for (int x = 0; x < peakX; x++) _buf[row + x] = _lutDim[x];
            // RMS 段（亮）
            for (int x = 0; x < rmsX; x++) _buf[row + x] = _lutBright[x];
            // 峰值保持线（2px 宽，看得见）
            if (holdX > 0)
            {
                int hx = Math.Min(holdX, w - 1);
                _buf[row + hx] = _peakColor;
                if (hx > 0) _buf[row + hx - 1] = _peakColor;
            }
        }

        if (clip)
        {
            // 右端一小块红：削波指示，亮 1 秒。
            int cw = Math.Max(3, w / 60);
            for (int y = top; y < bottom; y++)
            {
                int row = y * w;
                for (int x = w - cw; x < w; x++) _buf[row + x] = unchecked((int)0xFFFF453A);
            }
        }
    }

    /// <summary>线性幅度 → x 像素。0 或负数直接返回 0，避免 log10(0) = -∞。</summary>
    private static int LinToX(float lin, int w)
    {
        if (lin <= 0f) return 0;
        double db = 20.0 * Math.Log10(lin);
        return DbToX(db, w);
    }

    private static int DbToX(double db, int w)
    {
        if (db <= MinDb) return 0;
        if (db >= 0) return w;
        return (int)Math.Round((db - MinDb) / (0 - MinDb) * (w - 1));
    }
}
