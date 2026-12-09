using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.App.Services;
using Zapline.Core.Profiles;

namespace Zapline.App.ViewModels;

public enum UpdateState
{
    Unsupported,
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Ready,
    Failed,
}

/// <summary>
/// User decision 4 ("Ask before downloading"), D5–D8, D11, D14. One quiet check about 30 s after start (when the setting is on),
/// a manual check in Settings → About, a notice when a newer version exists, the download only after Download, then
/// "Restart to update" or a silent apply when Zapline closes. Owned by the shell; the title-bar notice and About bind to it.
/// The updater is created on the thread pool, and all of its work runs there.
/// </summary>
public sealed partial class UpdatesViewModel : ObservableObject, IDisposable
{
    /// <summary>D7.</summary>
    public static readonly TimeSpan DefaultQuietCheckDelay = TimeSpan.FromSeconds(30);

    public const string ReleasesUrl = "https://github.com/chrispatsatzis/zapline/releases";
    public const string UnsupportedText = "Updates are available in installed builds.";
    public const string UpToDateText = "Zapline is up to date.";
    public const string CheckFailedText = "Couldn't check for updates. Check your connection and try again.";
    public const string DownloadFailedText = "Couldn't download the update. Check your connection and try again.";
    public const string ApplyFailedText = "Couldn't start the update. Close Zapline and open it again to finish updating.";

    /// <summary>Decision 4: what the update check sends, in About and the README.</summary>
    public const string PrivacyText = "Zapline only contacts GitHub to check for new versions and sends nothing about you or your library.";

    private readonly Func<IAppUpdater> _createUpdater;
    private readonly ProfileStore _store;
    private readonly TimeProvider _time;
    private readonly TimeSpan _quietCheckDelay;
    private readonly Action<string> _openUrl;
    private readonly CancellationTokenSource _life = new();
    private readonly bool _restoring;
    private IAppUpdater _updater = UnsupportedUpdater.Instance;
    private AppUpdate? _update;
    private CancellationTokenSource? _downloadCts;
    private CancellationTokenSource? _quietDelayCts;
    private Task _settingsSave = Task.CompletedTask;
    private bool _started;
    private bool _applyStarted;
    private bool _downloadFailed;

    /// <param name="createUpdater">Runs on the thread pool once (App: <see cref="VelopackUpdater.Create"/>).</param>
    /// <param name="quietCheckDelay">D7's delay; the default is 30 s (tests and the local update test shorten it).</param>
    /// <param name="openUrl">Opens the release page (App: <see cref="Launcher.OpenUrl"/>).</param>
    public UpdatesViewModel(Func<IAppUpdater> createUpdater, ProfileStore store, TimeProvider time, TimeSpan? quietCheckDelay = null,
        Action<string>? openUrl = null)
    {
        _createUpdater = createUpdater;
        _store = store;
        _time = time;
        _quietCheckDelay = quietCheckDelay ?? DefaultQuietCheckDelay;
        _openUrl = openUrl ?? Launcher.OpenUrl;
        _restoring = true;
        CheckOnStart = store.Updates.CheckOnStart; // in memory, under the store's lock: no I/O
        _restoring = false;
    }

    /// <summary>Restart to update: App shuts down through the normal lifetime (resume save, player, database checkpoint).</summary>
    public event Action? ShutdownRequested;

    internal Task SettingsSave => _settingsSave;

    internal Task PendingCloseWork => _downloadCts?.IsCancellationRequested == true && DownloadCommand.ExecutionTask is { } download
        ? Task.WhenAll(_settingsSave, download)
        : _settingsSave;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNoticeVisible), nameof(NoticeText), nameof(IsAvailable), nameof(IsDownloading), nameof(IsReady),
        nameof(DownloadLabel))]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand), nameof(DownloadCommand), nameof(RestartCommand))]
    public partial UpdateState State { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReleaseNotesUrl))]
    public partial string? AvailableVersion { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoticeText))]
    public partial int ProgressPercent { get; private set; }

    /// <summary>D6: Not now hides the notice until the next start.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNoticeVisible))]
    public partial bool IsNoticeDismissed { get; private set; }

    [ObservableProperty]
    public partial string? StatusText { get; private set; }

    /// <summary>D8: "Check for updates when Zapline starts".</summary>
    [ObservableProperty]
    public partial bool CheckOnStart { get; set; }

    public bool IsAvailable => State == UpdateState.Available;

    public bool IsDownloading => State == UpdateState.Downloading;

    public bool IsReady => State == UpdateState.Ready;

    public bool IsNoticeVisible => !IsNoticeDismissed && State is UpdateState.Available or UpdateState.Downloading or UpdateState.Ready;

    public string? NoticeText => State switch
    {
        UpdateState.Available when _downloadFailed => $"Couldn't download Zapline {AvailableVersion}",
        UpdateState.Available => $"Zapline {AvailableVersion} is available",
        UpdateState.Downloading => $"Downloading Zapline {AvailableVersion}… {ProgressPercent} %",
        UpdateState.Ready => $"Zapline {AvailableVersion} is ready",
        _ => null,
    };

    public string DownloadLabel => _downloadFailed ? "Try again" : "Download";

    /// <summary>D11: the GitHub release page of the available version.</summary>
    public string ReleaseNotesUrl => AvailableVersion is { } v ? $"{ReleasesUrl}/tag/v{v}" : ReleasesUrl;

    /// <summary>Starts <see cref="InitializeAsync"/> without waiting (the shell's <c>StartAsync</c>).</summary>
    public void Start() => _ = InitializeAsync();

    /// <summary>Creates the updater, then (D7) waits and checks once, quietly. Never throws.</summary>
    public async Task InitializeAsync()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        try
        {
            _updater = await Task.Run(_createUpdater);
        }
        catch (Exception ex)
        {
            await Task.Run(() => ErrorLog.Write("Updater", ex));
            _updater = UnsupportedUpdater.Instance;
        }

        if (_life.IsCancellationRequested)
        {
            return;
        }

        if (!_updater.IsSupported)
        {
            StatusText = UnsupportedText;
            return;
        }

        State = UpdateState.Idle;
        if (!CheckOnStart)
        {
            return;
        }

        using var delay = _quietDelayCts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        try
        {
            await Task.Delay(_quietCheckDelay, _time, delay.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            _quietDelayCts = null;
        }

        if (CheckOnStart && State == UpdateState.Idle)
        {
            await CheckCoreAsync(quiet: true);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private Task CheckAsync() => CheckCoreAsync(quiet: false);

    private bool CanCheck() => State is UpdateState.Idle or UpdateState.UpToDate or UpdateState.Failed;

    private async Task CheckCoreAsync(bool quiet)
    {
        State = UpdateState.Checking;
        StatusText = quiet ? null : "Checking for updates…";
        try
        {
            var update = await _updater.CheckAsync(_life.Token);
            if (update is null)
            {
                State = UpdateState.UpToDate;
                StatusText = UpToDateText;
                return;
            }

            _update = update;
            _downloadFailed = false;
            AvailableVersion = update.Version;
            StatusText = $"Zapline {update.Version} is available.";
            State = UpdateState.Available;
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested)
        {
            // shutting down
        }
        catch (Exception ex)
        {
            if (quiet)
            {
                await Task.Run(() => ErrorLog.Note("Update check", ex.Message)); // D7: silent, logged only
                State = UpdateState.Idle;
                StatusText = null;
            }
            else
            {
                await Task.Run(() => ErrorLog.Write("Update check", ex));
                State = UpdateState.Failed;
                StatusText = CheckFailedText;
            }
        }
    }

    [RelayCommand(CanExecute = nameof(IsAvailable))]
    private async Task DownloadAsync()
    {
        if (_update is not { } update)
        {
            return;
        }

        using var cts = _downloadCts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _downloadFailed = false;
        ProgressPercent = 0;
        StatusText = null;
        State = UpdateState.Downloading;
        try
        {
            var progress = new Progress<int>(p =>
            {
                if (State == UpdateState.Downloading)
                {
                    ProgressPercent = Math.Clamp(p, 0, 100);
                }
            });
            await _updater.DownloadAsync(update, progress, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            ProgressPercent = 100;
            StatusText = $"Zapline {update.Version} is ready. Restart Zapline to update now, or it updates when you close it.";
            State = UpdateState.Ready;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (!_life.IsCancellationRequested)
            {
                try
                {
                    await _updater.DiscardDownloadAsync(update);
                }
                catch (Exception ex)
                {
                    await Task.Run(() => ErrorLog.Write("Discarding the cancelled update", ex));
                    StatusText = "Couldn't remove the downloaded update.";
                }

                State = UpdateState.Available;
            }
        }
        catch (Exception ex)
        {
            await Task.Run(() => ErrorLog.Write("Update download", ex));
            _downloadFailed = true;
            StatusText = DownloadFailedText;
            State = UpdateState.Available;
        }
        finally
        {
            _downloadCts = null;
        }
    }

    [RelayCommand]
    private void CancelDownload() => _downloadCts?.Cancel();

    [RelayCommand]
    private void NotNow() => IsNoticeDismissed = true;

    [RelayCommand]
    private void OpenReleaseNotes() => _openUrl(ReleaseNotesUrl);

    /// <summary>Decision 4: "Restart to update". Velopack's updater waits for this process, applies, and starts the new version.</summary>
    [RelayCommand(CanExecute = nameof(IsReady))]
    private async Task RestartAsync()
    {
        if (_update is not { } update || _applyStarted)
        {
            return;
        }

        _applyStarted = true;
        try
        {
            await _settingsSave;
            await Task.Run(() => _updater.ApplyOnExit(update, restart: true)); // starts Update.exe: not on the UI thread
        }
        catch (Exception ex)
        {
            _applyStarted = false;
            await Task.Run(() => ErrorLog.Write("Starting the update", ex));
            StatusText = ApplyFailedText;
            return;
        }

        ShutdownRequested?.Invoke();
    }

    /// <summary>
    /// The last line of App's Exit handler, after the database checkpoint and with no window left: a downloaded update that wasn't
    /// applied with Restart is applied now, silently (D14). Starting Update.exe here is the one process start at exit; nothing
    /// waits for it. Never throws.
    /// </summary>
    public void ApplyPendingOnExit()
    {
        if (State != UpdateState.Ready || _applyStarted || _update is not { } update)
        {
            return;
        }

        _applyStarted = true;
        try
        {
            _updater.ApplyOnExit(update, restart: false);
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Applying the update on exit", ex);
        }
    }

    partial void OnCheckOnStartChanged(bool value)
    {
        if (_restoring)
        {
            return;
        }

        if (!value)
        {
            _quietDelayCts?.Cancel();
        }

        var settings = new UpdateSettings(value);
        var previousSave = _settingsSave;
        _settingsSave = Task.Run(async () =>
        {
            await previousSave.ConfigureAwait(false);
            try
            {
                _store.SetUpdates(settings);
            }
            catch (Exception ex) when (ex is SettingsReadOnlyException or IOException or UnauthorizedAccessException)
            {
                ErrorLog.Write("Saving the update setting", ex);
            }
        });
    }

    public void Dispose()
    {
        _life.Cancel();
        _downloadCts?.Cancel();
    }
}
