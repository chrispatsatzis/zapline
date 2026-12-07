using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.Services;

namespace Zapline.App.Controls;

public enum PosterSize
{
    Thumb,
    Poster,
    Backdrop,
}

/// <summary>
/// A poster or backdrop: the monogram tile shows at once (not for backdrops), the image fades in over it when the cache for
/// <see cref="Size"/> delivers. A container recycle changes <see cref="Url"/>, which cancels the previous request (spec §4.8).
/// </summary>
public sealed class PosterImage : Border
{
    public static readonly StyledProperty<string?> UrlProperty = AvaloniaProperty.Register<PosterImage, string?>(nameof(Url));
    public static readonly StyledProperty<string?> TitleProperty = AvaloniaProperty.Register<PosterImage, string?>(nameof(Title));
    public static readonly StyledProperty<PosterSize> SizeProperty = AvaloniaProperty.Register<PosterImage, PosterSize>(nameof(Size));

    private static readonly Dictionary<Color, IBrush> Tiles = [];
    private readonly TextBlock _initials = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = Brushes.White,
        FontWeight = FontWeight.SemiBold,
    };

    private readonly Image _image = new() { Stretch = Stretch.UniformToFill, Opacity = 0 };
    private CancellationTokenSource? _cts;
    private bool _queued;

    public PosterImage()
    {
        ClipToBounds = true;
        CornerRadius = new CornerRadius(6);
        _image.Transitions = [new Avalonia.Animation.DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(180) }];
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

    public PosterSize Size
    {
        get => GetValue(SizeProperty);
        set => SetValue(SizeProperty, value);
    }

    internal string? InitialsText => _initials.Text;

    internal bool HasImage => _image.Source is not null;

    internal bool IsMonogramVisible => _initials.IsVisible && Background is not null;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == UrlProperty || change.Property == TitleProperty || change.Property == SizeProperty)
        {
            Queue();
        }
        else if (change.Property == BoundsProperty)
        {
            _initials.FontSize = Math.Max(11, Math.Min(Bounds.Width, Bounds.Height) * 0.3);
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Queue();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _cts?.Cancel();
    }

    private void Queue()
    {
        if (_queued)
        {
            return;
        }

        _queued = true;
        Dispatcher.UIThread.Post(Refresh, DispatcherPriority.Background); // a recycle sets Title then Url: one refresh
    }

    private async void Refresh()
    {
        _queued = false;
        _cts?.Cancel();
        _cts = null;
        _image.Source = null;
        _image.Opacity = 0;
        var backdrop = Size == PosterSize.Backdrop;
        if (backdrop)
        {
            Background = null;
            _initials.IsVisible = false;
        }
        else
        {
            var (initials, color) = Monogram.For(Title);
            _initials.Text = initials;
            _initials.IsVisible = true;
            if (!Tiles.TryGetValue(color, out var tile))
            {
                Tiles[color] = tile = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                    GradientStops = { new GradientStop(color, 0), new GradientStop(Color.FromArgb(255, (byte)(color.R / 2), (byte)(color.G / 2), (byte)(color.B / 2)), 1) },
                };
            }

            Background = tile;
        }

        var cache = Size switch
        {
            PosterSize.Poster => ImageCaches.Posters,
            PosterSize.Backdrop => ImageCaches.Backdrops,
            _ => ImageCaches.Thumbs,
        };
        if (string.IsNullOrWhiteSpace(Url) || cache is null || !this.IsAttachedToVisualTree())
        {
            return;
        }

        var cts = _cts = new CancellationTokenSource();
        Bitmap? bitmap;
        try
        {
            bitmap = await cache.GetAsync(Url, cts.Token);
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
        _initials.IsVisible = false;
    }
}
