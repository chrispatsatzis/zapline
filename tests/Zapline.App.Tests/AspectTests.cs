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

public sealed class AspectTests
{
    private static readonly LiveTimings Fast = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromMilliseconds(300),
        TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(1500));

    // ----- player values -------------------------------------------------------------------------------------

    [Fact]
    public void MpvValues_AndLabels()
    {
        Assert.Equal(["no", "0", "16:9", "4:3", "2.39"], AspectModes.All.Select(AspectModes.MpvValue));
        Assert.Equal(["Auto", "Original pixels", "16:9", "4:3", "21:9 (2.39:1)"], AspectModes.All.Select(AspectModes.Label));
        Assert.All(AspectModes.All, m => Assert.Equal(m, AspectModes.FromStoredKey(AspectModes.StoredKey(m))));
        Assert.Null(AspectModes.StoredKey(AspectMode.Auto));
        Assert.Equal(AspectMode.Auto, AspectModes.FromStoredKey("garbage"));
    }

    // ----- view model ----------------------------------------------------------------------------------------

    [AvaloniaFact]
    public void SetAspect_ReachesThePlayer_AndFlashesTheIndicator()
    {
        var player = new FakePlayer();
        var vm = new PlayerViewModel(player, null);

        vm.SetAspectCommand.Execute(AspectMode.OriginalPixels);

        Assert.Equal([AspectMode.OriginalPixels], player.Aspects);
        Assert.Equal(AspectMode.OriginalPixels, vm.Aspect);
        Assert.True(vm.IsVolumeIndicatorVisible);
        Assert.Equal("Aspect: Original pixels", vm.VolumeIndicatorText);
    }

    [AvaloniaFact]
    public void Cycle_WalksEveryModeAndWraps()
    {
        var player = new FakePlayer();
        var vm = new PlayerViewModel(player, null);

        for (var i = 0; i < 6; i++)
        {
            vm.CycleAspectCommand.Execute(null);
        }

        Assert.Equal(
            [AspectMode.OriginalPixels, AspectMode.Wide16x9, AspectMode.Standard4x3, AspectMode.Ultrawide, AspectMode.Auto, AspectMode.OriginalPixels],
            player.Aspects);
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
    public async Task ChoosingAnAspect_IsSaved_AndAutoDeletesIt()
    {
        var (cat, player, vm) = await Open();
        using var _c = cat;
        await Select(vm, player, 4, 1);
        var key = vm.Detail!.Key;

        vm.Player.SetAspectCommand.Execute(AspectMode.Standard4x3);
        await TestCatalog.Until(() => cat.Repo.GetAspectAsync(key, default).Result == "4:3");

        vm.Player.SetAspectCommand.Execute(AspectMode.Auto);
        await TestCatalog.Until(() => cat.Repo.GetAspectAsync(key, default).Result is null);
    }

    [AvaloniaFact]
    public async Task RememberedAspect_IsAppliedOnThatChannel_AndNotOnOthers()
    {
        var (cat, player, vm) = await Open();
        using var _c = cat;
        await Select(vm, player, 4, 1);
        vm.Player.SetAspectCommand.Execute(AspectMode.OriginalPixels);
        await TestCatalog.Until(() => cat.Repo.GetAspectAsync(vm.Detail!.Key, default).Result == "original");

        await Select(vm, player, 7, 2); // another channel: reset to Auto, nothing remembered
        await TestCatalog.SettleAsync();
        Assert.Equal(AspectMode.Auto, vm.Player.Aspect);
        Assert.Equal(AspectMode.Auto, player.Aspects[^1]);

        player.Aspects.Clear();
        await Select(vm, player, 4, 3); // back: the pref is applied after the Auto reset
        await TestCatalog.Until(() => vm.Player.Aspect == AspectMode.OriginalPixels);
        Assert.Equal([AspectMode.Auto, AspectMode.OriginalPixels], player.Aspects);
    }

    // ----- stats row -----------------------------------------------------------------------------------------

    private static string Resolution(PlaybackStats s, AspectMode aspect) =>
        StatsFormatter.Rows(s, null, null, null, 0, null, null, aspect).Single(r => r.Label == "Resolution").Value;

    [Fact]
    public void StatsResolution_ShowsTheOverrideOnlyWhenActive()
    {
        var s = PlaybackStats.Empty(new PlayerStatus(PlayerState.Playing)) with
        {
            Width = 1920, Height = 808, DisplayWidth = 1920, DisplayHeight = 808,
        };

        Assert.Equal("1920×808", Resolution(s, AspectMode.Auto));
        Assert.Equal("1920×808 (display 1920×808 · aspect: Original pixels)", Resolution(s, AspectMode.OriginalPixels));
        Assert.Equal("1920×808 (display 1920×1080)", Resolution(s with { DisplayHeight = 1080 }, AspectMode.Auto));
        Assert.Equal("1920×808 (aspect: 4:3)", Resolution(s with { DisplayWidth = null, DisplayHeight = null }, AspectMode.Standard4x3));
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
    public async Task AKey_CyclesTheAspect_ButNotWhileTyping_AndDigitsStayNumbers()
    {
        var (window, shell, player, cat) = await OpenWindow();
        using var _c = cat;
        shell.Player.HasStream = true; // the A key only acts while something plays

        window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.None);
        Assert.Equal([AspectMode.OriginalPixels, AspectMode.Wide16x9], player.Aspects);
        Assert.Equal("Aspect: 16:9", shell.Player.VolumeIndicatorText);

        window.GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible).Focus();
        window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.None);
        Assert.Equal(2, player.Aspects.Count);

        window.KeyPressQwerty(PhysicalKey.A, RawInputModifiers.Control); // a modified A is not ours
        Assert.Equal(2, player.Aspects.Count);
        window.Close();
    }

    [AvaloniaFact]
    public async Task VideoMenu_HasTheAspectSubmenu_BoundToTheCommand()
    {
        var (window, shell, player, cat) = await OpenWindow();
        using var _c = cat;
        var host = window.GetVisualDescendants().OfType<Grid>().First(g => g.Name == "VideoHost");
        host.ContextMenu!.Open(host); // bindings resolve once the menu is attached to its target
        Dispatcher.UIThread.RunJobs();
        var menu = host.ContextMenu.Items.OfType<MenuItem>().First(i => i.Name == "AspectMenu");

        var items = menu.Items.OfType<MenuItem>().ToList();

        Assert.Equal(["Auto", "Original pixels", "16:9", "4:3", "21:9 (2.39:1)"], items.Select(i => i.Header as string));
        Assert.Equal(AspectModes.All.Cast<object>(), items.Select(i => i.CommandParameter));
        Assert.All(items, i => Assert.Same(shell.Player.SetAspectCommand, i.Command));
        items[1].Command!.Execute(items[1].CommandParameter);
        Assert.Equal([AspectMode.OriginalPixels], player.Aspects);
        Assert.Equal("A", menu.InputGesture?.Key.ToString());
        host.ContextMenu.Close();
        window.Close();
    }
}
