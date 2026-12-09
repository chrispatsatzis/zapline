using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Zapline.App.Views;
using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core.Models;
using Zapline.Core.Profiles;

namespace Zapline.App.Tests;

public sealed class SettingsSectionsTests
{
    [AvaloniaFact]
    public async Task Playback_SavesAtOnce()
    {
        var (lib, page, _) = await SettingsViewModelTests.Open();
        using var _l = lib;
        page.HardwareDecoding = false;
        page.BufferMegabytes = 128;
        await TestCatalog.Until(() => lib.Cat.Store.Playback == new PlaybackSettings(false, 128));
        Assert.Equal("Changes apply the next time Zapline starts.", page.PlaybackNote);
    }

    [AvaloniaFact]
    public async Task Deinterlace_Persists_AndReachesThePlayerAtOnce()
    {
        var (lib, page, _) = await SettingsViewModelTests.Open();
        using var _l = lib;
        Assert.True(page.DeinterlaceAuto);
        Assert.Equal(0, page.DeinterlaceIndex);
        Assert.Empty(lib.Player.Deinterlaces); // loading the stored value is not a change

        page.DeinterlaceIndex = 1;
        await TestCatalog.Until(() => !lib.Cat.Store.Playback.Deinterlace);
        Assert.Equal([false], lib.Player.Deinterlaces);
        Assert.Contains("immediately", page.DeinterlaceNote);

        page.DeinterlaceIndex = 0;
        await TestCatalog.Until(() => lib.Cat.Store.Playback.Deinterlace);
        Assert.Equal([false, true], lib.Player.Deinterlaces);
    }

    [AvaloniaFact]
    public async Task EvenFilmTiming_DefaultsToAutomatic_Persists_AndReachesThePlayerAtOnce()
    {
        var (lib, page, _) = await SettingsViewModelTests.Open();
        using var _l = lib;
        Assert.True(page.EvenFilmTimingAuto);
        Assert.Equal(0, page.EvenFilmTimingIndex);
        Assert.Empty(lib.Player.EvenFilmTimings); // loading the stored value is not a change

        page.EvenFilmTimingIndex = 1;
        await TestCatalog.Until(() => !lib.Cat.Store.Playback.EvenFilmTiming);
        Assert.Equal([false], lib.Player.EvenFilmTimings);
        Assert.Contains("immediately", page.EvenFilmTimingNote);

        page.EvenFilmTimingIndex = 0;
        await TestCatalog.Until(() => lib.Cat.Store.Playback.EvenFilmTiming);
        Assert.Equal([false, true], lib.Player.EvenFilmTimings);
    }

    [AvaloniaFact]
    public async Task DefaultUserAgent_SavesOncePerPause_NotPerKeystroke()
    {
        var (lib, page, _) = await SettingsViewModelTests.Open();
        using var _l = lib;
        page.DefaultUserAgent = "M";
        page.DefaultUserAgent = "My";
        page.DefaultUserAgent = "MyUA/4";
        await TestCatalog.SettleAsync();
        Assert.Null(lib.Cat.Store.Playback.DefaultUserAgent); // nothing written while typing

        await lib.Clock.AdvanceAsync(SettingsViewModel.UserAgentSaveDelay);
        await TestCatalog.Until(() => lib.Cat.Store.Playback.DefaultUserAgent == "MyUA/4");
    }

    [AvaloniaFact]
    public async Task HiddenCategories_ListsOnlyHiddenOnes_AndCanUnhide()
    {
        var (lib, page, _) = await SettingsViewModelTests.Open();
        using var _l = lib;
        await lib.Shell.Library!.SetCategoryHiddenAsync(ItemKind.Movie, "mc2", true, CancellationToken.None);
        await page.RefreshAsync();
        var row = Assert.Single(page.HiddenCategories);
        Assert.Equal("Movies", row.KindText);

        await page.UnhideCommand.ExecuteAsync(row);
        Assert.Empty(page.HiddenCategories);
    }

    [AvaloniaFact]
    public async Task ClearImageCache_ReportsWhatItFreed()
    {
        var (lib, page, _) = await SettingsViewModelTests.Open();
        using var _l = lib;
        await page.ClearImageCacheCommand.ExecuteAsync(null);
        Assert.StartsWith("Freed ", page.CacheText, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task About_ShowsVersionLicenseAndFolders_NoSecrets()
    {
        var (lib, page, _) = await SettingsViewModelTests.Open();
        using var _l = lib;
        Assert.False(string.IsNullOrEmpty(page.Version));
        Assert.Equal("Free software under GPL-3.0-or-later", page.License);
        Assert.Equal(lib.Cat.Paths.DataRoot, page.DataFolder);
        Assert.Equal(lib.Cat.Paths.Logs, page.LogsFolder);
        foreach (var text in SettingsViewModelTests.Strings(page))
        {
            Assert.DoesNotContain(SettingsViewModelTests.Password, text, StringComparison.Ordinal);
            Assert.DoesNotContain(SettingsViewModelTests.Username, text, StringComparison.Ordinal);
        }
    }

    [AvaloniaFact]
    public async Task About_InADevBuild_SaysUpdatesComeWithInstalledBuilds()
    {
        using var lib = await TestLibrary.CreateAsync();
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        await lib.Shell.ShowSettingsCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => lib.Shell.Updates.StatusText is not null);
        Dispatcher.UIThread.RunJobs();

        var version = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "AboutVersion");
        Assert.StartsWith("Zapline ", version.Text, StringComparison.Ordinal);
        Assert.False(window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "CheckUpdatesButton").IsEffectivelyEnabled);
        Assert.Equal(UpdatesViewModel.UnsupportedText,
            window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "UpdatesStatus").Text);
        var texts = window.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains(UpdatesViewModel.PrivacyText, texts);
        var toggle = window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => t.Name == "CheckOnStartToggle");
        Assert.True(toggle.IsChecked);
        Assert.Equal("Check for updates when Zapline starts", AutomationProperties.GetName(toggle));
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Control>(), c => ToolTip.GetTip(c) is "Updates arrive with the installer");
        window.Close();
    }

    [AvaloniaFact]
    public async Task About_WithAnUpdate_OffersDownload_ThenRestart_AndTheToggleSaves()
    {
        var updater = new FakeUpdater { Next = FakeUpdater.Update };
        using var lib = await TestLibrary.CreateAsync(updater: () => updater);
        var window = new MainWindow { DataContext = lib.Shell, Width = 1360, Height = 820 };
        window.Show();
        await lib.Shell.ShowSettingsCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => lib.Shell.Updates.State == UpdateState.Available);
        Dispatcher.UIThread.RunJobs();
        Button Named(string name) => window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);

        Assert.True(Named("AboutDownloadButton").IsEffectivelyVisible);
        Assert.False(Named("AboutRestartButton").IsEffectivelyVisible);
        await lib.Shell.Updates.DownloadCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(Named("AboutDownloadButton").IsEffectivelyVisible);
        Assert.True(Named("AboutRestartButton").IsEffectivelyVisible);

        window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t => t.Name == "CheckOnStartToggle").IsChecked = false;
        await TestCatalog.Until(() => !lib.Cat.Store.Updates.CheckOnStart);
        window.Close();
    }
}
