using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Zapline.App.ViewModels;

namespace Zapline.App.Views;

/// <summary>The VOD player view's chrome (D6). Hides after 3 s without pointer movement while playing, like the live chrome.</summary>
public sealed partial class VodChrome : UserControl
{
    private readonly DispatcherTimer _hide = new() { Interval = TimeSpan.FromSeconds(3) };

    public VodChrome()
    {
        InitializeComponent();
        _hide.Tick += (_, _) => SetChromeVisible(false);
        SeekBar.AddHandler(PointerPressedEvent, (_, _) => Shell?.Player.BeginScrub(), RoutingStrategies.Tunnel, handledEventsToo: true);
        SeekBar.AddHandler(PointerReleasedEvent, (_, _) => Shell?.Player.EndScrub(), RoutingStrategies.Tunnel, handledEventsToo: true);
        SeekBar.AddHandler(PointerCaptureLostEvent, (_, _) => Shell?.Player.EndScrub(), RoutingStrategies.Tunnel, handledEventsToo: true);
        AudioList.SelectionChanged += (_, e) => Pick(e);
        SubtitleList.SelectionChanged += (_, e) => Pick(e);
    }

    private ShellViewModel? Shell => DataContext as ShellViewModel;

    public void Poke()
    {
        SetChromeVisible(true);
        _hide.Stop();
        if (Shell?.Player is { IsPaused: false, IsEnded: false })
        {
            _hide.Start();
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Poke();
    }

    private void SetChromeVisible(bool visible)
    {
        if (Shell?.Player is { IsPaused: true } or { IsEnded: true } || SeekBar.IsPointerOver || TracksButton.Flyout?.IsOpen == true || CastMenu.IsFlyoutOpen)
        {
            visible = true;
        }

        TopBar.Opacity = BottomBar.Opacity = visible ? 1 : 0;
        if (PointerHidden == visible)
        {
            PointerHidden = !visible;
            PointerHiddenChanged?.Invoke();
        }
    }

    /// <summary>The same 3 s delay as the live chrome.</summary>
    public TimeSpan HideDelay
    {
        get => _hide.Interval;
        set => _hide.Interval = value;
    }

    /// <summary>True while the pointer should be hidden (chrome faded out). The window applies it, so it holds wherever the pointer rests.</summary>
    public bool PointerHidden { get; private set; }

    public event Action? PointerHiddenChanged;

    private void Pick(SelectionChangedEventArgs e)
    {
        if (e.AddedItems.Count == 1 && e.AddedItems[0] is TrackOption option)
        {
            Shell?.Player.SelectTrackCommand.Execute(option);
            TracksButton.Flyout?.Hide();
        }
    }

    private async void OnBack(object? sender, RoutedEventArgs e)
    {
        if (Shell is { } shell)
        {
            await shell.CloseVodAsync();
        }
    }
}
