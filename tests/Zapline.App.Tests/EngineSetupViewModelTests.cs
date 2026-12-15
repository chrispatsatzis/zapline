using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core.Engine;

namespace Zapline.App.Tests;

public sealed class EngineSetupViewModelTests
{
    internal static readonly EnginePin Libmpv = new("libmpv", "https://engine.test/a.7z", "a.7z", new string('a', 64), "libmpv-2.dll",
        "libmpv-2.dll", "libmpv.sha256", null, EngineArchive.SevenZip);

    internal static EngineSetupViewModel Create(Func<IProgress<EngineProgress>, CancellationToken, Task> install,
        EngineSetupMode mode = EngineSetupMode.Missing, Action? openLogs = null) => new(mode, install, openLogs ?? (() => { }));

    [AvaloniaFact]
    public void Missing_StartsWithD3sExplanation()
    {
        var vm = Create((_, _) => Task.CompletedTask);

        Assert.Equal(EngineSetupState.Ready, vm.State);
        Assert.Equal(EngineSetupViewModel.MissingHeading, vm.Heading);
        Assert.Contains("shinchiro", vm.Body, StringComparison.Ordinal);
        Assert.Contains("LunarG", vm.Body, StringComparison.Ordinal);
        Assert.Contains("SHA-256", vm.Body, StringComparison.Ordinal);
        Assert.Equal("Download", vm.DownloadLabel);
        Assert.False(vm.ShowOpenLogs);
        Assert.False(vm.IsWorking);
    }

    [AvaloniaFact]
    public async Task Download_ShowsProgress_ThenCompletesOnce()
    {
        var gate = new TaskCompletionSource();
        var calls = 0;
        var vm = Create(async (progress, ct) =>
        {
            calls++;
            progress.Report(new EngineProgress(Libmpv, EngineStage.Downloading, 5_000_000, 10_000_000));
            await gate.Task.WaitAsync(ct);
        });
        var completed = 0;
        vm.Completed += () => completed++;

        var run = vm.DownloadCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => vm.ProgressValue > 0);
        Assert.True(vm.IsWorking);
        Assert.Equal(50, vm.ProgressValue, 3);
        Assert.StartsWith("Downloading libmpv… ", vm.StatusText, StringComparison.Ordinal);

        gate.SetResult();
        await run;
        Assert.Equal(1, calls);
        Assert.Equal(1, completed);
        Assert.Equal(100, vm.ProgressValue);
    }

    [AvaloniaFact]
    public async Task Failure_ShowsTheInstallersMessage_AndTryAgainInstalls()
    {
        var calls = 0;
        const string message = "Zapline couldn't reach the download server. Check your internet connection and try again.";
        var vm = Create((_, _) => calls++ == 0
            ? Task.FromException(new EngineInstallException(EngineFailure.Network, message))
            : Task.CompletedTask);
        var completed = 0;
        vm.Completed += () => completed++;

        await vm.DownloadCommand.ExecuteAsync(null);
        Assert.Equal(EngineSetupState.Failed, vm.State);
        Assert.Equal(message, vm.ErrorText);
        Assert.Equal("Try again", vm.DownloadLabel);
        Assert.True(vm.ShowOpenLogs);

        await vm.DownloadCommand.ExecuteAsync(null);
        Assert.Equal(1, completed);
        Assert.Null(vm.ErrorText);
    }

    [AvaloniaFact]
    public async Task UnexpectedFailure_ShowsAFixedMessage()
    {
        var vm = Create((_, _) => Task.FromException(new InvalidOperationException("secret detail")));

        await vm.DownloadCommand.ExecuteAsync(null);

        Assert.Equal(EngineSetupViewModel.UnexpectedError, vm.ErrorText);
    }

    [AvaloniaFact]
    public async Task Cancel_GoesBackWithoutAnError()
    {
        var vm = Create((_, ct) => Task.Delay(Timeout.Infinite, ct));
        var completed = 0;
        vm.Completed += () => completed++;

        var run = vm.DownloadCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => vm.IsWorking);
        vm.CancelCommand.Execute(null);
        await run;

        Assert.Equal(EngineSetupState.Ready, vm.State);
        Assert.Null(vm.ErrorText);
        Assert.Equal(0, completed);
    }

    [AvaloniaFact]
    public async Task Quit_CancelsAndAsksToQuit()
    {
        var token = CancellationToken.None;
        var vm = Create((_, ct) =>
        {
            token = ct;
            return Task.Delay(Timeout.Infinite, ct);
        });
        var quit = 0;
        vm.QuitRequested += () => quit++;

        var run = vm.DownloadCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => vm.IsWorking);
        vm.QuitCommand.Execute(null);
        await run;

        Assert.Equal(1, quit);
        Assert.True(token.IsCancellationRequested);
    }

    [AvaloniaFact]
    public async Task CannotLoad_OffersDownloadAgainAndLogs_AndStaysThereIfItStillFails()
    {
        var opened = 0;
        var vm = Create((_, _) => Task.CompletedTask, EngineSetupMode.CannotLoad, () => opened++);
        Assert.Equal(EngineSetupState.CannotLoad, vm.State);
        Assert.Equal(EngineSetupViewModel.CannotLoadHeading, vm.Heading);
        Assert.Equal("Download again", vm.DownloadLabel);
        Assert.True(vm.ShowOpenLogs);
        vm.OpenLogsCommand.Execute(null);
        Assert.Equal(1, opened);

        vm.Completed += vm.ShowCannotLoad; // what App does when the player still can't be created
        await vm.DownloadCommand.ExecuteAsync(null);

        Assert.Equal(EngineSetupState.CannotLoad, vm.State);
        Assert.Equal(EngineSetupViewModel.StillCannotLoad, vm.ErrorText);
    }

    [AvaloniaFact]
    public void MacOS_ExplainsZaplinesOwnBuild_AndMacOSsLoadFailure()
    {
        var vm = new EngineSetupViewModel(EngineSetupMode.Missing, (_, _) => Task.CompletedTask, () => { }, macOS: true);

        Assert.Equal(EngineSetupViewModel.MissingHeading, vm.Heading);
        Assert.Equal(EngineSetupViewModel.MacMissingText, vm.Body);
        Assert.Contains("IINA", vm.Body, StringComparison.Ordinal);
        Assert.Contains("SHA-256", vm.Body, StringComparison.Ordinal);

        vm.ShowCannotLoad();
        Assert.Equal(EngineSetupViewModel.CannotLoadHeading, vm.Heading);
        Assert.Equal(EngineSetupViewModel.MacCannotLoadText, vm.Body);
        Assert.StartsWith("macOS", vm.Body, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task LateProgress_AfterTheInstall_ChangesNothing()
    {
        IProgress<EngineProgress>? kept = null;
        var vm = Create((progress, _) =>
        {
            kept = progress;
            return Task.CompletedTask;
        });

        await vm.DownloadCommand.ExecuteAsync(null);
        var status = vm.StatusText;
        kept!.Report(new EngineProgress(Libmpv, EngineStage.Downloading, 1, 10));
        await TestCatalog.SettleAsync();

        Assert.Equal(status, vm.StatusText);
        Assert.Equal(100, vm.ProgressValue);
    }
}
