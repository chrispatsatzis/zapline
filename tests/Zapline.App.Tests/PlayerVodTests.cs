using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.Stats;
using Zapline.App.ViewModels;
using Zapline.App.Views;
using Zapline.Player;

namespace Zapline.App.Tests;

public sealed class PlayerVodTests
{
    private static async Task<(MainWindow Window, TestLibrary Lib)> Open()
    {
        var lib = await TestLibrary.CreateAsync();
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, lib);
    }

    private static T Find<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    [AvaloniaFact]
    public async Task PlayerView_FillsTheWindowUnderTheTitleBar_WithoutReparenting()
    {
        var (window, lib) = await Open();
        using var _ = lib;
        var host = Find<Grid>(window, "VideoHost");
        var parent = host.GetVisualParent();

        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        Dispatcher.UIThread.RunJobs();

        Assert.Same(parent, host.GetVisualParent());
        Assert.False(Find<Panel>(window, "RailHost").IsVisible);
        Assert.True(Find<Border>(window, "TitleBar").IsVisible);
        var frame = Find<Border>(window, "VideoFrame");
        Assert.Equal(Find<Border>(window, "TitleBar").Bounds.Height, frame.Margin.Top, 1);
        Assert.Equal(window.Bounds.Width, frame.Bounds.Width, 1);
        Assert.True(Find<VodChrome>(window, "VodChrome").IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Keys_Seek_Pause_Tracks_AndNeverZap()
    {
        var (window, lib) = await Open();
        using var _ = lib;
        var live = lib.Shell.Live!;
        await live.Channels!.EnsurePageAsync(3);
        live.SelectedChannel = live.Channels[3];
        await TestCatalog.Until(() => lib.Player.Loads.Count == 1); // a live channel is selected and playing
        var channelKey = live.Channels[3].Key;
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        await lib.Player.RaiseTracksAsync(
            new MediaTrack(1, TrackKind.Audio, "eng", null, "aac", 2, true, true, false),
            new MediaTrack(2, TrackKind.Audio, "ger", null, "aac", 2, false, false, false),
            new MediaTrack(1, TrackKind.Subtitle, "eng", null, "subrip", null, false, false, false));
        await TestCatalog.Until(() => lib.Shell.Player.AudioTracks.Count == 2);
        var loads = lib.Player.Loads.Count;

        window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.Shift);
        window.KeyPressQwerty(PhysicalKey.Home, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.L, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.V, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.Digit5, RawInputModifiers.None);
        Assert.Equal([(10d, SeekMode.Relative), (-60d, SeekMode.Relative), (0d, SeekMode.Absolute)], lib.Player.Seeks);
        Assert.Equal([2L], lib.Player.AudioTracks);
        Assert.Equal([1L, (long?)null], lib.Player.SubtitleTracks);

        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        Assert.Equal(1, lib.Player.Pauses);
        window.KeyPressQwerty(PhysicalKey.M, RawInputModifiers.None);
        Assert.True(lib.Player.Mutes[^1]);
        var volumeCalls = lib.Player.Volumes.Count;
        window.KeyPressQwerty(PhysicalKey.Minus, RawInputModifiers.None); // the volume starts at 100, so − first
        window.KeyPressQwerty(PhysicalKey.Equal, RawInputModifiers.None);
        Assert.Equal(volumeCalls + 2, lib.Player.Volumes.Count);
        Assert.True(lib.Player.Volumes[^2] < lib.Player.Volumes[^1]);

        // In fullscreen Live would zap on Up/Down/PageUp/PageDown, start a channel on Enter and star it on S: none of that here.
        lib.Shell.Player.IsFullscreen = true;
        Dispatcher.UIThread.RunJobs();
        foreach (var key in new[] { PhysicalKey.ArrowDown, PhysicalKey.ArrowUp, PhysicalKey.PageDown, PhysicalKey.PageUp, PhysicalKey.Enter, PhysicalKey.S })
        {
            window.KeyPressQwerty(key, RawInputModifiers.None);
        }

        await TestCatalog.SettleAsync();
        Assert.Equal(loads, lib.Player.Loads.Count);
        Assert.False(await live.Repository.IsFavoriteAsync(channelKey, CancellationToken.None));
        Assert.False(live.NumberEntry.IsActive);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Escape_StepsBack_FullscreenThenPlayerView()
    {
        var (window, lib) = await Open();
        using var _ = lib;
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        lib.Shell.Player.IsFullscreen = true;
        Dispatcher.UIThread.RunJobs();

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Assert.False(lib.Shell.Player.IsFullscreen);
        Assert.True(lib.Shell.Player.IsVodView);

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await TestCatalog.Until(() => !lib.Shell.Player.IsVodView);
        Assert.True(Find<Panel>(window, "RailHost").IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task SeekBar_Scrubbing_SeeksOnceOnRelease()
    {
        var (window, lib) = await Open();
        using var _ = lib;
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        await lib.Player.RaisePositionAsync(100, 1000);
        await TestCatalog.Until(() => lib.Shell.Player.Duration == 1000);

        lib.Shell.Player.BeginScrub();
        lib.Shell.Player.SeekFraction = 0.5;
        await lib.Player.RaisePositionAsync(101, 1000);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0.5, lib.Shell.Player.SeekFraction);
        lib.Shell.Player.EndScrub();

        Assert.Equal([(500d, SeekMode.Absolute)], lib.Player.Seeks);
        window.Close();
    }

    [AvaloniaFact]
    public async Task DraggingTheSeekBar_SeeksOnceToTheDropPoint()
    {
        var (window, lib) = await Open();
        using var _ = lib;
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        await lib.Player.RaisePositionAsync(100, 1000);
        await TestCatalog.Until(() => lib.Shell.Player.Duration == 1000);
        Dispatcher.UIThread.RunJobs();
        var bar = Find<Slider>(window, "SeekBar");
        var origin = bar.TranslatePoint(new Point(0, bar.Bounds.Height / 2), window)!.Value;
        var w = bar.Bounds.Width;

        window.MouseMove(origin + new Point(w * 0.25, 0));
        window.MouseDown(origin + new Point(w * 0.25, 0), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        window.MouseMove(origin + new Point(w * 0.5, 0));
        await lib.Player.RaisePositionAsync(101, 1000); // a tick mid-drag must not move the thumb or seek
        await TestCatalog.SettleAsync();
        window.MouseMove(origin + new Point(w * 0.75, 0));
        Dispatcher.UIThread.RunJobs();
        window.MouseUp(origin + new Point(w * 0.75, 0), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        var seek = Assert.Single(lib.Player.Seeks);
        Assert.Equal(SeekMode.Absolute, seek.Mode);
        Assert.InRange(seek.Seconds, 720, 780);
        window.Close();
    }

    // U1: the stats panel and the volume indicator start below the VOD top bar (Back, title), windowed and fullscreen.
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StatsAndVolumeIndicator_SitBelowTheVodTopBar(bool fullscreen)
    {
        var (window, lib) = await Open();
        using var _ = lib;
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        lib.Shell.Player.IsFullscreen = fullscreen;
        lib.Shell.Player.Stats.IsVisible = true;
        lib.Shell.Player.VolumeUpCommand.Execute(null); // flashes the indicator
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var topBar = Find<Grid>(window, "TopBar");
        var back = Find<Button>(window, "BackButton");
        var stats = Find<StatsOverlay>(window, "Stats");
        var volume = Find<Border>(window, "VolumeIndicator");
        Assert.True(stats.IsVisible);
        Assert.True(volume.IsVisible);

        Rect Bounds(Control c) => new(c.TranslatePoint(default, window)!.Value, c.Bounds.Size);
        var barBottom = Bounds(topBar).Bottom;
        Assert.True(Bounds(stats).Top >= barBottom, $"stats top {Bounds(stats).Top} < top bar bottom {barBottom}");
        Assert.True(Bounds(volume).Top >= barBottom, $"volume top {Bounds(volume).Top} < top bar bottom {barBottom}");
        Assert.False(Bounds(stats).Intersects(Bounds(back)));
        Assert.False(Bounds(volume).Intersects(Bounds(back)));

        // Leaving the VOD view gives the live positions back.
        await lib.Shell.CloseVodAsync();
        lib.Shell.Player.IsFullscreen = false;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(12, stats.Margin.Top);
        lib.Shell.Player.Stats.IsVisible = false; // stops the UI-stall heartbeat timer
        window.Close();
    }

    /// <summary>V24: at the 980x600 minimum the stats panel stops above the bottom controls and scrolls instead of running under them.</summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StatsPanel_AtTheMinimumSize_StaysBetweenTheTopBarAndTheBottomControls(bool vod)
    {
        var (window, lib) = await Open();
        using var _ = lib;
        window.Width = 980;
        window.Height = 600;
        if (vod)
        {
            await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        }
        else
        {
            var live = lib.Shell.Live!;
            await live.Channels!.EnsurePageAsync(0);
            live.SelectedChannel = live.Channels[0];
            await TestCatalog.Until(() => lib.Player.Loads.Count == 1);
            lib.Shell.Player.IsFullscreen = true;
        }

        lib.Shell.Player.Stats.IsVisible = true;
        // A tall panel: more rows than 600 px can show.
        for (var i = 0; i < 30; i++)
        {
            lib.Shell.Player.Stats.Rows.Add(new StatRowItem(new StatRow("Stream", "Row " + i, "value " + i)));
        }

        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }

        Rect Bounds(Control c) => new(c.TranslatePoint(default, window)!.Value, c.Bounds.Size);
        var panel = Find<Border>(window, "StatsPanel");
        var panelBounds = Bounds(panel);
        var controlsTop = vod ? Bounds(Find<StackPanel>(window, "BottomBar")).Top : Bounds(Find<Grid>(window, "ChromeGrid")).Top;
        Assert.True(panelBounds.Bottom <= controlsTop, $"stats bottom {panelBounds.Bottom} runs under the controls at {controlsTop}");
        if (vod)
        {
            Assert.True(panelBounds.Top >= Bounds(Find<Grid>(window, "TopBar")).Bottom, "stats start below the VOD top bar");
        }

        lib.Shell.Player.Stats.IsVisible = false; // stops the UI-stall heartbeat timer
        window.Close();
    }

    /// <summary>V25: at the end of a movie the play/pause button shows play (it restarts), never pause.</summary>
    [AvaloniaFact]
    public async Task EndCard_TheButtonShowsPlay_NotPause()
    {
        var (window, lib) = await Open();
        using var _ = lib;
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        Assert.False(lib.Shell.Player.ShowsPlayIcon);

        await lib.Player.RaiseAsync(new PlayerStatus(PlayerState.Ended));
        await TestCatalog.Until(() => lib.Shell.Player.IsEnded);
        Dispatcher.UIThread.RunJobs();

        Assert.True(lib.Shell.Player.ShowsPlayIcon);
        var icons = Find<Button>(window, "VodPauseButton").GetVisualDescendants().OfType<TextBlock>().ToList();
        Assert.Equal(2, icons.Count);
        Assert.Single(icons, t => t.IsVisible);
        window.Close();
    }

    // U2: a movie or episode is a "Title", not a "Channel".
    [AvaloniaFact]
    public async Task StatsPanel_LabelsAMovieAsTitle()
    {
        var (window, lib) = await Open();
        using var _ = lib;
        await lib.Shell.PlayVodAsync(TestLibrary.Movie(1));
        var stats = lib.Shell.Player.Stats;
        stats.IsVisible = true;

        await TestCatalog.Until(() => stats.Rows.Count > 0 && stats.Rows[0].Value == "Movie 00001");
        Assert.Equal("Title", stats.Rows[0].Label);
        Assert.DoesNotContain(stats.Rows, r => r.Label == "Channel");
        stats.IsVisible = false;
        window.Close();
    }
}
