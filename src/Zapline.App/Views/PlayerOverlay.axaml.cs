using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Zapline.App.ViewModels;

namespace Zapline.App.Views;

/// <summary>
/// Overlays on the video host. The bottom chrome auto-hides 3 s after the last pointer move or zap in fullscreen;
/// in the preview it shows while the pointer is over the video. Status card and number badge are always live.
/// </summary>
public sealed partial class PlayerOverlay : UserControl
{
    private readonly DispatcherTimer _hide = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _fullscreen;
    private bool _pointerOver;

    public PlayerOverlay()
    {
        InitializeComponent();
        _hide.Tick += (_, _) =>
        {
            if (CastMenu.IsFlyoutOpen)
                return;
            _hide.Stop();
            ShowChrome(_pointerOver && !_fullscreen);
        };
        PointerEntered += (_, _) =>
        {
            _pointerOver = true;
            Poke();
        };
        PointerExited += (_, _) =>
        {
            _pointerOver = false;
            if (!_fullscreen && !CastMenu.IsFlyoutOpen)
            {
                ShowChrome(false);
            }
        };
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _hide.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    public bool IsChromeShown => Chrome.Opacity > 0;

    public void SetFullscreen(bool fullscreen)
    {
        _fullscreen = fullscreen;
        ChromeGrid.Margin = fullscreen ? new Thickness(48, 64, 48, 36) : new Thickness(16, 32, 16, 12);
        ChromeLogo.Width = ChromeLogo.Height = fullscreen ? 64 : 40;
        Poke();
    }

    /// <summary>Show the chrome now and restart the hide timer.</summary>
    public void Poke()
    {
        ShowChrome(true);
        _hide.Stop();
        _hide.Start();
    }

    /// <summary>How long the chrome (and the fullscreen pointer) stays up without a pointer move or zap.</summary>
    public TimeSpan HideDelay
    {
        get => _hide.Interval;
        set => _hide.Interval = value;
    }

    /// <summary>True while the pointer should be hidden: fullscreen with the chrome gone. The window applies it, so it holds wherever the pointer rests.</summary>
    public bool PointerHidden { get; private set; }

    public event Action? PointerHiddenChanged;

    private void ShowChrome(bool show)
    {
        Chrome.Opacity = show ? 1 : 0;
        Chrome.IsHitTestVisible = show;
        var hidden = !show && _fullscreen; // the pointer hides with the chrome in fullscreen only
        if (hidden != PointerHidden)
        {
            PointerHidden = hidden;
            PointerHiddenChanged?.Invoke();
        }
    }

    private void OnPrevious(object? sender, RoutedEventArgs e) => Zap(-1);

    private void OnNext(object? sender, RoutedEventArgs e) => Zap(+1);

    private void Zap(int delta)
    {
        if (DataContext is ShellViewModel { Live: { } live })
        {
            _ = live.ZapAsync(delta);
            Poke();
        }
    }
}
