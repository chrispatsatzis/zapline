using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Zapline.App.Stats;

namespace Zapline.App.Controls;

/// <summary>Minimal sparkline: a stroked polyline (plus a faint fill) over a <see cref="RingBuffer"/>. No charting library.</summary>
public sealed class Sparkline : Control
{
    public static readonly StyledProperty<RingBuffer?> ValuesProperty = AvaloniaProperty.Register<Sparkline, RingBuffer?>(nameof(Values));
    public static readonly StyledProperty<int> RevisionProperty = AvaloniaProperty.Register<Sparkline, int>(nameof(Revision));
    public static readonly StyledProperty<IBrush?> StrokeProperty = AvaloniaProperty.Register<Sparkline, IBrush?>(nameof(Stroke));

    private Pen? _pen;
    private IBrush? _fill;

    static Sparkline() => AffectsRender<Sparkline>(ValuesProperty, RevisionProperty, StrokeProperty);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == StrokeProperty)
        {
            _pen = null;
            _fill = null;
        }
    }

    public RingBuffer? Values
    {
        get => GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public int Revision
    {
        get => GetValue(RevisionProperty);
        set => SetValue(RevisionProperty, value);
    }

    public IBrush? Stroke
    {
        get => GetValue(StrokeProperty);
        set => SetValue(StrokeProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var values = Values;
        var size = Bounds.Size;
        if (values is null || values.Count < 2 || size.Width <= 0 || size.Height <= 0)
        {
            return;
        }

        var max = Math.Max(values.Max, 1e-6);
        var step = size.Width / (values.Capacity - 1);
        var x0 = size.Width - (values.Count - 1) * step; // newest sample at the right edge
        var line = new StreamGeometry();
        var fill = new StreamGeometry();
        using (var g = line.Open())
        using (var f = fill.Open())
        {
            f.BeginFigure(new Point(x0, size.Height), true);
            for (var i = 0; i < values.Count; i++)
            {
                var p = new Point(x0 + i * step, size.Height - 1 - values[i] / max * (size.Height - 2));
                if (i == 0)
                {
                    g.BeginFigure(p, false);
                }
                else
                {
                    g.LineTo(p);
                }

                f.LineTo(p);
            }

            f.LineTo(new Point(size.Width, size.Height));
            f.EndFigure(true);
            g.EndFigure(false);
        }

        if (_pen is null)
        {
            var stroke = Stroke ?? Brushes.White;
            _pen = new Pen(stroke, 1.5);
            _fill = new SolidColorBrush(stroke is ISolidColorBrush sc ? sc.Color : Colors.White, 0.18);
        }

        context.DrawGeometry(_fill, null, fill);
        context.DrawGeometry(null, _pen, line);
    }
}
