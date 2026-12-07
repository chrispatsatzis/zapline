using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Zapline.Core.Models;

namespace Zapline.App.Controls;

public sealed class ProgrammePressedEventArgs(RoutedEvent routedEvent, ProgrammeInfo? programme, int clickCount) : RoutedEventArgs(routedEvent)
{
    public ProgrammeInfo? Programme { get; } = programme;

    public int ClickCount { get; } = clickCount;
}

/// <summary>
/// One Guide row's programmes in the visible window (spec §6.4), drawn directly: no child controls per programme, so a
/// row costs one control however many programmes it has. Past programmes are dimmed, the one on now is raised, the
/// selected one is outlined, and the now line crosses the row.
/// </summary>
public sealed class GuideRowStrip : Control
{
    public static readonly StyledProperty<IReadOnlyList<ProgrammeInfo>?> ProgrammesProperty =
        AvaloniaProperty.Register<GuideRowStrip, IReadOnlyList<ProgrammeInfo>?>(nameof(Programmes));

    public static readonly StyledProperty<DateTimeOffset> ViewStartProperty =
        AvaloniaProperty.Register<GuideRowStrip, DateTimeOffset>(nameof(ViewStart));

    public static readonly StyledProperty<DateTimeOffset> NowProperty =
        AvaloniaProperty.Register<GuideRowStrip, DateTimeOffset>(nameof(Now));

    public static readonly StyledProperty<ProgrammeInfo?> SelectionProperty =
        AvaloniaProperty.Register<GuideRowStrip, ProgrammeInfo?>(nameof(Selection));

    public static readonly StyledProperty<bool> IsSelectedRowProperty =
        AvaloniaProperty.Register<GuideRowStrip, bool>(nameof(IsSelectedRow));

    public static readonly StyledProperty<double> VisibleMinutesProperty =
        AvaloniaProperty.Register<GuideRowStrip, double>(nameof(VisibleMinutes), 180);

    public static readonly RoutedEvent<ProgrammePressedEventArgs> ProgrammePressedEvent =
        RoutedEvent.Register<GuideRowStrip, ProgrammePressedEventArgs>(nameof(ProgrammePressed), RoutingStrategies.Bubble);

    private static readonly Typeface TitleFace = new(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);
    private IBrush _block = Brushes.DimGray;
    private IBrush _blockNow = Brushes.Gray;
    private IBrush _text = Brushes.White;
    private IBrush _muted = Brushes.Gray;
    private IPen _selected = new Pen(Brushes.DodgerBlue, 2);
    private IPen _nowLine = new Pen(Brushes.DodgerBlue, 2);

    static GuideRowStrip()
    {
        AffectsRender<GuideRowStrip>(ProgrammesProperty, ViewStartProperty, NowProperty, SelectionProperty, IsSelectedRowProperty,
            VisibleMinutesProperty);
    }

    public IReadOnlyList<ProgrammeInfo>? Programmes
    {
        get => GetValue(ProgrammesProperty);
        set => SetValue(ProgrammesProperty, value);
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

    public ProgrammeInfo? Selection
    {
        get => GetValue(SelectionProperty);
        set => SetValue(SelectionProperty, value);
    }

    public bool IsSelectedRow
    {
        get => GetValue(IsSelectedRowProperty);
        set => SetValue(IsSelectedRowProperty, value);
    }

    public double VisibleMinutes
    {
        get => GetValue(VisibleMinutesProperty);
        set => SetValue(VisibleMinutesProperty, value);
    }

    public event EventHandler<ProgrammePressedEventArgs>? ProgrammePressed
    {
        add => AddHandler(ProgrammePressedEvent, value);
        remove => RemoveHandler(ProgrammePressedEvent, value);
    }

    /// <summary>Each visible programme's box (4 px vertical inset, 1 px gap between neighbours), clipped to the view.</summary>
    internal static IEnumerable<(ProgrammeInfo Programme, Rect Box)> Layout(IReadOnlyList<ProgrammeInfo> programmes, DateTimeOffset viewStart,
        double visibleMinutes, Size size)
    {
        var perMinute = size.Width / visibleMinutes;
        var viewEnd = viewStart.AddMinutes(visibleMinutes);
        foreach (var p in programmes)
        {
            if (p.End <= viewStart || p.Start >= viewEnd)
            {
                continue;
            }

            var x0 = Math.Max(0, (p.Start - viewStart).TotalMinutes * perMinute);
            var x1 = Math.Min(size.Width, (p.End - viewStart).TotalMinutes * perMinute);
            if (x1 - x0 >= 3)
            {
                yield return (p, new Rect(x0 + 1, 4, x1 - x0 - 2, Math.Max(0, size.Height - 8)));
            }
        }
    }

    internal static ProgrammeInfo? HitTest(IReadOnlyList<ProgrammeInfo> programmes, DateTimeOffset viewStart, double visibleMinutes, Size size,
        Point point)
    {
        foreach (var (programme, box) in Layout(programmes, viewStart, visibleMinutes, size))
        {
            if (box.Contains(point))
            {
                return programme;
            }
        }

        return null;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _block = Brush("SurfaceRaisedBrush", _block);
        _blockNow = Brush("AccentSubtleBrush", _blockNow);
        _text = Brush("TextPrimaryBrush", _text);
        _muted = Brush("TextLabelBrush", _muted);
        var accent = Brush("AccentBrush", Brushes.DodgerBlue);
        _selected = new Pen(accent, 2);
        _nowLine = new Pen(accent, 2);
    }

    private IBrush Brush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush : fallback;

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        context.FillRectangle(Brushes.Transparent, new Rect(size)); // hit-testable everywhere, even before the programmes arrive
        if (Programmes is not { } programmes || size.Width <= 0)
        {
            return; // not fetched yet: the row shows only its channel cell
        }

        if (programmes.Count == 0)
        {
            var box = new Rect(1, 4, Math.Max(0, size.Width - 2), Math.Max(0, size.Height - 8));
            context.DrawRectangle(_block, null, new RoundedRect(box, 4));
            DrawText(context, "No programme information", box, _muted, FontWeight.Normal);
        }

        foreach (var (p, box) in Layout(programmes, ViewStart, VisibleMinutes, size))
        {
            using (context.PushOpacity(p.End <= Now ? 0.5 : 1))
            {
                var selected = IsSelectedRow && Selection is { } s && s.Start == p.Start;
                context.DrawRectangle(p.IsOn(Now) ? _blockNow : _block, selected ? _selected : null, new RoundedRect(box, 4));
                if (box.Width >= 28)
                {
                    DrawText(context, p.Title, box, _text, FontWeight.SemiBold);
                }
            }
        }

        var x = (Now - ViewStart).TotalMinutes * size.Width / VisibleMinutes;
        if (x >= 0 && x <= size.Width)
        {
            context.DrawLine(_nowLine, new Point(x, 0), new Point(x, size.Height));
        }
    }

    private static void DrawText(DrawingContext context, string text, Rect box, IBrush brush, FontWeight weight)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            weight == FontWeight.SemiBold ? TitleFace : Typeface.Default, 13, brush)
        {
            MaxTextWidth = Math.Max(1, box.Width - 16),
            MaxLineCount = 2,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        using (context.PushClip(box))
        {
            context.DrawText(formatted, new Point(box.X + 8, box.Y + Math.Max(4, (box.Height - formatted.Height) / 2)));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var programme = Programmes is { } list ? HitTest(list, ViewStart, VisibleMinutes, Bounds.Size, e.GetPosition(this)) : null;
        RaiseEvent(new ProgrammePressedEventArgs(ProgrammePressedEvent, programme, e.ClickCount));
    }
}
