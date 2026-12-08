using System.Diagnostics;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.Input;
using Zapline.App.Services;
using Zapline.Core.Models;
using Zapline.Core.Profiles;

namespace Zapline.App.ViewModels;

public sealed partial class ShellViewModel
{
    private SettingsViewModel? _settings;

    [RelayCommand]
    private async Task ShowSettingsAsync()
    {
        LeaveLiveForLibrary(); // D13
        var page = _settings ??= new SettingsViewModel(this, _store, _sync, _http, _time, _store.Paths, OpenFolder);
        CurrentPage = page;
        if (_store.Active is { } active)
        {
            await LoadGuideSettingsAsync(active); // the shared GuideSettingsPanel shows this profile's values (Task 14)
        }

        await page.RefreshAsync();
    }

    private static void OpenFolder(string path)
    {
        try
        {
            var start = OperatingSystem.IsMacOS()
                ? new ProcessStartInfo("/usr/bin/open") { ArgumentList = { path } } // Finder
                : new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true };
            Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ErrorLog.Write("Opening a folder", ex);
        }
    }

    /// <summary>
    /// Settings → Delete. One path for every delete. The settings write comes first, so a failure leaves everything open and shows
    /// its text. Then, for the active source, the overlay closes and the search indexer stops (it must not touch the database being
    /// removed), the source closes (pages, sync, DB), and only then do the files go, off the UI thread. Returns an error text, or null.
    /// </summary>
    public async Task<string?> DeleteProfileAsync(string id)
    {
        var wasActive = _store.Active?.Id == id;
        string? failure = null;
        try
        {
            await Task.Run(() => _store.Remove(id, deleteFiles: false)); // writes settings.json: off the UI thread
        }
        catch (SettingsReadOnlyException ex)
        {
            failure = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            failure = "Couldn't delete the source. Check that Zapline can write to its data folder.";
        }

        if (_store.Profiles.Any(p => p.Id == id))
        {
            return failure ?? "Couldn't delete the source."; // nothing changed: Live, the library and search stay as they are
        }

        if (wasActive)
        {
            await StopSearchIndexAsync(); // closes Search, stops and disposes this profile's indexer
            CloseLibrary();
            DisposeLive();
            CancelRunningSync();
            CancelBackground();
            Player.Stop();
        }

        if (failure is null)
        {
            await Task.Run(() => _sync.DeleteProfileDataAsync(id)); // WAL checkpoint, writer wait and file deletes: not on the UI thread
        }

        RefreshProfiles();
        if (wasActive)
        {
            // ProfileStore.Remove already moved the active source to the first one left.
            if (_store.Active is { } next)
            {
                await OpenLiveAsync(next);
                StartRefreshTimer(next);
                await ShowSettingsAsync();
            }
            else
            {
                _settings = null;
                ShowOnboarding();
            }
        }

        if (failure is not null && _settings is { } page)
        {
            page.Message = failure;
        }

        return failure;
    }

    /// <summary>A category came back: Live reloads its category list now; the library pages read it on next open.</summary>
    internal async Task OnCategoryUnhiddenAsync(string kind)
    {
        if (kind == ItemKind.Live && _live is { } live)
        {
            await live.ReloadAsync(); // keeps the category and channel Live had selected
        }
    }

    /// <summary>
    /// After Edit: the name shows in the title bar. An edit of the active source that Live, the library, the details or the
    /// refresh timer captured (server, user-agent, format, interval, file, account) reopens the source like a switch does, keeping
    /// Live's category and channel; a changed connection then syncs in the background, so Save returns at once.
    /// </summary>
    internal async Task OnSourceEditedAsync(Profile original, Profile updated, bool connectionChanged)
    {
        RefreshProfiles();
        if (_store.Active?.Id != updated.Id)
        {
            return;
        }

        ActiveProfileName = updated.Name;
        var captured = connectionChanged || original.XtreamServer != updated.XtreamServer || original.UserAgent != updated.UserAgent
                       || original.LiveFormat != updated.LiveFormat || original.RefreshHours != updated.RefreshHours
                       || original.M3uFilePath != updated.M3uFilePath;
        if (!captured || _store.Active is not { } fresh)
        {
            return;
        }

        var category = _live?.SelectedCategory?.Key;
        var channel = _live?.SelectedChannel?.Key;
        var resume = _stoppedLiveKey; // D13: Live resumes after the edit; the reopen below would forget it
        DisposeLive();
        if (connectionChanged)
        {
            CancelRunningSync(); // a sync of the old connection must not keep running, nor block the new one
        }

        await OpenLiveAsync(fresh, category, channel);
        StartRefreshTimer(fresh);
        _stoppedLiveKey = resume;
        await ShowSettingsAsync();
        if (connectionChanged)
        {
            Forget(RunSyncAsync(fresh, manual: true));
        }
    }
}
