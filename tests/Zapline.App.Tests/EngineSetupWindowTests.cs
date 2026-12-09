using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.ViewModels;
using Zapline.App.Views;
using Zapline.Core.Engine;

namespace Zapline.App.Tests;

public sealed class EngineSetupWindowTests
{
    private static T Named<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static EngineSetupWindow Show(EngineSetupViewModel vm)
    {
        var window = new EngineSetupWindow { DataContext = vm };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    [AvaloniaFact]
    public void Ready_TabsToDownloadBeforeQuit()
    {
        var window = Show(EngineSetupViewModelTests.Create((_, _) => Task.CompletedTask));

        window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Assert.Same(Named<Button>(window, "EngineDownloadButton"), window.FocusManager?.GetFocusedElement());
        window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
        Assert.Same(Named<Button>(window, "EngineQuitButton"), window.FocusManager?.GetFocusedElement());

        window.Close();
    }

    [AvaloniaFact]
    public void Ready_ShowsTheExplanation_DownloadAndQuit()
    {
        var window = Show(EngineSetupViewModelTests.Create((_, _) => Task.CompletedTask));

        Assert.NotNull(window.Icon);
        Assert.Equal(EngineSetupViewModel.MissingHeading, Named<TextBlock>(window, "EngineHeading").Text);
        Assert.Equal(EngineSetupViewModel.MissingText, Named<TextBlock>(window, "EngineExplanation").Text);
        Assert.True(Named<Button>(window, "EngineDownloadButton").IsEffectivelyVisible);
        Assert.True(Named<Button>(window, "EngineQuitButton").IsEffectivelyVisible);
        Assert.False(Named<Button>(window, "EngineCancelButton").IsEffectivelyVisible);
        Assert.False(Named<Button>(window, "EngineOpenLogsButton").IsEffectivelyVisible);
        foreach (var button in window.GetVisualDescendants().OfType<Button>())
        {
            Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(button)), button.Name);
        }

        window.Close();
    }

    [AvaloniaFact]
    public async Task Working_ShowsDeterminateProgress_AndOnlyCancel()
    {
        var gate = new TaskCompletionSource();
        var vm = EngineSetupViewModelTests.Create(async (progress, ct) =>
        {
            progress.Report(new EngineProgress(EngineSetupViewModelTests.Libmpv, EngineStage.Downloading, 1_000_000, 4_000_000));
            await gate.Task.WaitAsync(ct);
        });
        var window = Show(vm);

        var run = vm.DownloadCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => vm.ProgressValue > 0);
        Dispatcher.UIThread.RunJobs();

        var bar = Named<ProgressBar>(window, "EngineProgress");
        Assert.True(bar.IsEffectivelyVisible);
        Assert.False(bar.IsIndeterminate);
        Assert.Equal(25, bar.Value, 3);
        Assert.True(Named<Button>(window, "EngineCancelButton").IsEffectivelyVisible);
        Assert.False(Named<Button>(window, "EngineDownloadButton").IsEffectivelyVisible);
        Assert.False(Named<Button>(window, "EngineQuitButton").IsEffectivelyVisible);
        Assert.StartsWith("Downloading libmpv", Named<TextBlock>(window, "EngineStatus").Text, StringComparison.Ordinal);

        gate.SetResult();
        await run;
        window.Close();
    }

    [AvaloniaFact]
    public async Task Failure_ShowsTheError_TryAgainAndOpenLogs()
    {
        var vm = EngineSetupViewModelTests.Create((_, _) =>
            Task.FromException(new EngineInstallException(EngineFailure.HttpStatus, "The download server answered with an error (HTTP 404). Try again later.")));
        var window = Show(vm);

        await vm.DownloadCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        Assert.Contains("HTTP 404", Named<TextBlock>(window, "EngineError").Text, StringComparison.Ordinal);
        Assert.True(Named<TextBlock>(window, "EngineError").IsEffectivelyVisible);
        Assert.Equal("Try again", Named<Button>(window, "EngineDownloadButton").Content);
        Assert.True(Named<Button>(window, "EngineOpenLogsButton").IsEffectivelyVisible);
        window.Close();
    }

    [AvaloniaFact]
    public void CannotLoad_ShowsD4sTexts()
    {
        var window = Show(EngineSetupViewModelTests.Create((_, _) => Task.CompletedTask, EngineSetupMode.CannotLoad));

        Assert.Equal(EngineSetupViewModel.CannotLoadHeading, Named<TextBlock>(window, "EngineHeading").Text);
        Assert.Equal("Download again", Named<Button>(window, "EngineDownloadButton").Content);
        Assert.True(Named<Button>(window, "EngineOpenLogsButton").IsEffectivelyVisible);
        window.Close();
    }
}
