using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.Services;

namespace Zapline.App.Controls;

/// <summary>
/// Logo tile: the monogram shows at once, the logo fades in over it when <see cref="LogoCache"/> delivers. A container
/// recycle changes <see cref="Url"/>, which cancels the previous request (spec §4.8).
/// </summary>
public sealed class ChannelLogo : Border
{
    public static readonly StyledProperty<string?> UrlProperty = AvaloniaProperty.Register<ChannelLogo, string?>(nameof(Url));
    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<ChannelLogo, string?>(nameof(Title));

    private readonly TextBlock _initials = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = Brushes.White,
        FontWeight = FontWeight.SemiBold,
    };

    private readonly Image _image = new() { Stretch = Stretch.Uniform, Opacity = 0 };
    private static readonly Dictionary<Color, SolidColorBrush> TileBrushes = [];
    private static readonly SolidColorBrush FallbackPlate = new(Color.Parse("#1A1D24"));
    private CancellationTokenSource? _cts;
    private bool _refreshQueued;

    public ChannelLogo()
    {
        ClipToBounds = true;
        CornerRadius = new CornerRadius(6);
        _image.Transitions = [new Avalonia.Animation.DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(150) }];
        _image.Margin = new Thickness(3);
        Child = new Grid { Children = { _initials, _image } };
    }

    public string? Url
    {
        get => GetValue(UrlProperty);
        set => SetValue(UrlProperty, value);
    }

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TitleProperty || change.Property == UrlProperty)
        {
            QueueRefresh(); // a recycle sets Title then Url: coalesce into one refresh for the final values
        }
        else if (change.Property == BoundsProperty)
        {
            _initials.FontSize = Math.Max(10, Bounds.Height * 0.36);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _cts?.Cancel();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_refreshQueued)
        {
            return;
        }

        _refreshQueued = true;
        Dispatcher.UIThread.Post(Refresh, DispatcherPriority.Background);
    }

    private async void Refresh()
    {
        _refreshQueued = false;
        _cts?.Cancel();
        _cts = null;
        var (initials, color) = Monogram.For(Title);
        _initials.Text = initials;
        if (!TileBrushes.TryGetValue(color, out var tile))
        {
            TileBrushes[color] = tile = new SolidColorBrush(color);
        }

        Background = tile;
        _initials.IsVisible = true;
        _image.Source = null;
        _image.Opacity = 0;

        var url = Url;
        if (string.IsNullOrWhiteSpace(url) || LogoCache.Shared is not { } cache || !this.IsAttachedToVisualTree())
        {
            return;
        }

        var cts = _cts = new CancellationTokenSource();
        Bitmap? bitmap;
        try
        {
            bitmap = await cache.GetAsync(url, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (bitmap is null || cts.IsCancellationRequested)
        {
            return;
        }

        _image.Source = bitmap;
        _image.Opacity = 1;
        _initials.IsVisible = false; // a transparent logo would otherwise show the monogram through it
        // Neutral plate behind transparent logos.
        Background = this.TryFindResource("SurfaceRaisedBrush", ActualThemeVariant, out var plate) && plate is IBrush brush ? brush : FallbackPlate;
    }
}
