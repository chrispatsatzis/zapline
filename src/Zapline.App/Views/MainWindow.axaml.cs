using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.Controls;
using Zapline.App.ViewModels;
using Zapline.Core.Profiles;
using Zapline.Player.Display;

namespace Zapline.App.Views;

public sealed partial class MainWindow : Window
{
    private ShellViewModel? _shell;
    private WindowState _stateBeforeFullscreen = WindowState.Normal;

    /// <summary>
    /// macOS: the window is fullscreen because the user asked for it (the green button, ⌃⌘F), not the player. The pages stay;
    /// the player can still go fullscreen inside it, and leaving the player's fullscreen comes back to the pages.
    /// </summary>
    private bool _userFullscreen;
    private Rect _lastVideoRect;
    private IInputElement? _focusBeforeSearch;
    private bool _placementApplied;
    private readonly DisplayRefreshTracker _refresh;
    private const uint WmDisplayChange = 0x007E;

    /// <summary>The last bounds seen while the window was in the Normal state: what a restore should come back to.</summary>
    private WindowPlacement? _normalBounds;

    public MainWindow()
    {
        InitializeComponent();
        _refresh = new DisplayRefreshTracker(DisplayRefresh.Query, hz => _shell?.Player.SetDisplayRefresh(hz));
        // Tunnel: the window sees shortcut keys before a focused button turns Space into a click (M1).
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);

        // Both fire inside a GL render pass; act after it (M1).
        Video.RenderContextReady += () =>
        {
            var recreated = MpvVideoView.RenderContextsCreated > 1;
            Dispatcher.UIThread.Post(() => _shell?.Player.OnVideoRenderContextReady(recreated));
        };
        Video.RenderContextFailed += _ => Dispatcher.UIThread.Post(() => _shell?.Player.OnVideoRenderContextFailed());

        LayoutUpdated += (_, _) => PlaceVideo();
        Overlay.PointerHiddenChanged += UpdatePointer;
        VodChrome.PointerHiddenChanged += UpdatePointer;
        // Any pointer activity anywhere in the window (menus and flyouts included) brings the pointer back.
        AddHandler(PointerMovedEvent, OnWindowPointerActivity, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnWindowPointerActivity, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, OnWindowPointerActivity, RoutingStrategies.Tunnel, handledEventsToo: true);
        PositionChanged += (_, _) =>
        {
            TrackNormalBounds();
            UpdateRefreshRate(); // the window may have moved to a monitor with another refresh rate
        };
        Resized += (_, _) => TrackNormalBounds();
        Opened += (_, _) =>
        {
            RestorePlacement(); // normally a no-op: the placement was applied before Show (see OnDataContextChanged)
            TrackNormalBounds();
            if (OperatingSystem.IsWindows())
            {
                Win32Properties.AddWndProcHookCallback(this, DisplayChangeHook); // a changed display mode (WM_DISPLAYCHANGE)
            }

            UpdateRefreshRate();
        };
        Closing += (_, _) => SavePlacement();
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_shell is not null)
        {
            _shell.Player.PropertyChanged -= OnPlayerPropertyChanged;
            _shell.PropertyChanged -= OnShellPropertyChanged;
        }

        _shell = DataContext as ShellViewModel;
        UpdatePlayingClass();
        if (_shell is not null)
        {
            _refresh.Invalidate(); // a new player: tell it the refresh rate again
            UpdateRefreshRate();
            _shell.Player.PropertyChanged += OnPlayerPropertyChanged;
            _shell.PropertyChanged += OnShellPropertyChanged;
            if (!IsVisible)
            {
                RestorePlacement(); // before Show, so the window never appears at the default spot and then jumps
            }
        }
    }

    /// <summary>Focus goes back to where it was when the search overlay closes (it is remembered when it opens).</summary>
    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ShellViewModel.IsSearchOpen) || _shell is null)
        {
            return;
        }

        if (_shell.IsSearchOpen)
        {
            _focusBeforeSearch = FocusManager?.GetFocusedElement(); // the overlay's own focus is posted: this is still the old one
            return;
        }

        var previous = _focusBeforeSearch;
        _focusBeforeSearch = null;
        Dispatcher.UIThread.Post(() =>
        {
            if (_shell?.IsSearchOpen == true || _shell?.Player.IsFullscreen == true)
            {
                return;
            }

            if (previous is Control { IsEffectivelyVisible: true, IsEffectivelyEnabled: true, Focusable: true } control && ReferenceEquals(TopLevel.GetTopLevel(control), this))
            {
                control.Focus();
            }
            else
            {
                this.FindDescendantOfType<LiveView>()?.FocusList();
            }
        }, DispatcherPriority.Background);
    }

    /// <summary>Asks Windows for the refresh rate of the monitor the window is on; the player hears only about changes.</summary>
    private void UpdateRefreshRate()
    {
        if (TryGetPlatformHandle() is { HandleDescriptor: "HWND" } handle)
        {
            _refresh.Update(handle.Handle);
        }
    }

    private IntPtr DisplayChangeHook(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmDisplayChange)
        {
            Dispatcher.UIThread.Post(UpdateRefreshRate, DispatcherPriority.Background);
        }

        return IntPtr.Zero;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != WindowStateProperty)
        {
            return;
        }

        var (oldState, newState) = change.GetOldAndNewValue<WindowState>();
        if (newState == WindowState.FullScreen && oldState is WindowState.Normal or WindowState.Maximized)
        {
            _stateBeforeFullscreen = oldState;
        }

        if (_shell is null)
        {
            return;
        }

        // Two-way: the window can leave or enter fullscreen without us (e.g. Windows shortcuts, the green button on macOS).
        if (newState != WindowState.FullScreen)
        {
            _userFullscreen = false;
            _shell.Player.IsFullscreen = false;
        }
        else if (!_shell.Player.IsFullscreen)
        {
            // Windows offers no fullscreen of its own, so a fullscreen window is the player's. On macOS every window has one,
            // and it means "this app, on the whole screen": keep the pages instead of a video-only screen.
            if (OperatingSystem.IsMacOS())
            {
                _userFullscreen = true;
            }
            else
            {
                _shell.Player.IsFullscreen = true;
            }
        }
    }

    /// <summary>
    /// Positions the one video host: whole window in fullscreen, the client area under the title bar in the VOD player
    /// view (D6), otherwise over the page's VideoSlot, otherwise hidden (onboarding). Writes only when something changed,
    /// so LayoutUpdated settles after one extra pass.
    /// </summary>
    private void PlaceVideo()
    {
        var fullscreen = _shell?.Player.IsFullscreen == true;
        var vodView = _shell?.Player.IsVodView == true;
        Rect target;
        bool visible;
        if (fullscreen)
        {
            target = new Rect(Root.Bounds.Size);
            visible = true;
        }
        else if (vodView)
        {
            // D6: the player view fills the client area under the title bar (the rail and page are hidden).
            var top = TitleBar.Bounds.Height;
            target = new Rect(0, top, Root.Bounds.Width, Math.Max(0, Root.Bounds.Height - top));
            visible = true;
        }
        else if (VideoSlot.Find(this) is { } slot && slot.TranslatePoint(default, Root) is { } origin)
        {
            // Never larger than the page surface: at small window sizes the 16:9 slot can run past it, and the video
            // would paint over the title bar or rail.
            var page = new Rect(PageSurface.TranslatePoint(default, Root) ?? default, PageSurface.Bounds.Size);
            target = new Rect(origin, slot.Bounds.Size).Intersect(page);
            visible = target.Width > 0 && target.Height > 0;
        }
        else if (App.Spike is not null)
        {
            target = new Rect(Page.TranslatePoint(default, Root) ?? default, Page.Bounds.Size);
            visible = true;
        }
        else
        {
            target = default;
            visible = false;
        }

        if (VideoFrame.IsVisible != visible)
        {
            VideoFrame.IsVisible = visible;
        }

        var chromeMargin = new Thickness(0, vodView && !fullscreen ? TitleBar.Bounds.Height : 0, 0, 0);
        if (VodChrome.Margin != chromeMargin)
        {
            VodChrome.Margin = chromeMargin; // the VOD chrome covers exactly the video
        }

        if (!visible || target == _lastVideoRect)
        {
            return;
        }

        _lastVideoRect = target;
        VideoFrame.Margin = new Thickness(target.X, target.Y, 0, 0);
        VideoFrame.Width = target.Width;
        VideoFrame.Height = target.Height;
        VideoFrame.CornerRadius = fullscreen || vodView ? default : new CornerRadius(8);
    }

    /// <summary>
    /// The "playing" class (a stream is loaded, live or VOD) switches the infinite UI animations off: they would put every
    /// composed video frame behind the next animation tick.
    /// </summary>
    private void UpdatePlayingClass() => Classes.Set("playing", _shell?.Player.HasStream == true);

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_shell is null)
        {
            return;
        }

        if (e.PropertyName == nameof(PlayerViewModel.HasStream))
        {
            UpdatePlayingClass();
            return;
        }

        if (e.PropertyName == nameof(PlayerViewModel.IsVodView))
        {
            ApplyPageVisibility();
            VodChrome.Poke();
            UpdatePointer();
            _lastVideoRect = default;
            PlaceVideo();
            if (!_shell.Player.IsVodView)
            {
                // D6: Esc steps back to the details; the keyboard goes back to the list (review I3).
                Dispatcher.UIThread.Post(() =>
                {
                    this.FindDescendantOfType<MoviesView>()?.FocusListIfLost();
                    this.FindDescendantOfType<SeriesView>()?.FocusListIfLost();
                }, DispatcherPriority.Background);
            }

            return;
        }

        if (e.PropertyName != nameof(PlayerViewModel.IsFullscreen))
        {
            return;
        }

        var fullscreen = _shell.Player.IsFullscreen;
        TitleBar.IsVisible = !fullscreen;
        ApplyPageVisibility();
        Overlay.SetFullscreen(fullscreen);
        UpdatePointer();
        if (fullscreen)
        {
            if (WindowState != WindowState.FullScreen)
            {
                WindowState = WindowState.FullScreen;
            }

            VideoHost.Focus();
        }
        else
        {
            if (WindowState == WindowState.FullScreen && !_userFullscreen)
            {
                WindowState = _stateBeforeFullscreen;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (_shell?.IsSearchOpen == true)
                {
                    return; // Ctrl+F from fullscreen: the search box owns the focus
                }

                this.FindDescendantOfType<LiveView>()?.FocusList();
            }, DispatcherPriority.Background);
        }

        _lastVideoRect = default;
        PlaceVideo();
    }

    /// <summary>The rail and page hide in fullscreen and in the VOD player view (D6).</summary>
    private void ApplyPageVisibility()
    {
        var show = _shell?.Player is not { IsFullscreen: true } and not { IsVodView: true };
        PageSurface.IsVisible = show;
        RailHost.IsVisible = show;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_shell is null)
        {
            return;
        }

        var player = _shell.Player;
        var live = _shell.Live;
        var typing = FocusManager?.GetFocusedElement() is TextBox;

        if (e.Key == Key.S && Shortcut.IsCommand(e.KeyModifiers, KeyModifiers.Shift))
        {
            player.Stats.ToggleCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // Ctrl+1…Ctrl+7 (⌘ on macOS): the rail pages in order. Not while typing or in the VOD view.
        if (Shortcut.IsCommand(e.KeyModifiers) && !typing && _shell.ShowNavigation && !player.IsVodView
            && e.Key is >= Key.D1 and <= Key.D7)
        {
            System.Windows.Input.ICommand? command = e.Key switch
            {
                Key.D1 => _shell.ShowLiveCommand,
                Key.D2 => _shell.ShowGuideCommand,
                Key.D3 => _shell.ShowMoviesCommand,
                Key.D4 => _shell.ShowSeriesCommand,
                Key.D5 => _shell.ShowFavoritesCommand,
                Key.D6 => _shell.OpenSearchCommand,
                Key.D7 => _shell.ShowSettingsCommand,
                _ => null,
            };
            if (command?.CanExecute(null) == true)
            {
                if (player.IsFullscreen)
                {
                    player.IsFullscreen = false; // a library page would otherwise sit hidden behind an empty fullscreen
                }

                command.Execute(null);
            }

            e.Handled = true;
            return;
        }

        if (e.Key == Key.F && Shortcut.IsCommand(e.KeyModifiers))
        {
            // D8: search opens over any page with navigation (and leaves fullscreen first, inside the command).
            if (_shell.IsSearchOpen)
            {
                SearchLayer.FocusBox(); // already open: bring the keyboard back to the box
            }
            else
            {
                _shell.OpenSearchCommand.Execute(null);
            }

            e.Handled = true;
            return;
        }

        if (_shell.IsSearchOpen)
        {
            if (e.Key == Key.Escape)
            {
                _shell.CloseSearch(); // also after Tab moved the focus out of the box
                e.Handled = true;
            }

            return; // the overlay owns the keyboard
        }

        // Spec §5.7 focus rule: single-key shortcuts never fire while typing; other modified keys are left alone.
        if (typing || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift))
        {
            return;
        }

        if (_shell?.Player is { IsVodView: true } vod)
        {
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            var handled = true;
            switch (e.Key)
            {
                case Key.Left: vod.SeekBy(shift ? -PlayerViewModel.LargeSeek : -PlayerViewModel.SmallSeek); break;
                case Key.Right: vod.SeekBy(shift ? PlayerViewModel.LargeSeek : PlayerViewModel.SmallSeek); break;
                case Key.Home: vod.SeekTo(0); break;
                case Key.Space when !ActivatesOnKey(e.Source): vod.TogglePauseCommand.Execute(null); break;
                case Key.L: vod.NextAudioTrack(); break;
                case Key.V: vod.NextSubtitleTrack(); break;
                case Key.M: vod.ToggleMute(); break;
                case Key.OemPlus or Key.Add: vod.VolumeUp(); break;
                case Key.OemMinus or Key.Subtract: vod.VolumeDown(); break;
                case Key.F: vod.IsFullscreen = !vod.IsFullscreen; break;
                case Key.I: vod.Stats.ToggleCommand.Execute(null); break; // same as live: stats
                case Key.Escape or Key.Back:
                    if (vod.IsFullscreen)
                    {
                        vod.IsFullscreen = false;
                    }
                    else
                    {
                        _ = _shell.CloseVodAsync();
                    }

                    break;
                case Key.Up or Key.Down or Key.PageUp or Key.PageDown:
                    break; // never zap from the player view
                case Key.Enter when !ActivatesOnKey(e.Source):
                    break; // never start a live channel from the player view
                case Key.S:
                    break; // the live favorite star is not this title's
                default:
                    handled = (e.Key is >= Key.D0 and <= Key.D9) || (e.Key is >= Key.NumPad0 and <= Key.NumPad9); // no number entry
                    break;
            }

            if (handled)
            {
                VodChrome.Poke();
                e.Handled = true;
                return;
            }
        }

        var digit = e.Key switch
        {
            >= Key.D0 and <= Key.D9 when e.KeyModifiers == KeyModifiers.None => e.Key - Key.D0,
            >= Key.NumPad0 and <= Key.NumPad9 => e.Key - Key.NumPad0,
            _ => -1,
        };
        if (digit >= 0 && live is not null)
        {
            live.NumberEntry.Append(digit);
            e.Handled = true;
            return;
        }

        // A focused button, check box, combo box or menu item activates on Enter/Space itself: don't steal those
        // (number entry's Enter still commits).
        if (e.Key is Key.Enter or Key.Space && ActivatesOnKey(FocusManager?.GetFocusedElement())
            && !(e.Key == Key.Enter && live?.NumberEntry.IsActive == true))
        {
            return;
        }

        switch (e.Key)
        {
            case Key.I when FocusManager?.GetFocusedElement() is Visual focused
                            && (ReferenceEquals(focused, VideoHost) || VideoHost.IsVisualAncestorOf(focused)):
                player.Stats.ToggleCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.M:
                player.ToggleMuteCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.OemPlus or Key.Add:
                player.VolumeUpCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.OemMinus or Key.Subtract:
                player.VolumeDownCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.OemQuestion or Key.Divide when live is not null && !player.IsFullscreen && e.KeyModifiers == KeyModifiers.None:
                this.FindDescendantOfType<LiveView>()?.FocusFilter(); // "/" is the Live filter's shortcut (it was Ctrl+F in M2)
                e.Handled = true;
                break;
            case Key.A when player.HasStream:
                player.CycleAspectCommand.Execute(null);
                Overlay.Poke();
                e.Handled = true;
                break;
            case Key.R when player.HasStream:
                player.ToggleFilmModeCommand.Execute(null);
                Overlay.Poke();
                e.Handled = true;
                break;
            case Key.F when player.HasStream:
                player.ToggleFullscreenCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Escape when live?.NumberEntry.IsActive == true:
                live.NumberEntry.Cancel();
                e.Handled = true;
                break;
            case Key.Escape when player.IsFullscreen:
                // Only consumed in fullscreen, so flyouts and ComboBoxes still get Esc otherwise (M1).
                player.ExitFullscreenCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Space when player.HasStream:
                player.TogglePauseCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Enter when live?.NumberEntry.IsActive == true:
                live.NumberEntry.CommitNow();
                e.Handled = true;
                break;
            case Key.Enter when live is not null && !player.IsFullscreen:
                _ = live.PlaySelectedFullscreenCommand.ExecuteAsync(null);
                e.Handled = true;
                break;
            case Key.Up or Key.PageUp when player.IsFullscreen && live is not null:
                _ = live.ZapAsync(-1);
                Overlay.Poke();
                e.Handled = true;
                break;
            case Key.Down or Key.PageDown when player.IsFullscreen && live is not null:
                _ = live.ZapAsync(+1);
                Overlay.Poke();
                e.Handled = true;
                break;
            case Key.Back when live is not null:
                _ = live.LastChannelAsync();
                e.Handled = true;
                break;
            case Key.S when live is not null:
                _ = player.IsFullscreen ? live.ToggleDetailFavoriteCommand.ExecuteAsync(null) : live.ToggleFavoriteCommand.ExecuteAsync(null);
                e.Handled = true;
                break;
        }
    }

    /// <summary>Controls that perform their action on Enter and/or Space (Button covers ToggleButton, CheckBox, RadioButton).</summary>
    internal static bool ActivatesOnKey(object? focused) => focused is Button or ComboBox or MenuItem or ToggleSwitch;

    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && e.Source is not Button)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnVideoPointerPressed(object? sender, PointerPressedEventArgs e) => VideoHost.Focus();

    /// <summary>The wheel over the video (never over lists) steps the volume.</summary>
    private void OnVideoWheel(object? sender, PointerWheelEventArgs e)
    {
        if (_shell is null || e.Delta.Y == 0)
        {
            return;
        }

        if (e.Delta.Y > 0)
        {
            _shell.Player.VolumeUpCommand.Execute(null);
        }
        else
        {
            _shell.Player.VolumeDownCommand.Execute(null);
        }

        Overlay.Poke();
        e.Handled = true;
    }

    private static readonly Cursor NoCursor = new(StandardCursorType.None);
    private bool _pointerHidden;

    /// <summary>
    /// Hides the pointer at the window, so it is hidden wherever it rests (the video host, the video and the VOD chrome's
    /// empty middle are not under the overlay). Cursor inherits, so the element under the pointer follows the window at once.
    /// </summary>
    private void UpdatePointer()
    {
        var hidden = _shell?.Player.IsVodView == true ? VodChrome.PointerHidden : Overlay.PointerHidden;
        if (hidden == _pointerHidden)
        {
            return;
        }

        _pointerHidden = hidden;
        Cursor = hidden ? NoCursor : null;
    }

    private void OnWindowPointerActivity(object? sender, RoutedEventArgs e)
    {
        if (!_pointerHidden)
        {
            return;
        }

        Overlay.Poke();
        if (_shell?.Player.IsVodView == true)
        {
            VodChrome.Poke();
        }

        UpdatePointer();
    }

    private void OnVideoPointerMoved(object? sender, PointerEventArgs e)
    {
        Overlay.Poke();
        if (_shell?.Player.IsVodView == true)
        {
            VodChrome.Poke(); // the chrome's empty middle passes the pointer through to the video
        }
    }

    private void OnVideoDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Button || _shell is null)
        {
            return; // double-clicking an overlay button (e.g. Retry twice) must not toggle fullscreen (M1)
        }

        if (!_shell.Player.IsFullscreen && _shell.Live is { } live && !_shell.Player.HasStream)
        {
            _ = live.PlaySelectedFullscreenCommand.ExecuteAsync(null);
            return;
        }

        _shell.Player.ToggleFullscreenCommand.Execute(null);
    }

    private void TrackNormalBounds()
    {
        if (WindowState == WindowState.Normal && IsVisible)
        {
            _normalBounds = new WindowPlacement(Position.X, Position.Y, ClientSize.Width, ClientSize.Height, false);
        }
    }

    private void RestorePlacement()
    {
        if (_placementApplied || _shell?.SavedWindow is not { } saved)
        {
            return; // first run, or already applied
        }

        var screens = Screens.All.Select(s => (s.WorkingArea, s.Scaling)).ToList();
        if (PlacementMath.Clamp(saved, screens) is not { } p)
        {
            return;
        }

        _placementApplied = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = new PixelPoint(p.X, p.Y);
        Width = p.Width;
        Height = p.Height;
        _normalBounds = p with { Maximized = false };
        if (p.Maximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void SavePlacement()
    {
        if (_shell is null)
        {
            return;
        }

        TrackNormalBounds();
        if (PlacementMath.ToSave(WindowState, _stateBeforeFullscreen, _normalBounds) is { } placement)
        {
            _shell.SaveWindow(placement);
        }
    }
}

/// <summary>Pure placement rules, kept apart from the window so they can be tested.</summary>
internal static class PlacementMath
{
    /// <summary>What to persist: nothing while minimized; otherwise the last Normal bounds plus whether it was maximized.</summary>
    public static WindowPlacement? ToSave(WindowState state, WindowState beforeFullscreen, WindowPlacement? normal)
    {
        if (state == WindowState.Minimized || normal is null)
        {
            return null;
        }

        var maximized = state == WindowState.Maximized || (state == WindowState.FullScreen && beforeFullscreen == WindowState.Maximized);
        return normal with { Maximized = maximized };
    }

    /// <summary>
    /// Fits the saved placement into the working area of the screen it overlaps most (the primary one, the first,
    /// when it overlaps none). Sizes are in DIPs, positions in pixels.
    /// </summary>
    public static WindowPlacement? Clamp(WindowPlacement saved, IReadOnlyList<(PixelRect WorkingArea, double Scaling)> screens)
    {
        if (screens.Count == 0 || saved.Width <= 0 || saved.Height <= 0)
        {
            return null;
        }

        var scale0 = screens[0].Scaling;
        var rect = new PixelRect(saved.X, saved.Y, (int)(saved.Width * scale0), (int)(saved.Height * scale0));
        var best = screens[0];
        var bestArea = -1;
        foreach (var screen in screens)
        {
            var inter = screen.WorkingArea.Intersect(rect);
            var area = inter.Width * inter.Height;
            if (area > bestArea)
            {
                best = screen;
                bestArea = area;
            }
        }

        var (wa, scaling) = best;
        var wPx = Math.Min((int)Math.Round(saved.Width * scaling), wa.Width);
        var hPx = Math.Min((int)Math.Round(saved.Height * scaling), wa.Height);
        var x = Math.Clamp(saved.X, wa.X, wa.Right - wPx);
        var y = Math.Clamp(saved.Y, wa.Y, wa.Bottom - hPx);
        return new WindowPlacement(x, y, wPx / scaling, hPx / scaling, saved.Maximized);
    }
}
