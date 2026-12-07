using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Zapline.App.Controls;

/// <summary>The Guide's time axis: a tick and an "HH:mm" label every 30 minutes, and a marker at now.</summary>
public sealed class GuideTimeRuler : Control
{
    public static readonly StyledProperty<DateTimeOffset> ViewStartProperty =
        AvaloniaProperty.Register<GuideTimeRuler, DateTimeOffset>(nameof(ViewStart));

    public static readonly StyledProperty<DateTimeOffset> NowProperty =
        AvaloniaProperty.Register<GuideTimeRuler, DateTimeOffset>(nameof(Now));

    public static readonly StyledProperty<double> VisibleMinutesProperty =
        AvaloniaProperty.Register<GuideTimeRuler, double>(nameof(VisibleMinutes), 180);

    public static readonly StyledProperty<TimeZoneInfo> ZoneProperty =
        AvaloniaProperty.Register<GuideTimeRuler, TimeZoneInfo>(nameof(Zone), TimeZoneInfo.Local);

    static GuideTimeRuler()
    {
        AffectsRender<GuideTimeRuler>(ViewStartProperty, NowProperty, VisibleMinutesProperty, ZoneProperty);
    }

    public DateTimeOffset ViewStart
    {
        get => GetValue(ViewStartProperty);
        set => SetValue(ViewStartProperty, value);
    }

    public DateTimeOffset Now
    {
        get => GetValue(NowProperty);
        set => SetValue(NowProperty, value);
    }

    public double VisibleMinutes
    {
        get => GetValue(VisibleMinutesProperty);
        set => SetValue(VisibleMinutesProperty, value);
    }

    public TimeZoneInfo Zone
    {
        get => GetValue(ZoneProperty);
        set => SetValue(ZoneProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        if (size.Width <= 0)
        {
            return;
        }

        var label = this.TryFindResource("TextSecondaryBrush", ActualThemeVariant, out var l) && l is IBrush b ? b : Brushes.Gray;
        var accent = this.TryFindResource("AccentBrush", ActualThemeVariant, out var a) && a is IBrush ab ? ab : Brushes.DodgerBlue;
        var tick = new Pen(label, 1);
        var perMinute = size.Width / VisibleMinutes;
        var step = TimeSpan.FromMinutes(30).Ticks;
        var first = new DateTimeOffset((ViewStart.UtcTicks + step - 1) / step * step, TimeSpan.Zero);
        for (var t = first; t < ViewStart.AddMinutes(VisibleMinutes); t = t.AddMinutes(30))
        {
            var x = (t - ViewStart).TotalMinutes * perMinute;
            context.DrawLine(tick, new Point(x, size.Height - 6), new Point(x, size.Height));
            var text = new FormattedText(TimeZoneInfo.ConvertTime(t, Zone).ToString("HH:mm", CultureInfo.InvariantCulture),
                CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Typeface.Default, 12, label);
            context.DrawText(text, new Point(x + 4, Math.Max(0, (size.Height - text.Height) / 2 - 2)));
        }

        var now = (Now - ViewStart).TotalMinutes * perMinute;
        if (now >= 0 && now <= size.Width)
        {
            context.DrawLine(new Pen(accent, 2), new Point(now, size.Height - 10), new Point(now, size.Height));
        }
    }
}
