using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Player;

namespace Zapline.App.Tests;

public sealed class StatsViewModelTests
{
    [AvaloniaFact]
    public async Task PollsOnlyWhileVisible()
    {
        var player = new FakePlayer();
        var vm = new StatsViewModel(player, () => "1 Test", TimeSpan.FromMilliseconds(20));

        await Task.Delay(80);
        Assert.Equal(0, player.StatsCalls);

        vm.IsVisible = true;
        await TestCatalog.Until(() => player.StatsCalls >= 3);
        vm.IsVisible = false;
        await Task.Delay(60);
        var after = player.StatsCalls;
        await Task.Delay(100);
        Assert.Equal(after, player.StatsCalls);
    }

    [AvaloniaFact]
    public async Task Samples_AppendAndDropsAreDeltas()
    {
        var player = new FakePlayer();
        var vm = new StatsViewModel(player, () => null, TimeSpan.FromMilliseconds(20));
        await player.RaiseAsync(new PlayerStatus(PlayerState.Playing));
        player.Stats = PlaybackStats.Empty(new PlayerStatus(PlayerState.Playing)) with { VoFrameDrops = 10, CacheDurationSeconds = 5 };

        vm.IsVisible = true;
        await TestCatalog.Until(() => vm.Polls >= 1);
        player.Stats = player.Stats with { VoFrameDrops = 13, DecoderFrameDrops = 1 };
        await TestCatalog.Until(() => vm.Polls >= 3);
        vm.IsVisible = false;

        var drops = vm.Drops.ToArray();
        Assert.Equal(0, drops[0]);
        Assert.Contains(4.0, drops);
        Assert.Equal(5, vm.BufferHealth.Last);
        Assert.Equal("5.0 s", vm.BufferHealthText);
        Assert.Contains(vm.Rows, r => r.Label == "Player state" && r.Value == "Playing");
    }

    [AvaloniaFact]
    public void Toggle_FlipsVisibility()
    {
        var vm = new StatsViewModel(new FakePlayer(), () => null);
        vm.ToggleCommand.Execute(null);
        Assert.True(vm.IsVisible);
        vm.ToggleCommand.Execute(null);
        Assert.False(vm.IsVisible);
    }

    [AvaloniaFact]
    public async Task HostHidden_StopsPolling_AndResumeResetsHistory()
    {
        var player = new FakePlayer();
        var vm = new StatsViewModel(player, () => null, TimeSpan.FromMilliseconds(20));
        vm.IsVisible = true;
        await TestCatalog.Until(() => player.StatsCalls >= 2);

        vm.IsHostShown = false;
        await Task.Delay(60);
        var after = player.StatsCalls;
        await Task.Delay(100);
        Assert.Equal(after, player.StatsCalls);

        vm.BufferHealth.Add(99);
        vm.IsHostShown = true;
        Assert.DoesNotContain(99.0, vm.BufferHealth.ToArray());
        await TestCatalog.Until(() => player.StatsCalls > after);
    }

    [AvaloniaFact]
    public async Task DropCounterReset_UsesCurrentValueAsDelta()
    {
        var player = new FakePlayer();
        var vm = new StatsViewModel(player, () => null, TimeSpan.FromMilliseconds(20));
        player.Stats = PlaybackStats.Empty(new PlayerStatus(PlayerState.Playing)) with { VoFrameDrops = 100 };
        vm.IsVisible = true;
        await TestCatalog.Until(() => vm.Polls >= 1);
        player.Stats = player.Stats with { VoFrameDrops = 3 };
        await TestCatalog.Until(() => vm.Drops.ToArray().Contains(3.0));
        vm.IsVisible = false;
    }

    [AvaloniaFact]
    public void CopyText_MasksKnownSecrets()
    {
        var vm = new StatsViewModel(new FakePlayer(), () => "ch", TimeSpan.FromMilliseconds(20))
        {
            Secrets = () => ["hunter22"],
        };
        vm.Rows.Add(new StatRowItem(new Zapline.App.Stats.StatRow("Stream", "URL", "http://h/s?foo=1 hunter22")));
        Assert.DoesNotContain("hunter22", vm.CopyText);
    }
}
