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

public sealed class FilmModeTests
{
    private static readonly LiveTimings Fast = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromMilliseconds(300),
        TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(1500));

    // ----- player values -------------------------------------------------------------------------------------

    [Fact]
    public void FilterAndHwdec_AreTheDecimateCycle5_WithCopyBackDecoding()
    {
        Assert.Equal("lavfi=[decimate=cycle=5]", FilmMode.Filter);
        Assert.Equal("auto-copy-safe", FilmMode.Hwdec("auto-safe"));
        Assert.Equal("auto-copy-safe", FilmMode.Hwdec("d3d11va"));
        Assert.Equal("no", FilmMode.Hwdec("no")); // headless tests keep software decoding
        Assert.Equal("on · decimate 5→4 · hwdec d3d11va-copy", FilmMode.Describe("d3d11va-copy"));
        Assert.Equal("on · decimate 5→4 · hwdec software", FilmMode.Describe("no"));
    }

    // ----- view model ----------------------------------------------------------------------------------------

    [AvaloniaFact]
    public void SetFilmMode_ReachesThePlayer_AndFlashesTheIndicator()
    {
        var player = new FakePlayer();
        var vm = new PlayerViewModel(player, null);

        vm.SetFilmModeCommand.Execute(true);

        Assert.Equal([true], player.FilmModes);
        Assert.True(vm.FilmMode);
        Assert.True(vm.IsVolumeIndicatorVisible);
        Assert.Equal("Film mode: on (24 fps)", vm.VolumeIndicatorText);

        vm.ToggleFilmModeCommand.Execute(null);
        Assert.Equal([true, false], player.FilmModes);
        Assert.Equal("Film mode: off", vm.VolumeIndicatorText);
    }

    // ----- per-channel memory --------------------------------------------------------------------------------

    private static async Task<(TestCatalog Cat, FakePlayer Player, LiveViewModel Vm)> Open()
    {
        var cat = await TestCatalog.CreateAsync(30, 3);
        var player = new FakePlayer();
        var vm = new LiveViewModel(cat.Repo, cat.Profile, () => cat.Store.GetSecrets(cat.Profile), new PlayerViewModel(player, null), Fast, new TestClock());
        await vm.InitializeAsync();
        return (cat, player, vm);
    }

    private static async Task Select(LiveViewModel vm, FakePlayer player, int index, int expectedLoads)
    {
        await vm.Channels!.EnsurePageAsync(index);
        vm.SelectedChannel = vm.Channels[index];
        await TestCatalog.Until(() => player.Loads.Count == expectedLoads);
    }

    [AvaloniaFact]
    public async Task ChoosingFilmMode_IsSaved_AndOffDeletesIt()
    {
        var (cat, player, vm) = await Open();
        using var _c = cat;
        await Select(vm, player, 4, 1);
        var key = vm.Detail!.Key;

        vm.Player.SetFilmModeCommand.Execute(true);
        await TestCatalog.Until(() => cat.Repo.GetFilmModeAsync(key, default).Result);

        vm.Player.SetFilmModeCommand.Execute(false);
        await TestCatalog.Until(() => !cat.Repo.GetFilmModeAsync(key, default).Result);
    }

    [AvaloniaFact]
    public async Task Remembered_FilmMode_IsAppliedOnThatChannel_ClearedBeforeOthers_AndAspectIsIndependent()
    {
        var (cat, player, vm) = await Open();
        using var _c = cat;
        await Select(vm, player, 4, 1);
        vm.Player.SetFilmModeCommand.Execute(true);
        vm.Player.SetAspectCommand.Execute(AspectMode.Standard4x3);
        await TestCatalog.Until(() => cat.Repo.GetFilmModeAsync(vm.Detail!.Key, default).Result
                                      && cat.Repo.GetAspectAsync(vm.Detail!.Key, default).Result == "4:3");

        player.Commands.Clear();
        await Select(vm, player, 7, 2); // another channel: film mode is cleared before its load, nothing remembered
        await TestCatalog.SettleAsync();
        Assert.False(vm.Player.FilmMode);
        Assert.Equal("film:off", player.Commands[0]);
        Assert.StartsWith("load:", player.Commands[1]);
        Assert.DoesNotContain("film:on", player.Commands);

        player.Commands.Clear();
        await Select(vm, player, 4, 3); // back: reset before the load, then the remembered pref
        await TestCatalog.Until(() => vm.Player.FilmMode);
        Assert.Equal(["film:off", "load:" + player.Loads[2].Url, "film:on"], player.Commands);
        Assert.Equal(AspectMode.Standard4x3, vm.Player.Aspect);
    }

    [AvaloniaFact]
    public async Task ChoosingAspectAuto_KeepsTheFilmPref_AndFilmOffKeepsTheAspectPref()
    {
        var (cat, player, vm) = await Open();
        using var _c = cat;
        await Select(vm, player, 4, 1);
        var key = vm.Detail!.Key;
        vm.Player.SetFilmModeCommand.Execute(true);
        vm.Player.SetAspectCommand.Execute(AspectMode.Wide16x9);
        await TestCatalog.Until(() => cat.Repo.GetAspectAsync(key, default).Result == "16:9" && cat.Repo.GetFilmModeAsync(key, default).Result);

        vm.Player.SetAspectCommand.Execute(AspectMode.Auto);
        await TestCatalog.Until(() => cat.Repo.GetAspectAsync(key, default).Result is null);
        Assert.True(await cat.Repo.GetFilmModeAsync(key, default));

        vm.Player.SetAspectCommand.Execute(AspectMode.Standard4x3);
        vm.Player.SetFilmModeCommand.Execute(false);
        await TestCatalog.Until(() => !cat.Repo.GetFilmModeAsync(key, default).Result);
        Assert.Equal("4:3", await cat.Repo.GetAspectAsync(key, default));
    }

    // ----- stats rows ----------------------------------------------------------------------------------------

    private static string Row(PlaybackStats s, bool film, string label) =>
        StatsFormatter.Rows(s, null, null, null, 0, null, null, AspectMode.Auto, film).Single(r => r.Label == label).Value;

    [Fact]
    public void StatsRow_ShowsFilmModeWithTheDecoder_AndAHintOnlyForA30FpsStream()
    {
        var thirty = PlaybackStats.Empty(new PlayerStatus(PlayerState.Playing)) with
        {
            ContainerFps = 30, EstimatedVfFps = 30.0, HwdecCurrent = "d3d11va",
        };
        var film = thirty with { EstimatedVfFps = 24.0, HwdecCurrent = "d3d11va-copy" };

        Assert.Equal("on · decimate 5→4 · hwdec d3d11va-copy", Row(film, true, "Film mode"));
        Assert.Equal("24.00 (stream says 30)", Row(film, true, "Frame rate"));
        Assert.Equal("off · 30 fps stream: if motion judders, try R (film mode)", Row(thirty, false, "Film mode"));
        Assert.Equal("off · 30 fps stream: if motion judders, try R (film mode)", Row(thirty with { ContainerFps = 29.97, EstimatedVfFps = 29.9 }, false, "Film mode"));
        Assert.Equal("off", Row(thirty with { ContainerFps = 25, EstimatedVfFps = 25 }, false, "Film mode"));
        Assert.Equal("off", Row(PlaybackStats.Empty(new PlayerStatus(PlayerState.Idle)), false, "Film mode"));
    }

    // ----- window: key and menu ------------------------------------------------------------------------------

    private static async Task<(MainWindow Window, ShellViewModel Shell, FakePlayer Player, TestCatalog Cat)> OpenWindow()
    {
        var cat = await TestCatalog.CreateAsync(200, groups: 4);
        var player = new FakePlayer();
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(player, null, null, TimeProvider.System),
            TestHttp.Client(), TimeProvider.System, new LiveTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        var window = new MainWindow { DataContext = shell, Width = 1360, Height = 820 };
        window.Show();
        await shell.StartAsync();
        await TestCatalog.Until(() => shell.Live is null || !shell.Live.IsListLoading);
        Dispatcher.UIThread.RunJobs();
        return (window, shell, player, cat);
    }

    [AvaloniaFact]
    public async Task RKey_TogglesFilmMode_ButNotWhileTyping()
    {
        var (window, shell, player, cat) = await OpenWindow();
        using var _c = cat;
        shell.Player.HasStream = true; // the R key only acts while something plays

        window.KeyPressQwerty(PhysicalKey.R, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.R, RawInputModifiers.None);
        Assert.Equal([true, false], player.FilmModes);

        window.GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible).Focus();
        window.KeyPressQwerty(PhysicalKey.R, RawInputModifiers.None);
        Assert.Equal(2, player.FilmModes.Count);
        window.Close();
    }

    [AvaloniaFact]
    public async Task VideoMenu_HasFilmMode_NextToAspect_BoundToTheToggle()
    {
        var (window, shell, player, cat) = await OpenWindow();
        using var _c = cat;
        var host = window.GetVisualDescendants().OfType<Grid>().First(g => g.Name == "VideoHost");
        host.ContextMenu!.Open(host);
        Dispatcher.UIThread.RunJobs();
        var items = host.ContextMenu.Items.OfType<MenuItem>().ToList();
        var film = items.Single(i => i.Name == "FilmModeMenuItem");

        Assert.Equal("Film mode (remove repeated frames)", film.Header);
        Assert.Equal("R", film.InputGesture?.Key.ToString());
        Assert.Equal(items.FindIndex(i => i.Name == "AspectMenu") + 1, items.IndexOf(film));
        film.Command!.Execute(film.CommandParameter);
        Assert.Equal([true], player.FilmModes);
        host.ContextMenu.Close();
        window.Close();
    }
}
