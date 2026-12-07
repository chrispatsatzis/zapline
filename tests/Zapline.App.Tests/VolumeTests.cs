using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia;
using Zapline.App.ViewModels;
using Zapline.App.Views;
using Zapline.Core.Profiles;

namespace Zapline.App.Tests;

internal sealed class FakeAudioSettings(int volume = 100, bool muted = false) : IAudioSettings
{
    public int Volume { get; private set; } = volume;

    public bool Muted { get; private set; } = muted;

    public int Saves { get; private set; }

    public void SaveAudio(int volume, bool muted)
    {
        Volume = volume;
        Muted = muted;
        Saves++;
    }
}

public sealed class VolumeTests
{
    private static (PlayerViewModel Vm, FakePlayer Player, FakeAudioSettings Settings, TestClock Clock) Make(int volume = 100, bool muted = false)
    {
        var player = new FakePlayer();
        var settings = new FakeAudioSettings(volume, muted);
        var clock = new TestClock();
        return (new PlayerViewModel(player, null, settings, clock), player, settings, clock);
    }

    [AvaloniaFact]
    public void Startup_RestoresSavedAudio_AndSendsItToThePlayerBeforeAnyLoad()
    {
        var (vm, player, _, _) = Make(40, muted: true);

        Assert.Equal((40, true), (vm.Volume, vm.IsMuted));
        Assert.Equal([40], player.Volumes);
        Assert.Equal([true], player.Mutes);
    }

    [AvaloniaFact]
    public void Startup_DefaultsAreFullVolumeUnmuted()
    {
        var (vm, player, _, _) = Make();

        Assert.Equal((100, false), (vm.Volume, vm.IsMuted));
        Assert.Equal([100], player.Volumes);
    }

    [AvaloniaFact]
    public void VolumeUpDown_StepFive_AndClamp()
    {
        var (vm, player, _, _) = Make(50);

        vm.VolumeUpCommand.Execute(null);
        vm.VolumeUpCommand.Execute(null);
        vm.VolumeDownCommand.Execute(null);

        Assert.Equal(55, vm.Volume);
        Assert.Equal([50, 55, 60, 55], player.Volumes);

        for (var i = 0; i < 30; i++)
        {
            vm.VolumeUpCommand.Execute(null);
        }

        Assert.Equal(100, vm.Volume);
        for (var i = 0; i < 30; i++)
        {
            vm.VolumeDownCommand.Execute(null);
        }

        Assert.Equal(0, vm.Volume);
        Assert.All(player.Volumes, v => Assert.InRange(v, 0, 100));
    }

    [AvaloniaFact]
    public void Slider_SettingTheVolume_ClampsAndReachesThePlayer()
    {
        var (vm, player, _, _) = Make(50);

        vm.Volume = 130;
        Assert.Equal(100, vm.Volume);
        vm.Volume = -4;
        Assert.Equal(0, vm.Volume);

        Assert.Equal(0, player.Volumes[^1]);
        Assert.All(player.Volumes, v => Assert.InRange(v, 0, 100));
    }

    [AvaloniaFact]
    public void ToggleMute_FlipsAndTellsThePlayer()
    {
        var (vm, player, _, _) = Make();

        vm.ToggleMuteCommand.Execute(null);
        Assert.True(vm.IsMuted);
        vm.ToggleMuteCommand.Execute(null);
        Assert.False(vm.IsMuted);

        Assert.Equal([false, true, false], player.Mutes);
        Assert.Equal(100, vm.Volume); // muting never touches the level
    }

    [AvaloniaFact]
    public void ChangingTheVolume_WhileMuted_Unmutes()
    {
        var (vm, player, _, _) = Make(50, muted: true);

        vm.VolumeUpCommand.Execute(null);

        Assert.False(vm.IsMuted);
        Assert.Equal(55, vm.Volume);
        Assert.False(player.Mutes[^1]);
    }

    [AvaloniaFact]
    public void VolumeUp_AtFullVolume_StillUnmutes()
    {
        var (vm, _, _, _) = Make(100, muted: true);

        vm.VolumeUpCommand.Execute(null);

        Assert.False(vm.IsMuted);
    }

    [AvaloniaFact]
    public void UnmutingAtZeroVolume_RaisesTheVolumeSoSomethingIsAudible()
    {
        var (vm, _, _, _) = Make(0, muted: true);

        vm.ToggleMuteCommand.Execute(null);

        Assert.False(vm.IsMuted);
        Assert.True(vm.Volume > 0);
    }

    [AvaloniaFact]
    public async Task Indicator_ShowsTheLevelBriefly_ThenHides()
    {
        var (vm, _, _, clock) = Make(60);
        Assert.False(vm.IsVolumeIndicatorVisible); // restoring at startup is not a user change

        vm.VolumeUpCommand.Execute(null);

        Assert.True(vm.IsVolumeIndicatorVisible);
        Assert.Equal("65%", vm.VolumeIndicatorText);
        await clock.AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.True(vm.IsVolumeIndicatorVisible); // ~1.2 s
        await clock.AdvanceAsync(TimeSpan.FromSeconds(1));
        Assert.False(vm.IsVolumeIndicatorVisible);
    }

    [AvaloniaFact]
    public async Task Indicator_StaysWhileTheUserKeepsChanging()
    {
        var (vm, _, _, clock) = Make(60);
        vm.VolumeUpCommand.Execute(null);
        await clock.AdvanceAsync(TimeSpan.FromSeconds(1));

        vm.VolumeUpCommand.Execute(null);
        await clock.AdvanceAsync(TimeSpan.FromSeconds(1)); // 2 s since the first change, 1 s since the second

        Assert.True(vm.IsVolumeIndicatorVisible);
        Assert.Equal("70%", vm.VolumeIndicatorText);
    }

    [AvaloniaFact]
    public void Indicator_SaysMutedWhileMuted_AndGlyphFollows()
    {
        var (vm, _, _, _) = Make();
        var loud = vm.VolumeGlyph;

        vm.ToggleMuteCommand.Execute(null);

        Assert.Equal("Muted", vm.VolumeIndicatorText);
        Assert.NotEqual(loud, vm.VolumeGlyph);
        Assert.True(vm.IsSilent);
    }

    [AvaloniaFact]
    public async Task Changes_AreSavedOnce_AfterTheDebounce()
    {
        var (vm, _, settings, clock) = Make(50);

        vm.VolumeUpCommand.Execute(null);
        vm.VolumeUpCommand.Execute(null);
        vm.ToggleMuteCommand.Execute(null);
        await TestCatalog.SettleAsync();
        Assert.Equal(0, settings.Saves); // not yet

        await clock.AdvanceAsync(TimeSpan.FromMilliseconds(600));
        await TestCatalog.Until(() => settings.Saves == 1);

        Assert.Equal((60, true), (settings.Volume, settings.Muted));
    }

    [AvaloniaFact]
    public async Task Startup_DoesNotWriteSettings()
    {
        var (_, _, settings, clock) = Make(50);

        await TestCatalog.SettleAsync();
        clock.Advance(TimeSpan.FromSeconds(5));
        await TestCatalog.SettleAsync();

        Assert.Equal(0, settings.Saves);
    }

    [AvaloniaFact]
    public void Flush_SavesAPendingChangeImmediately()
    {
        var (vm, _, settings, _) = Make(50);
        vm.VolumeDownCommand.Execute(null);

        vm.FlushAudioSettings();

        Assert.Equal((45, false), (settings.Volume, settings.Muted));
        vm.FlushAudioSettings();
        Assert.Equal(1, settings.Saves); // nothing pending the second time
    }

    [AvaloniaFact]
    public async Task SaveFailure_DoesNotCrash()
    {
        var player = new FakePlayer();
        var clock = new TestClock();
        var vm = new PlayerViewModel(player, null, new ThrowingSettings(), clock);

        vm.VolumeUpCommand.Execute(null);
        await clock.AdvanceAsync(TimeSpan.FromSeconds(1));
        await TestCatalog.SettleAsync();

        Assert.Equal(100, vm.Volume);
    }

    private sealed class ThrowingSettings : IAudioSettings
    {
        public int Volume => 100;

        public bool Muted => false;

        public void SaveAudio(int volume, bool muted) => throw new IOException("disk full");
    }

    // ----- persistence round trip ----------------------------------------------------------------------------

    [Fact]
    public void ProfileStore_PersistsAudio_AcrossLaunches()
    {
        var root = Path.Combine(Path.GetTempPath(), "zapline-audio-tests", Guid.NewGuid().ToString("N"));
        var paths = new Core.AppPaths(root, false);
        paths.EnsureCreated();
        var first = ProfileStore.Load(paths, new FakeProtector());
        Assert.Equal((100, false), (first.Volume, first.Muted));

        first.SaveAudio(35, true);

        var second = ProfileStore.Load(paths, new FakeProtector());
        Assert.Equal((35, true), (second.Volume, second.Muted));
    }

    [Fact]
    public void ProfileStore_ClampsAHandEditedVolume()
    {
        var root = Path.Combine(Path.GetTempPath(), "zapline-audio-tests", Guid.NewGuid().ToString("N"));
        var paths = new Core.AppPaths(root, false);
        paths.EnsureCreated();
        File.WriteAllText(paths.SettingsFile, """{"version":1,"volume":900,"muted":true,"profiles":[]}""");

        var store = ProfileStore.Load(paths, new FakeProtector());

        Assert.Equal((100, true), (store.Volume, store.Muted));
    }

    // ----- view ----------------------------------------------------------------------------------------------

    private static async Task<(MainWindow Window, ShellViewModel Shell, FakePlayer Player, TestCatalog Cat)> Open()
    {
        var cat = await TestCatalog.CreateAsync(200, groups: 4);
        var player = new FakePlayer();
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(player, null, new FakeAudioSettings(70), TimeProvider.System),
            TestHttp.Client(), TimeProvider.System,
            new LiveTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(5)));
        var window = new MainWindow { DataContext = shell, Width = 1360, Height = 820 };
        window.Show();
        await shell.StartAsync();
        await TestCatalog.Until(() => shell.Live is null || !shell.Live.IsListLoading);
        Dispatcher.UIThread.RunJobs();
        return (window, shell, player, cat);
    }

    private static T Find<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().First(c => c.Name == name);

    [AvaloniaFact]
    public async Task Overlay_HasAMuteButtonAndABoundSlider()
    {
        var (window, shell, _, cat) = await Open();
        using var _c = cat;

        var slider = Find<Slider>(window, "VolumeSlider");
        var mute = Find<Button>(window, "MuteButton");

        Assert.Equal((0d, 100d), (slider.Minimum, slider.Maximum));
        Assert.Equal(110, slider.Width);
        Assert.Equal(70, slider.Value);
        shell.Player.Volume = 30;
        Assert.Equal(30, slider.Value);
        slider.Value = 85;
        Assert.Equal(85, shell.Player.Volume);
        Assert.Same(shell.Player.ToggleMuteCommand, mute.Command);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Keys_M_Plus_Minus_AndNumpad_ChangeAudio_DigitsStayChannelNumbers()
    {
        var (window, shell, player, cat) = await Open();
        using var _c = cat;
        var vol = shell.Player;

        window.KeyPressQwerty(PhysicalKey.M, RawInputModifiers.None);
        Assert.True(vol.IsMuted);
        window.KeyPressQwerty(PhysicalKey.Equal, RawInputModifiers.None); // the = / + key
        Assert.False(vol.IsMuted);
        Assert.Equal(75, vol.Volume);
        window.KeyPressQwerty(PhysicalKey.NumPadAdd, RawInputModifiers.None);
        Assert.Equal(80, vol.Volume);
        window.KeyPressQwerty(PhysicalKey.Minus, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.NumPadSubtract, RawInputModifiers.None);
        Assert.Equal(70, vol.Volume);
        Assert.NotEmpty(player.Volumes);

        window.KeyPressQwerty(PhysicalKey.Digit5, RawInputModifiers.None);
        Assert.Equal(70, vol.Volume);
        Assert.Equal("5", shell.Live!.NumberEntry.Text);
        window.Close();
    }

    [AvaloniaFact]
    public async Task Keys_AreIgnoredWhileTyping()
    {
        var (window, shell, _, cat) = await Open();
        using var _c = cat;
        var filter = window.GetVisualDescendants().OfType<TextBox>().First(t => t.IsEffectivelyVisible);
        filter.Focus();

        window.KeyPressQwerty(PhysicalKey.M, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.Minus, RawInputModifiers.None);

        Assert.False(shell.Player.IsMuted);
        Assert.Equal(70, shell.Player.Volume);
        window.Close();
    }

    [AvaloniaFact]
    public async Task MouseWheel_OverTheVideo_ChangesTheVolume()
    {
        var (window, shell, _, cat) = await Open();
        using var _c = cat;
        var host = Find<Grid>(window, "VideoHost");
        host.IsVisible = true;
        var point = host.TranslatePoint(new Avalonia.Point(10, 10), window) ?? default;

        window.MouseWheel(point, new Avalonia.Vector(0, 1));
        Assert.Equal(75, shell.Player.Volume);
        window.MouseWheel(point, new Avalonia.Vector(0, -1));
        window.MouseWheel(point, new Avalonia.Vector(0, -1));
        Assert.Equal(65, shell.Player.Volume);
        window.Close();
    }
}
