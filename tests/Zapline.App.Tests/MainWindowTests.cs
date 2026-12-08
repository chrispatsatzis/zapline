using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Zapline.Core.Profiles;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.Controls;
using Zapline.App.ViewModels;
using Zapline.App.Views;

namespace Zapline.App.Tests;

public sealed class MainWindowTests
{
    private static async Task<(MainWindow Window, ShellViewModel Shell, TestCatalog Cat, FakePlayer Player)> Open(int channels = 2000, bool removeProfile = false)
    {
        var cat = await TestCatalog.CreateAsync(channels, groups: 20, sync: !removeProfile);
        if (removeProfile)
        {
            cat.Store.Remove(cat.Profile.Id);
        }

        var player = new FakePlayer();
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(player, null), TestHttp.Client(), TimeProvider.System,
            new LiveTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        var window = new MainWindow { DataContext = shell, Width = 1360, Height = 820 };
        window.Show();
        await shell.StartAsync();
        await TestCatalog.Until(() => shell.Live is null || !shell.Live.IsListLoading);
        Dispatcher.UIThread.RunJobs();
        return (window, shell, cat, player);
    }

    private static T Find<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    [AvaloniaFact]
    public async Task Rail_ListsSevenItemsInOrder_AllEnabled()
    {
        var (window, _, cat, _) = await Open(channels: 30);
        using var _c = cat;

        var rail = Find<Border>(window, "Rail").GetVisualDescendants().OfType<RadioButton>().ToList();
        Assert.Equal(["Live", "Guide", "Movies", "Series", "Favorites", "Search", "Settings"], rail.Select(r => r.Content as string));
        Assert.All(rail, r => Assert.True(r.IsEnabled));
        window.Close();
    }

    [AvaloniaFact]
    public async Task ASyncWhileAChannelPlays_ChangesTheListInPlace_AndTheListBoxFollows()
    {
        var (window, shell, cat, player) = await Open(channels: 30);
        using var _c = cat;
        var live = shell.Live!;
        var list = Find<ListBox>(window, "ChannelList");
        await TestCatalog.Until(() => list.GetRealizedContainers().Any());
        await live.Channels!.EnsurePageAsync(3);
        live.SelectedChannel = live.Channels[3];
        await TestCatalog.Until(() => shell.Player.HasStream);
        var key = live.SelectedChannel!.Key;
        var source = live.Channels;

        var sb = new System.Text.StringBuilder("#EXTM3U\n");
        foreach (var i in Enumerable.Range(2, 40))
        {
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"#EXTINF:-1 group-title=\"Group {i % 3}\",Channel {i}\nhttp://h/live/u/p/{1000 + i}.ts\n");
        }

        await File.WriteAllTextAsync(cat.PlaylistPath, sb.ToString());
        await cat.Sync.SyncAsync(cat.Profile, null, default);
        await live.ReloadAsync();
        await TestCatalog.Until(() => list.ItemCount == 40); // the ListBox hears of the change through a posted notification
        window.UpdateLayout();

        Assert.Same(source, live.Channels);
        Assert.Equal(key, (list.SelectedItem as ChannelItem)?.Key);
        Assert.Equal(1, list.SelectedIndex); // Channel 3 is now row 1
        Assert.Contains(list.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Channel 2");
        Assert.DoesNotContain(list.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Channel 0");
        Assert.True(shell.Player.HasStream);
        Assert.Equal(0, player.Stops);
        window.Close();
    }

    [AvaloniaFact]
    public async Task NoProfiles_ShowsXtreamFirstOnboarding()
    {
        var (window, _, cat, _) = await Open(removeProfile: true);
        using var _c = cat;

        Assert.True(Find<TextBox>(window, "ServerBox").IsEffectivelyVisible);
        Assert.True(Find<TextBox>(window, "PasswordBox").IsEffectivelyVisible);
        Assert.False(Find<StackPanel>(window, "M3uUrlForm").IsVisible);
        Assert.False(Find<Border>(window, "Rail").IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Live_RendersRows_AndVirtualizes()
    {
        var (window, _, cat, _) = await Open();
        using var _c = cat;
        var list = Find<ListBox>(window, "ChannelList");
        await TestCatalog.Until(() => list.GetRealizedContainers().Any());

        var realized = list.GetRealizedContainers().Count();
        Assert.InRange(realized, 5, 39);
        Assert.Equal(23, Find<ListBox>(window, "CategoryList").ItemCount); // 3 pinned + 20 groups
        Assert.Contains(list.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "Channel 0");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Fullscreen_HidesChrome_NeverReparentsVideoHost()
    {
        var (window, shell, cat, _) = await Open();
        using var _c = cat;
        var host = Find<Grid>(window, "VideoHost");
        var video = Find<MpvVideoView>(window, "Video");
        var parent = host.GetVisualParent();

        shell.Player.IsFullscreen = true;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        Assert.False(Find<Panel>(window, "RailHost").IsVisible);
        Assert.False(Find<Border>(window, "TitleBar").IsVisible);
        Assert.False(Find<Border>(window, "PageSurface").IsVisible);
        Assert.Equal(Find<Grid>(window, "Root").Bounds.Size, Find<Border>(window, "VideoFrame").Bounds.Size);
        Assert.Same(parent, host.GetVisualParent());
        Assert.Same(video, Find<MpvVideoView>(window, "Video"));

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.False(shell.Player.IsFullscreen);
        Assert.True(Find<Panel>(window, "RailHost").IsVisible);
        Assert.True(Find<Border>(window, "Rail").IsVisible);
        Assert.Same(parent, host.GetVisualParent());
        window.Close();
    }

    [AvaloniaFact]
    public async Task Digits_StartNumberEntry_ButTypeIntoFilter()
    {
        var (window, shell, cat, _) = await Open();
        using var _c = cat;
        var list = Find<ListBox>(window, "ChannelList");
        await TestCatalog.Until(() => list.GetRealizedContainers().Any());
        Assert.True(list.GetRealizedContainers().First().Focus());

        window.KeyPressQwerty(PhysicalKey.Digit1, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.Digit2, RawInputModifiers.None);
        Assert.Equal("12", shell.Live!.NumberEntry.Text);
        shell.Live.NumberEntry.Cancel();

        var filter = Find<TextBox>(window, "FilterBox");
        filter.Focus();
        window.KeyTextInput("12");
        window.KeyPressQwerty(PhysicalKey.Digit3, RawInputModifiers.None);
        Assert.Null(shell.Live.NumberEntry.Text);
        Assert.StartsWith("12", filter.Text);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Fullscreen_DownArrow_Zaps()
    {
        var (window, shell, cat, player) = await Open();
        using var _c = cat;
        var live = shell.Live!;
        await live.Channels!.EnsurePageAsync(0);
        live.SelectedChannel = live.Channels[0];
        await TestCatalog.Until(() => player.Loads.Count == 1);

        shell.Player.IsFullscreen = true;
        Dispatcher.UIThread.RunJobs();
        window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None);

        await TestCatalog.Until(() => player.Loads.Count == 2);
        Assert.Equal("Channel 1", player.Loads[^1].Title);
        window.Close();
    }

    [AvaloniaFact]
    public async Task LoadWarning_ShowsDismissibleBanner_WithoutBlockingLive()
    {
        var (window, shell, cat, _) = await Open();
        using var _c = cat;
        var banner = Find<Border>(window, "LoadWarningBanner");
        Assert.False(banner.IsVisible);

        shell.LoadWarning = "Settings were reset.";
        Dispatcher.UIThread.RunJobs();
        Assert.True(banner.IsVisible);
        Assert.Equal("Settings were reset.", Find<TextBlock>(window, "LoadWarningLabel").Text);
        Assert.True(Find<ListBox>(window, "ChannelList").IsVisible);

        shell.DismissLoadWarningCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(banner.IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task StatsToggle_Keys()
    {
        var (window, shell, cat, _) = await Open(channels: 50);
        using var _c = cat;

        window.KeyPressQwerty(PhysicalKey.S, RawInputModifiers.Control | RawInputModifiers.Shift);
        Assert.True(shell.Player.Stats.IsVisible);

        Find<TextBox>(window, "FilterBox").Focus();
        window.KeyPressQwerty(PhysicalKey.I, RawInputModifiers.None);
        Assert.True(shell.Player.Stats.IsVisible); // typing "i" in the filter must not toggle

        Find<Grid>(window, "VideoHost").Focus();
        window.KeyPressQwerty(PhysicalKey.I, RawInputModifiers.None);
        Assert.False(shell.Player.Stats.IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task SwitchingToOnboardingAndBack_KeepsTheVideoViewAttached()
    {
        // Headless has no GL, so this guards the structural half of the one-render-context rule: the MpvVideoView is
        // never detached or replaced when the frame is hidden and shown (a detach would deinit the GL control).
        var (window, shell, cat, _) = await Open(channels: 50);
        using var _c = cat;
        var video = Find<MpvVideoView>(window, "Video");
        var frame = Find<Border>(window, "VideoFrame");
        var detached = 0;
        video.DetachedFromVisualTree += (_, _) => detached++;

        shell.AddSourceCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert.False(frame.IsVisible);
        Assert.True(video.IsAttachedToVisualTree());

        shell.Player.IsFullscreen = true;
        Dispatcher.UIThread.RunJobs();
        shell.Player.IsFullscreen = false;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, detached);
        Assert.Same(video, Find<MpvVideoView>(window, "Video"));
        window.Close();
    }

    [AvaloniaFact]
    public async Task CtrlF_FromFullscreen_OpensSearch()
    {
        var (window, shell, cat, _) = await Open(channels: 50);
        using var _c = cat;
        shell.Player.IsFullscreen = true;
        Dispatcher.UIThread.RunJobs();

        window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
        await TestCatalog.Until(() => !shell.Player.IsFullscreen);
        var box = Find<TextBox>(window, "SearchBox");
        await TestCatalog.Until(() =>
        {
            Dispatcher.UIThread.RunJobs(); // the deferred focus jobs
            return ReferenceEquals(box, window.FocusManager!.GetFocusedElement());
        });

        Assert.False(shell.Player.IsFullscreen);
        Assert.NotNull(shell.Search);
        Assert.Same(box, window.FocusManager!.GetFocusedElement());
        window.Close();
    }

    [AvaloniaFact]
    public async Task CtrlF_WhileSearchIsOpen_BringsTheFocusBackToTheBox()
    {
        var (window, shell, cat, _) = await Open(channels: 50);
        using var _c = cat;
        window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
        var box = Find<TextBox>(window, "SearchBox");
        await TestCatalog.Until(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return ReferenceEquals(box, window.FocusManager!.GetFocusedElement());
        });
        Assert.True(Find<Button>(window, "RefreshButton").Focus()); // the focus left the box
        Assert.NotSame(box, window.FocusManager!.GetFocusedElement());

        window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
        Dispatcher.UIThread.RunJobs();

        Assert.NotNull(shell.Search);
        Assert.Same(box, window.FocusManager!.GetFocusedElement());
        window.Close();
    }

    [AvaloniaFact]
    public async Task Slash_FocusesTheLiveFilter()
    {
        var (window, shell, cat, _) = await Open(channels: 50);
        using var _c = cat;
        Assert.True(Find<Button>(window, "RefreshButton").Focus());

        window.KeyPressQwerty(PhysicalKey.Slash, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();

        Assert.Null(shell.Search);
        Assert.Same(Find<TextBox>(window, "FilterBox"), window.FocusManager!.GetFocusedElement());
        window.Close();
    }

    [AvaloniaFact]
    public async Task Space_OnFocusedButton_IsNotHijackedForPause()
    {
        var (window, shell, cat, player) = await Open(channels: 50);
        using var _c = cat;
        var refresh = Find<Button>(window, "RefreshButton");
        Assert.True(refresh.Focus());
        var pauses = player.Pauses;

        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        Assert.Equal(pauses, player.Pauses);

        Find<Grid>(window, "VideoHost").Focus();
        Assert.False(MainWindow.ActivatesOnKey(window.FocusManager!.GetFocusedElement()));
        Assert.True(MainWindow.ActivatesOnKey(refresh));
        Assert.True(MainWindow.ActivatesOnKey(new CheckBox()));
        Assert.True(MainWindow.ActivatesOnKey(new ToggleButton()));
        Assert.False(MainWindow.ActivatesOnKey(new ListBoxItem()));
        window.Close();
    }

    [AvaloniaFact]
    public async Task PinnedCategory_ContextRequested_IsCancelled_ButRegularOneIsNot()
    {
        var (window, shell, cat, _) = await Open(channels: 50);
        using var _c = cat;
        var list = Find<ListBox>(window, "CategoryList");
        await TestCatalog.Until(() => list.GetRealizedContainers().Count() > 5);
        var items = list.GetRealizedContainers().OfType<ListBoxItem>().ToList();
        var pinned = items.First(i => i.DataContext is CategoryItem { CanHide: false });
        var regular = items.First(i => i.DataContext is CategoryItem { CanHide: true });

        Assert.True(Raise(pinned).Handled);
        Assert.False(Raise(regular).Handled);
        window.Close();

        static ContextRequestedEventArgs Raise(Control c)
        {
            var args = new ContextRequestedEventArgs { RoutedEvent = Control.ContextRequestedEvent, Source = c };
            c.RaiseEvent(args);
            return args;
        }
    }

    [AvaloniaFact]
    public async Task SmallWindow_VideoFrameStaysInsidePageSurface()
    {
        var (window, shell, cat, _) = await Open(channels: 50);
        using var _c = cat;
        window.Width = 980;
        window.Height = 600;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        var frame = Find<Border>(window, "VideoFrame");
        var page = Find<Border>(window, "PageSurface");
        if (frame.IsVisible)
        {
            var root = Find<Grid>(window, "Root");
            var f = new Rect(frame.TranslatePoint(default, root)!.Value, frame.Bounds.Size);
            var p = new Rect(page.TranslatePoint(default, root)!.Value, page.Bounds.Size);
            Assert.True(p.Inflate(0.5).Contains(f), $"{f} not inside {p}");
        }

        window.Close();
    }

    [Fact]
    public void Placement_NotSavedWhileMinimized_AndFullscreenKeepsNormalBoundsAndPriorState()
    {
        var normal = new WindowPlacement(100, 80, 1200, 700, false);
        Assert.Null(PlacementMath.ToSave(WindowState.Minimized, WindowState.Normal, normal));
        Assert.Null(PlacementMath.ToSave(WindowState.Normal, WindowState.Normal, null));
        Assert.Equal(normal, PlacementMath.ToSave(WindowState.Normal, WindowState.Normal, normal));
        Assert.Equal(normal with { Maximized = true }, PlacementMath.ToSave(WindowState.Maximized, WindowState.Normal, normal));
        Assert.Equal(normal, PlacementMath.ToSave(WindowState.FullScreen, WindowState.Normal, normal));
        Assert.Equal(normal with { Maximized = true }, PlacementMath.ToSave(WindowState.FullScreen, WindowState.Maximized, normal));
    }

    [Fact]
    public void Placement_IsClampedToAScreensWorkingArea()
    {
        var screens = new List<(PixelRect, double)> { (new PixelRect(0, 0, 1920, 1040), 1.0), (new PixelRect(1920, 0, 1280, 1000), 1.0) };

        // Fully visible on the second screen: untouched.
        Assert.Equal(new WindowPlacement(2000, 50, 1000, 600, false), PlacementMath.Clamp(new WindowPlacement(2000, 50, 1000, 600, false), screens));
        // Off to the right of everything (a monitor was unplugged): pulled onto the primary (first) screen.
        var moved = PlacementMath.Clamp(new WindowPlacement(5000, 2000, 1000, 600, true), screens)!;
        Assert.True(moved.X >= 0 && moved.X + moved.Width <= 1920 && moved.Y >= 0 && moved.Y + moved.Height <= 1040);
        Assert.True(moved.Maximized);
        // Larger than the screen: shrunk to the working area.
        var big = PlacementMath.Clamp(new WindowPlacement(0, 0, 4000, 3000, false), screens)!;
        Assert.Equal(new WindowPlacement(0, 0, 1920, 1040, false), big);
        Assert.Null(PlacementMath.Clamp(new WindowPlacement(0, 0, 0, 0, false), screens));
        Assert.Null(PlacementMath.Clamp(new WindowPlacement(0, 0, 100, 100, false), []));
    }

    private static async Task<(MainWindow Window, TestLibrary Lib)> OpenLibraryWindow(bool playing)
    {
        var lib = await TestLibrary.CreateAsync();
        if (playing)
        {
            var live = lib.Shell.Live!;
            await live.Channels!.EnsurePageAsync(0);
            live.SelectedChannel = live.Channels[3];
            await TestCatalog.Until(() => lib.Player.Loads.Count == 1);
        }

        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, lib);
    }

    // Review I5: Ctrl+3/4/5 leave live fullscreen, so the library page is not hidden behind an empty fullscreen.
    [AvaloniaTheory]
    [InlineData(PhysicalKey.Digit3)]
    [InlineData(PhysicalKey.Digit4)]
    [InlineData(PhysicalKey.Digit5)]
    public async Task CtrlDigit_FromFullscreen_LeavesFullscreen_AndShowsThePage(PhysicalKey key)
    {
        var (window, lib) = await OpenLibraryWindow(playing: true);
        using var _ = lib;
        lib.Shell.Player.IsFullscreen = true;
        Dispatcher.UIThread.RunJobs();

        window.KeyPressQwerty(key, RawInputModifiers.Control);
        await TestCatalog.SettleAsync();
        Dispatcher.UIThread.RunJobs();

        Assert.False(lib.Shell.Player.IsFullscreen);
        Assert.True(lib.Shell.CurrentPage is MoviesViewModel or SeriesViewModel or FavoritesViewModel);
        Assert.True(Find<Border>(window, "PageSurface").IsVisible, "the page is hidden behind an empty fullscreen");
        Assert.True(Find<Panel>(window, "RailHost").IsVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task CtrlDigits_OpenThePagesInRailOrder()
    {
        var (window, lib) = await OpenLibraryWindow(playing: false);
        using var _ = lib;

        window.KeyPressQwerty(PhysicalKey.Digit3, RawInputModifiers.Control);
        await TestCatalog.Until(() => lib.Shell.CurrentPage is MoviesViewModel);
        window.KeyPressQwerty(PhysicalKey.Digit4, RawInputModifiers.Control);
        await TestCatalog.Until(() => lib.Shell.CurrentPage is SeriesViewModel);
        window.KeyPressQwerty(PhysicalKey.Digit5, RawInputModifiers.Control);
        await TestCatalog.Until(() => lib.Shell.CurrentPage is FavoritesViewModel);
        window.KeyPressQwerty(PhysicalKey.Digit1, RawInputModifiers.Control);
        await TestCatalog.Until(() => lib.Shell.CurrentPage is LiveViewModel);
        window.KeyPressQwerty(PhysicalKey.Digit6, RawInputModifiers.Control);
        await TestCatalog.Until(() => lib.Shell.IsSearchOpen);
        window.Close();
    }

    // Review I5: F on a library page opened an empty black fullscreen.
    [AvaloniaTheory]
    [InlineData("movies")]
    [InlineData("favorites")]
    public async Task F_OnALibraryPage_DoesNotGoFullscreen(string page)
    {
        var (window, lib) = await OpenLibraryWindow(playing: false);
        using var _ = lib;
        await (page == "movies" ? lib.Shell.ShowMoviesCommand : lib.Shell.ShowFavoritesCommand).ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        if (lib.Shell.CurrentPage is MoviesViewModel movies)
        {
            var list = Find<ListBox>(window, "MovieList");
            await TestCatalog.Until(() => list.GetRealizedContainers().Any());
            Assert.True(list.GetRealizedContainers().First().Focus());
            Assert.NotNull(movies);
        }

        window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();

        Assert.False(lib.Shell.Player.IsFullscreen, "F opened an empty fullscreen");
        window.Close();
    }

    // Review I5/M10: the live-only keys do nothing while nothing plays.
    [AvaloniaFact]
    public async Task F_A_R_Space_WithNothingPlaying_DoNothing()
    {
        var (window, lib) = await OpenLibraryWindow(playing: false);
        using var _ = lib;
        await TestCatalog.SettleAsync(30); // start-up resets (aspect Auto, film off) are done
        var aspects = lib.Player.Aspects.Count;
        var films = lib.Player.FilmModes.Count;
        var pauses = lib.Player.Pauses;
        Assert.False(lib.Shell.Player.HasStream);

        Find<Grid>(window, "VideoHost").Focus(); // a focused list row would take Space as "select it"
        Dispatcher.UIThread.RunJobs();
        foreach (var key in new[] { PhysicalKey.F, PhysicalKey.A, PhysicalKey.R, PhysicalKey.Space })
        {
            window.KeyPressQwerty(key, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
        }

        Assert.False(lib.Shell.Player.IsFullscreen);
        Assert.Equal(aspects, lib.Player.Aspects.Count);
        Assert.Equal(films, lib.Player.FilmModes.Count);
        Assert.Equal(pauses, lib.Player.Pauses);
        window.Close();
    }

    [AvaloniaFact]
    public async Task F_A_R_Space_WhilePlaying_StillWork()
    {
        var (window, lib) = await OpenLibraryWindow(playing: true);
        using var _ = lib;
        var aspects = lib.Player.Aspects.Count;
        var films = lib.Player.FilmModes.Count;
        var pauses = lib.Player.Pauses;

        window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.R, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(aspects + 1, lib.Player.Aspects.Count);
        Assert.Equal(films + 1, lib.Player.FilmModes.Count);
        Assert.Equal(pauses + 1, lib.Player.Pauses);
        Assert.True(lib.Shell.Player.IsFullscreen);
        window.Close();
    }

    /// <summary>M: Tab moves the focus out of the overlay (rows are not focusable, nothing traps it); Esc then does nothing.</summary>
    [AvaloniaFact]
    public async Task TabThenEsc_StillClosesTheOverlay()
    {
        using var lib = await TestLibrary.CreateAsync();
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.KeyPressQwerty(PhysicalKey.F, RawInputModifiers.Control);
        Dispatcher.UIThread.RunJobs();
        Assert.True(lib.Shell.IsSearchOpen);

        window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        await TestCatalog.SettleAsync();
        Assert.False(lib.Shell.IsSearchOpen); // fails if Esc is swallowed by MainWindow's IsSearchOpen early return
        window.Close();
    }
}
