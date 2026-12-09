using Avalonia.Headless.XUnit;
using Zapline.App.Services;
using Zapline.App.ViewModels;
using Zapline.Core;
using Zapline.Core.Profiles;

namespace Zapline.App.Tests;

public sealed class UpdatesViewModelTests
{
    private static ProfileStore Store(out AppPaths paths)
    {
        paths = new AppPaths(Path.Combine(Path.GetTempPath(), "zapline-app-tests", Guid.NewGuid().ToString("N")), false);
        paths.EnsureCreated();
        return ProfileStore.Load(paths, new FakeProtector());
    }

    private static (UpdatesViewModel Vm, FakeUpdater Updater, TestClock Clock, ProfileStore Store) Create(
        FakeUpdater? updater = null, bool checkOnStart = true, List<string>? opened = null)
    {
        var store = Store(out _);
        if (!checkOnStart)
        {
            store.SetUpdates(new UpdateSettings(CheckOnStart: false));
        }

        var fake = updater ?? new FakeUpdater();
        var clock = new TestClock();
        return (new UpdatesViewModel(() => fake, store, clock, openUrl: url => opened?.Add(url)), fake, clock, store);
    }

    private static async Task<(UpdatesViewModel Vm, FakeUpdater Updater)> AvailableAsync(FakeUpdater? updater = null)
    {
        var (vm, fake, _, _) = Create(updater ?? new FakeUpdater { Next = FakeUpdater.Update }, checkOnStart: false);
        await vm.InitializeAsync();
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal(UpdateState.Available, vm.State);
        return (vm, fake);
    }

    private static async Task<(UpdatesViewModel Vm, FakeUpdater Updater)> ReadyAsync()
    {
        var (vm, fake) = await AvailableAsync();
        await vm.DownloadCommand.ExecuteAsync(null);
        Assert.Equal(UpdateState.Ready, vm.State);
        return (vm, fake);
    }

    [AvaloniaFact]
    public async Task Unsupported_SaysSo_AndNeverChecks()
    {
        var (vm, fake, clock, _) = Create(new FakeUpdater { IsSupported = false, Next = FakeUpdater.Update });

        await vm.InitializeAsync();
        clock.Advance(TimeSpan.FromMinutes(5));
        await TestCatalog.SettleAsync();

        Assert.Equal(UpdateState.Unsupported, vm.State);
        Assert.Equal(UpdatesViewModel.UnsupportedText, vm.StatusText);
        Assert.False(vm.CheckCommand.CanExecute(null));
        Assert.Equal(0, fake.Checks);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [AvaloniaFact]
    public async Task QuietCheck_After30Seconds_ShowsTheNotice_AndDownloadsNothing()
    {
        var (vm, fake, clock, _) = Create(new FakeUpdater { Next = FakeUpdater.Update });

        var init = vm.InitializeAsync();
        await clock.WaitForTimersAsync();
        clock.Advance(TimeSpan.FromSeconds(29));
        await TestCatalog.SettleAsync();
        Assert.Equal(0, fake.Checks);
        Assert.False(vm.IsNoticeVisible);

        clock.Advance(TimeSpan.FromSeconds(1));
        await init;

        Assert.Equal(1, fake.Checks);
        Assert.Equal(UpdateState.Available, vm.State);
        Assert.True(vm.IsNoticeVisible);
        Assert.Equal("Zapline 0.2.1 is available", vm.NoticeText);
        Assert.Equal(0, fake.Downloads); // decision 4: nothing downloads before the user says so
    }

    [AvaloniaFact]
    public async Task CheckOnStartOff_NoQuietCheck_ButTheButtonChecks()
    {
        var (vm, fake, clock, _) = Create(new FakeUpdater(), checkOnStart: false);
        Assert.False(vm.CheckOnStart);

        await vm.InitializeAsync();
        clock.Advance(TimeSpan.FromMinutes(5));
        await TestCatalog.SettleAsync();
        Assert.Equal(0, fake.Checks);
        Assert.Equal(UpdateState.Idle, vm.State);

        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal(1, fake.Checks);
        Assert.Equal(UpdateState.UpToDate, vm.State);
        Assert.Equal(UpdatesViewModel.UpToDateText, vm.StatusText);
    }

    [AvaloniaFact]
    public async Task TurningTheToggleOff_DuringTheDelay_SkipsTheQuietCheck()
    {
        var (vm, fake, clock, _) = Create(new FakeUpdater { Next = FakeUpdater.Update });

        var init = vm.InitializeAsync();
        await clock.WaitForTimersAsync();
        vm.CheckOnStart = false;
        vm.CheckOnStart = true;
        clock.Advance(TimeSpan.FromSeconds(30));
        await init;
        await vm.SettingsSave;

        Assert.Equal(0, fake.Checks);
    }

    [AvaloniaFact]
    public async Task QuietFailure_IsSilent()
    {
        var (vm, fake, clock, _) = Create(new FakeUpdater { CheckError = new HttpRequestException("offline") });

        var init = vm.InitializeAsync();
        await clock.WaitForTimersAsync();
        clock.Advance(TimeSpan.FromSeconds(30));
        await init;

        Assert.Equal(1, fake.Checks);
        Assert.Equal(UpdateState.Idle, vm.State);
        Assert.Null(vm.StatusText);
        Assert.False(vm.IsNoticeVisible);
    }

    [AvaloniaFact]
    public async Task ManualFailure_SaysSo()
    {
        var (vm, _, _, _) = Create(new FakeUpdater { CheckError = new HttpRequestException("offline") }, checkOnStart: false);
        await vm.InitializeAsync();

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(UpdateState.Failed, vm.State);
        Assert.Equal(UpdatesViewModel.CheckFailedText, vm.StatusText);
        Assert.True(vm.CheckCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task Download_ShowsProgress_ThenReady_AndRestartAppliesOnce()
    {
        var gate = new TaskCompletionSource();
        var (vm, fake) = await AvailableAsync(new FakeUpdater { Next = FakeUpdater.Update, DownloadGate = gate });
        var shutdowns = 0;
        vm.ShutdownRequested += () => shutdowns++;

        var download = vm.DownloadCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => vm.ProgressPercent == 40);
        Assert.Equal(UpdateState.Downloading, vm.State);
        Assert.Equal("Downloading Zapline 0.2.1… 40 %", vm.NoticeText);
        gate.SetResult();
        await download;

        Assert.Equal(UpdateState.Ready, vm.State);
        Assert.Equal("Zapline 0.2.1 is ready", vm.NoticeText);
        Assert.True(vm.RestartCommand.CanExecute(null));

        await vm.RestartCommand.ExecuteAsync(null);
        vm.ApplyPendingOnExit(); // the Exit handler that follows the shutdown

        Assert.Equal([(FakeUpdater.Update, true)], fake.Applied);
        Assert.Equal(1, shutdowns);
    }

    [AvaloniaFact]
    public async Task Ready_WithoutRestart_AppliesSilentlyOnExit_Once()
    {
        var (vm, fake) = await ReadyAsync();

        vm.ApplyPendingOnExit();
        vm.ApplyPendingOnExit();

        Assert.Equal([(FakeUpdater.Update, false)], fake.Applied);
    }

    [AvaloniaFact]
    public async Task NothingDownloaded_NothingApplied()
    {
        var (vm, fake) = await AvailableAsync();

        vm.ApplyPendingOnExit();

        Assert.Empty(fake.Applied);
        Assert.False(vm.RestartCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task NotNow_HidesTheNotice_AndKeepsTheUpdate()
    {
        var (vm, _) = await AvailableAsync();
        Assert.True(vm.IsNoticeVisible);

        vm.NotNowCommand.Execute(null);

        Assert.False(vm.IsNoticeVisible);
        Assert.Equal(UpdateState.Available, vm.State);
        Assert.True(vm.DownloadCommand.CanExecute(null)); // About still offers it
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelDownload_GoesBackToAvailable(bool completeAfterCancel)
    {
        var gate = new TaskCompletionSource();
        var (vm, fake) = await AvailableAsync(new FakeUpdater
        {
            Next = FakeUpdater.Update,
            DownloadGate = gate,
            CompleteAfterCancel = completeAfterCancel,
        });

        var download = vm.DownloadCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => vm.State == UpdateState.Downloading);
        vm.CancelDownloadCommand.Execute(null);
        gate.SetResult();
        await download;

        Assert.Equal(1, fake.DiscardedDownloads);
        Assert.Equal(UpdateState.Available, vm.State);
        Assert.Equal("Download", vm.DownloadLabel);
        Assert.Equal("Zapline 0.2.1 is available", vm.NoticeText);
    }

    [AvaloniaFact]
    public async Task DownloadFailure_OffersTryAgain()
    {
        var (vm, fake) = await AvailableAsync(new FakeUpdater { Next = FakeUpdater.Update, DownloadError = new HttpRequestException("reset") });

        await vm.DownloadCommand.ExecuteAsync(null);

        Assert.Equal(UpdateState.Available, vm.State);
        Assert.Equal("Try again", vm.DownloadLabel);
        Assert.Equal("Couldn't download Zapline 0.2.1", vm.NoticeText);
        Assert.Equal(UpdatesViewModel.DownloadFailedText, vm.StatusText);

        fake.DownloadError = null;
        await vm.DownloadCommand.ExecuteAsync(null);
        Assert.Equal(UpdateState.Ready, vm.State);
    }

    [AvaloniaFact]
    public async Task Toggle_IsSaved_OffTheUiThread()
    {
        var (vm, _, _, store) = Create();
        Assert.True(vm.CheckOnStart);

        var uiThread = Environment.CurrentManagedThreadId;
        var saved = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        store.Changed += () => saved.TrySetResult(Environment.CurrentManagedThreadId);
        vm.CheckOnStart = false;
        Assert.NotEqual(uiThread, await saved.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.False(ProfileStore.Load(store.Paths, new FakeProtector()).Updates.CheckOnStart);
    }

    [AvaloniaFact]
    public async Task WhatsNew_OpensTheReleasePage()
    {
        var opened = new List<string>();
        var (vm, _, _, _) = Create(new FakeUpdater { Next = FakeUpdater.Update }, checkOnStart: false, opened: opened);
        await vm.InitializeAsync();
        await vm.CheckCommand.ExecuteAsync(null);

        vm.OpenReleaseNotesCommand.Execute(null);

        Assert.Equal(["https://github.com/chrispatsatzis/zapline/releases/tag/v0.2.1"], opened);
    }

    [AvaloniaFact]
    public async Task Disposed_DuringTheDelay_NeverChecks()
    {
        var (vm, fake, clock, _) = Create(new FakeUpdater { Next = FakeUpdater.Update });

        var init = vm.InitializeAsync();
        await clock.WaitForTimersAsync();
        vm.Dispose();
        clock.Advance(TimeSpan.FromSeconds(30));
        await init;

        Assert.Equal(0, fake.Checks);
    }
}
