using System.Windows;
using System.Windows.Media;

namespace HomePodCast.App.Controls;

/// <summary>
/// 诊断面板里的 60 秒队列水位折线（ui-spec 2.6）。
///
/// 这个用 OnRender 就够了：它 1Hz 更新一次，一秒钟重录一次绘制指令表没有任何问题，
/// 完全不是电平表那种 60fps 的场景。Pen 与 Brush 都缓存并 Freeze，
/// 未 Freeze 的画刷每次渲染都要走一遍变更通知的注册/注销。
/// </summary>
public sealed class Sparkline : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty =
        DependencyProperty.Register(nameof(Values), typeof(IReadOnlyList<double>), typeof(Sparkline),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>最近 N 个采样，索引 0 是最老的。</summary>
    public IReadOnlyList<double>? Values
    {
        get => (IReadOnlyList<double>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public static readonly DependencyProperty TargetProperty =
        DependencyProperty.Register(nameof(Target), typeof(double), typeof(Sparkline),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>目标水位，画一条横向参考线。</summary>
    public double Target
    {
        get => (double)GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    private Pen? _linePen, _gridPen;
    private Brush? _fill;

    /// <summary>主题切换后调一次，把缓存的画笔丢掉重取。</summary>
    public void RefreshTheme()
    {
        _linePen = null; _gridPen = null; _fill = null;
        InvalidateVisual();
    }

    private static Color C(string key, uint fallback)
        => Application.Current?.TryFindResource(key) is Color c
            ? c
            : Color.FromArgb((byte)(fallback >> 24), (byte)(fallback >> 16), (byte)(fallback >> 8), (byte)fallback);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 2 || h <= 2) return;

        if (_linePen is null)
        {
            var line = new SolidColorBrush(C("Color.ChartLine", 0xFF4C8DFF)); line.Freeze();
            _linePen = new Pen(line, 1.5); _linePen.Freeze();
            var grid = new SolidColorBrush(C("Color.ChartGrid", 0x1FFFFFFF)); grid.Freeze();
            _gridPen = new Pen(grid, 1); _gridPen.Freeze();
            _fill = new SolidColorBrush(C("Color.ChartFill", 0x334C8DFF)); _fill.Freeze();
        }

        var values = Values;
        if (values is null || values.Count < 2)
        {
            dc.DrawLine(_gridPen, new Point(0, h / 2), new Point(w, h / 2));
            return;
        }

        // 纵轴范围：围绕目标值 ±25%，至少 40ms 宽，这样正常抖动能看出形状而不是一条直线。
        double target = Target > 0 ? Target : Average(values);
        double span = Math.Max(40, target * 0.25);
        double lo = target - span, hi = target + span;

        double Y(double v) => h - (Math.Clamp(v, lo, hi) - lo) / (hi - lo) * h;

        // 目标参考线
        dc.DrawLine(_gridPen, new Point(0, Y(target)), new Point(w, Y(target)));

        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            double dx = w / (values.Count - 1);
            g.BeginFigure(new Point(0, h), isFilled: true, isClosed: true);
            g.LineTo(new Point(0, Y(values[0])), isStroked: false, isSmoothJoin: false);
            for (int i = 1; i < values.Count; i++)
                g.LineTo(new Point(i * dx, Y(values[i])), isStroked: true, isSmoothJoin: false);
            g.LineTo(new Point(w, h), isStroked: false, isSmoothJoin: false);
        }
        geo.Freeze();
        dc.DrawGeometry(_fill, _linePen, geo);
    }

    private static double Average(IReadOnlyList<double> v)
    {
        double sum = 0;
        for (int i = 0; i < v.Count; i++) sum += v[i];
        return v.Count == 0 ? 0 : sum / v.Count;
    }
}
