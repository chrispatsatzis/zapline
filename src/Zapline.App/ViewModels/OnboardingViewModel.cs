using System.Globalization;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zapline.App.Services;
using Zapline.Core.Epg;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Sources;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Storage;
using Zapline.Core.Sync;

namespace Zapline.App.ViewModels;

public enum OnboardingMode
{
    Xtream,
    M3uUrl,
    M3uFile,
}

public enum OnboardingStep
{
    Source,
    Account,
    Syncing,
    Failed,
    Done,
}

/// <summary>
/// Spec §6.9 first run, Xtream-first (user decision): "Server URL + Username + Password" leads, M3U URL/file is the
/// secondary path. Whatever is pasted is normalized (<see cref="XtreamAddress"/>), the login is checked live before
/// anything is saved, and an "M3U URL" that is really Xtream is steered to the API. Passwords never appear in any text
/// this class produces.
/// </summary>
public sealed partial class OnboardingViewModel : ObservableObject
{
    private readonly ProfileStore _store;
    private readonly SyncService _sync;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly string? _previousActiveId;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _connectCts;
    private Profile? _created;
    private ValidatedLogin? _validated;
    private bool _abandoned;
    private bool _normalizing;

    /// <summary>The login that Connect actually checked: Save stores exactly this, never whatever the fields say later.</summary>
    private sealed record ValidatedLogin(string Server, string Username, string Password, LiveFormat Format);

    public OnboardingViewModel(ProfileStore store, SyncService sync, HttpClient http, TimeProvider time)
    {
        _store = store;
        _sync = sync;
        _http = http;
        _time = time;
        _previousActiveId = store.Active?.Id;
    }

    /// <summary>The new profile is saved and synced (or, for a slow first sync, usable); the shell switches to Live.</summary>
    public event Action<Profile>? Completed;

    /// <summary>
    /// Set before <see cref="Completed"/> when the wizard finished early because a partial catalog became browsable
    /// while the sync is still running: the shell adopts the running sync (progress banner, result, cancel).
    /// </summary>
    public SyncHandoff? Handoff { get; private set; }

    /// <summary>The user backed out (only offered when another profile exists).</summary>
    public event Action? Cancelled;

    public bool CanCancel => _store.Profiles.Count > 0; // a half-made profile isn't listed, so only a finished source counts

    private Profile? Created
    {
        get => _created;
        set
        {
            _created = value;
            OnPropertyChanged(nameof(CanCancel));
        }
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(SaveAndSyncCommand))]
    [NotifyPropertyChangedFor(nameof(IsXtream), nameof(IsM3uUrl), nameof(IsM3uFile))]
    public partial OnboardingMode Mode { get; set; } = OnboardingMode.Xtream;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSourceStep), nameof(IsAccountStep), nameof(IsSyncingStep), nameof(IsFailedStep))]
    public partial OnboardingStep Step { get; set; } = OnboardingStep.Source;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    public partial string ServerText { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    public partial string Username { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    public partial string? NormalizedServer { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand), nameof(SaveAndSyncCommand))]
    [NotifyPropertyChangedFor(nameof(MaskedM3uUrl))]
    public partial string M3uUrl { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveAndSyncCommand))]
    public partial string? M3uFilePath { get; set; }

    [ObservableProperty]
    public partial bool ShowXtreamOffer { get; set; }

    [ObservableProperty]
    public partial bool UseXtreamInstead { get; set; } = true;

    [ObservableProperty]
    public partial string ProfileName { get; set; } = "";

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string? ErrorText { get; set; }

    public const string GuideAddressInvalidText = "That guide address isn't valid. Use an http(s) address or the full path of a guide file.";

    /// <summary>Spec §6.9: optional XMLTV address for this source (a secret: stored with DPAPI, never shown back).</summary>
    [ObservableProperty]
    public partial string GuideAddress { get; set; } = "";

    [ObservableProperty]
    public partial string? AccountSummary { get; set; }

    [ObservableProperty]
    public partial LiveFormat LiveFormat { get; set; } = LiveFormat.Ts;

    [ObservableProperty]
    public partial string ProgressText { get; set; } = "";

    /// <summary>0..1, or null for indeterminate.</summary>
    [ObservableProperty]
    public partial double? ProgressValue { get; set; }

    public bool IsXtream => Mode == OnboardingMode.Xtream;

    public bool IsM3uUrl => Mode == OnboardingMode.M3uUrl;

    public bool IsM3uFile => Mode == OnboardingMode.M3uFile;

    public bool IsSourceStep => Step == OnboardingStep.Source;

    public bool IsAccountStep => Step == OnboardingStep.Account;

    public bool IsSyncingStep => Step == OnboardingStep.Syncing;

    public bool IsFailedStep => Step == OnboardingStep.Failed;

    /// <summary>Error text never carries a link or login: URLs and the typed secrets are masked.</summary>
    private string SafeText(string text) => Redact.Text(text, M3uUrl.Trim(), Password, Password.Trim(), Username, Username.Trim());

    public string MaskedM3uUrl => Redact.Url(M3uUrl.Trim());

    [RelayCommand]
    private void UseXtream() => Mode = OnboardingMode.Xtream;

    [RelayCommand]
    private void UseM3uUrl() => Mode = OnboardingMode.M3uUrl;

    [RelayCommand]
    private void UseM3uFile() => Mode = OnboardingMode.M3uFile;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync()
    {
        if (Mode == OnboardingMode.M3uUrl)
        {
            if (ShowXtreamOffer && UseXtreamInstead && XtreamAddress.TryParse(M3uUrl, out var fromM3u))
            {
                Mode = OnboardingMode.Xtream;
                ApplyAddress(fromM3u!);
            }
            else
            {
                await SaveAndSyncAsync(); // guarded inside: busy or wrong step does nothing
                return;
            }
        }

        ErrorText = null;
        if (!XtreamAddress.TryParse(ServerText, out var address))
        {
            ErrorText = "Enter the server address your provider gave you, e.g. http://example.com:8080";
            return;
        }

        var cts = _connectCts = new CancellationTokenSource();
        IsBusy = true;
        try
        {
            var username = Username.Trim();
            var password = Password.Trim();
            var client = new XtreamClient(_http, address!.Server, username, password, Profile.DefaultUserAgent, null, _time);
            var account = await client.AuthenticateAsync(cts.Token);
            if (cts.IsCancellationRequested)
            {
                return; // a field changed (or Back/Cancel) while the server was answering: this result is stale
            }

            _validated = new ValidatedLogin(address.Server, username, password, account.PreferredFormat);
            LiveFormat = account.PreferredFormat;
            AccountSummary = Describe(account);
            Step = OnboardingStep.Account;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // superseded
        }
        catch (SourceException ex) when (!cts.IsCancellationRequested)
        {
            ErrorText = SafeText(ex.Message); // SourceException messages are fixed text: never a URL, user name or password
        }
        catch (SourceException)
        {
            // superseded
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !cts.IsCancellationRequested)
        {
            ErrorLog.Write("Checking the login", ex);
            ErrorText = UnexpectedText; // never ex.Message: it can carry the address and the login
        }
        finally
        {
            if (ReferenceEquals(_connectCts, cts))
            {
                _connectCts = null;
                IsBusy = false;
            }
        }
    }

    private bool CanConnect() => !IsBusy && Step is OnboardingStep.Source or OnboardingStep.Account or OnboardingStep.Failed && Mode switch
    {
        OnboardingMode.Xtream => XtreamAddress.TryParse(ServerText, out _) && Username.Trim().Length > 0 && Password.Trim().Length > 0,
        OnboardingMode.M3uUrl => IsHttpUrl(M3uUrl),
        _ => false,
    };

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAndSyncAsync()
    {
        if (!CanSave())
        {
            return; // reached directly (M3U link + Connect) while busy, or from the wrong step
        }

        ErrorText = null;
        if (!string.IsNullOrWhiteSpace(GuideAddress) && !EpgSources.IsValidAddress(GuideAddress))
        {
            ErrorText = GuideAddressInvalidText;
            return;
        }

        IsBusy = true;
        var cts = _cts = new CancellationTokenSource();
        try
        {
            var profile = BuildProfile(out var secrets);
            var existing = Created;
            try
            {
                // DPAPI and the settings.json write stay off the UI thread. The new profile is not made active until
                // its sync has succeeded, so abandoning the wizard never leaves a half-made profile selected.
                await Task.Run(() =>
                {
                    if (existing is null)
                    {
                        _store.Add(profile, secrets, setupComplete: false); // listed and activated only once the first sync succeeded
                    }
                    else
                    {
                        _store.Update(profile, secrets);
                    }
                });
            }
            catch (SettingsReadOnlyException ex)
            {
                ErrorText = SafeText(ex.Message); // settings.json was written by a newer Zapline: say so, stay on this step
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                ErrorText = SaveFailedText;
                return;
            }

            Created = profile;
            if (_abandoned)
            {
                await RemoveCreatedQuietlyAsync(profile.Id); // Cancel ran while the save was in flight
                return;
            }

            Step = OnboardingStep.Syncing;
            ProgressText = "Connecting…";
            ProgressValue = null;
            var usable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var relay = new SyncProgressRelay(p =>
            {
                ReportProgress(p);
                if (p.Usable)
                {
                    usable.TrySetResult();
                }
            });
            var syncTask = _sync.SyncAsync(profile, relay, cts.Token);
            await Task.WhenAny(syncTask, usable.Task);
            if (_abandoned)
            {
                return; // Cancel removes the half-made profile
            }

            // A slow first sync becomes browsable long before it ends: finish the wizard now and let the shell keep it going.
            var handOff = !syncTask.IsCompleted;
            var result = handOff ? null : await syncTask;
            if (handOff || result!.Success)
            {
                try
                {
                    await Task.Run(() => _store.SetActive(profile.Id));
                }
                catch (Exception ex) when (ex is SettingsReadOnlyException or IOException or UnauthorizedAccessException or CryptographicException)
                {
                    ErrorText = ex is SettingsReadOnlyException ? SafeText(ex.Message) : SaveFailedText;
                    Step = OnboardingStep.Failed;
                    return;
                }

                if (_abandoned)
                {
                    await RemoveCreatedQuietlyAsync(profile.Id);
                    return;
                }

                ProgressValue = 1;
                if (handOff)
                {
                    ProgressText = "Loading the rest in the background…";
                    Handoff = new SyncHandoff(syncTask, relay, cts);
                    _cts = null; // the shell owns it now (its Cancel stops the sync)
                }
                else
                {
                    ProgressText = string.Create(CultureInfo.CurrentCulture, $"{result!.Channels:N0} channels in {result.Categories:N0} categories");
                    if (SyncResultText.NotLoaded(result, CultureInfo.CurrentCulture) is { } missing)
                    {
                        ProgressText += " · " + missing + ". Refresh to load them.";
                    }
                }

                Step = OnboardingStep.Done;
                Completed?.Invoke(profile);
            }
            else
            {
                ErrorText = SafeText(result!.Message ?? SyncResult.Describe(result.Error ?? SyncErrorKind.InvalidFormat));
                Step = OnboardingStep.Failed;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !_abandoned)
        {
            // cancelled before the sync could start (it waits for the profile's sync gate)
            ErrorText = SyncResult.Describe(SyncErrorKind.Cancelled);
            Step = OnboardingStep.Failed;
        }
        catch (OperationCanceledException) when (_abandoned)
        {
            // Cancel owns the cleanup
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !_abandoned)
        {
            // Storage, I/O or anything unforeseen: a fixed message (exception text can carry URLs and paths), and a retry.
            ErrorLog.Write("Saving and syncing the source", ex);
            ErrorText = ex is SchemaTooNewException ? SyncService.SchemaTooNewText : UnexpectedText;
            Step = OnboardingStep.Failed;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private const string UnexpectedText = "Something went wrong while setting up this source. Try again.";

    private const string SaveFailedText = "Couldn't save your source. Check that Zapline can write to its data folder, then try again.";

    private bool CanSave() => !IsBusy && Step is OnboardingStep.Source or OnboardingStep.Account or OnboardingStep.Failed && Mode switch
    {
        OnboardingMode.Xtream => _validated is not null && Step is OnboardingStep.Account or OnboardingStep.Failed,
        OnboardingMode.M3uUrl => IsHttpUrl(M3uUrl),
        OnboardingMode.M3uFile => !string.IsNullOrWhiteSpace(M3uFilePath),
        _ => false,
    };

    private static bool IsHttpUrl(string text) =>
        Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    [RelayCommand]
    private void CancelSync() => _cts?.Cancel();

    /// <summary>From Account or Failed back to the form. A profile created by a failed attempt is removed.</summary>
    [RelayCommand]
    private async Task BackAsync()
    {
        if (IsBusy || Step is not (OnboardingStep.Account or OnboardingStep.Failed))
        {
            return;
        }

        IsBusy = true;
        try
        {
            CancelConnect();
            _cts?.Cancel();
            if (Created is { } created && Step == OnboardingStep.Failed)
            {
                Created = null;
                await RemoveCreatedQuietlyAsync(created.Id);
            }

            _validated = null;
            AccountSummary = null;
            ErrorText = null;
            Step = OnboardingStep.Source;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Leaving the wizard (only offered when another profile exists): stop any check or sync, and remove a profile this
    /// wizard created unless it was already completed. The previous active profile stays (or is restored) as active.
    /// </summary>
    [RelayCommand]
    private async Task CancelAsync()
    {
        if (!CanCancel)
        {
            return;
        }

        _abandoned = true;
        CancelConnect();
        _cts?.Cancel();
        if (Step != OnboardingStep.Done && Created is { } created)
        {
            Created = null;
            await RemoveCreatedQuietlyAsync(created.Id);
        }

        Cancelled?.Invoke();
    }

    /// <summary>Settings writes stay off the UI thread; a failed cleanup must not trap the user in the wizard.</summary>
    private Task RemoveCreatedQuietlyAsync(string id) => Task.Run(async () =>
    {
        try
        {
            await _sync.DeleteProfileDataAsync(id); // waits for the cancelled sync, closes and deletes the catalog files
            _store.Remove(id);
            if (_previousActiveId is { } previous && _store.Active?.Id != previous && _store.Profiles.Any(p => p.Id == previous))
            {
                _store.SetActive(previous);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // best effort
            ErrorLog.Write("Removing an abandoned source", ex);
        }
    });

    private void CancelConnect()
    {
        if (_connectCts is { } cts)
        {
            _connectCts = null;
            cts.Cancel();
            IsBusy = false;
        }
    }

    /// <summary>The server, user name or password changed: whatever Connect found no longer describes them.</summary>
    private void OnLoginEdited()
    {
        if (Mode != OnboardingMode.Xtream)
        {
            return;
        }

        CancelConnect();
        _validated = null;
        AccountSummary = null;
        if (Step is OnboardingStep.Account or OnboardingStep.Failed)
        {
            ErrorText = null;
            Step = OnboardingStep.Source;
        }
    }

    partial void OnServerTextChanged(string value)
    {
        if (_normalizing)
        {
            return;
        }

        OnLoginEdited();
        if (XtreamAddress.TryParse(value, out var address))
        {
            NormalizedServer = address!.Server;
            if (address.Username is not null || address.Password is not null)
            {
                ApplyAddress(address); // a full URL was pasted: split it into the three fields
            }
        }
        else
        {
            NormalizedServer = null;
        }
    }

    partial void OnM3uUrlChanged(string value)
    {
        ShowXtreamOffer = XtreamAddress.IsXtreamPlaylistUrl(value.Trim());
        UseXtreamInstead = true;
    }

    partial void OnUsernameChanged(string value)
    {
        if (!_normalizing)
        {
            OnLoginEdited();
        }
    }

    partial void OnPasswordChanged(string value)
    {
        if (!_normalizing)
        {
            OnLoginEdited();
        }
    }

    partial void OnModeChanged(OnboardingMode value)
    {
        CancelConnect();
        ErrorText = null; // an Xtream "server not reachable" must not sit under the M3U form
        if (Step == OnboardingStep.Account)
        {
            _validated = null;
            AccountSummary = null;
            Step = OnboardingStep.Source;
        }
    }

    partial void OnIsBusyChanged(bool value)
    {
        ConnectCommand.NotifyCanExecuteChanged();
        SaveAndSyncCommand.NotifyCanExecuteChanged();
    }

    partial void OnStepChanged(OnboardingStep value)
    {
        ConnectCommand.NotifyCanExecuteChanged();
        SaveAndSyncCommand.NotifyCanExecuteChanged();
    }

    private void ApplyAddress(XtreamAddress address)
    {
        _normalizing = true;
        try
        {
            ServerText = address.Server;
            NormalizedServer = address.Server;
            if (address.Username is not null)
            {
                Username = address.Username;
            }

            if (address.Password is not null)
            {
                Password = address.Password;
            }
        }
        finally
        {
            _normalizing = false;
        }
    }

    /// <summary>Settings → Playback default for new Xtream sources; Automatic keeps what the account allows.</summary>
    private LiveFormat LiveFormatFor(LiveFormat fromAccount) => _store.Playback.DefaultLiveFormat switch
    {
        LiveFormatDefault.Ts => LiveFormat.Ts,
        LiveFormatDefault.M3u8 => LiveFormat.M3u8,
        _ => fromAccount,
    };

    private Profile BuildProfile(out ProfileSecrets secrets)
    {
        var id = Created?.Id ?? ProfileStore.NewId();
        Profile profile;
        switch (Mode)
        {
            case OnboardingMode.Xtream:
                var login = _validated!; // CanSave: only a login that Connect checked is ever saved
                secrets = new ProfileSecrets(null, login.Username, login.Password);
                profile = new Profile(id, Name(new Uri(login.Server).Host), SourceKind.Xtream, null, login.Server,
                    _store.Playback.UserAgentForNewSources, LiveFormatFor(login.Format), 24);
                break;
            case OnboardingMode.M3uUrl:
                secrets = new ProfileSecrets(M3uUrl.Trim(), null, null);
                profile = new Profile(id, Name(new Uri(M3uUrl.Trim()).Host), SourceKind.M3uUrl, null, null,
                    _store.Playback.UserAgentForNewSources, LiveFormat.Ts, 24);
                break;
            default:
                secrets = ProfileSecrets.None;
                profile = new Profile(id, Name(Path.GetFileNameWithoutExtension(M3uFilePath ?? "Playlist")), SourceKind.M3uFile,
                    M3uFilePath, null, _store.Playback.UserAgentForNewSources, LiveFormat.Ts, 24);
                break;
        }

        if (!string.IsNullOrWhiteSpace(GuideAddress))
        {
            secrets = secrets with { XmltvUrl = GuideAddress.Trim() };
        }

        return profile;
    }

    private string Name(string fallback) => string.IsNullOrWhiteSpace(ProfileName) ? fallback : ProfileName.Trim();

    private void ReportProgress(SyncProgress p)
    {
        ProgressValue = p.TotalBytes is > 0 ? Math.Clamp((double)p.BytesRead / p.TotalBytes.Value, 0, 1)
            : p.StepCount > 0 && p.TotalKnown ? Math.Clamp((double)p.StepIndex / p.StepCount, 0, 1) : null;
        ProgressText = SyncProgressText.Format(p, CultureInfo.CurrentCulture) ?? p.Phase switch
        {
            SyncPhase.Connecting => "Connecting…",
            SyncPhase.Downloading => string.Create(CultureInfo.CurrentCulture, $"Downloading channels… {p.Items:N0}"),
            SyncPhase.Saving => string.Create(CultureInfo.CurrentCulture, $"Saving {p.Items:N0} channels…"),
            _ => "Finishing…",
        };
    }

    private static string Describe(XtreamAccount a)
    {
        var expiry = a.ExpiresAt is { } e ? "expires " + e.ToString("d MMM yyyy", CultureInfo.InvariantCulture) : "no expiry";
        var connections = a.MaxConnections is { } max
            ? string.Create(CultureInfo.InvariantCulture, $"{a.ActiveConnections ?? 0} of {max} connections")
            : "connections unknown";
        return $"{a.Status} · {expiry} · {connections}";
    }
}

/// <summary>A sync that outlived the wizard: its task, its (re-targetable) progress and its cancellation.</summary>
public sealed record SyncHandoff(Task<SyncResult> Task, SyncProgressRelay Relay, CancellationTokenSource Cts);

/// <summary>Progress that is posted to the UI thread and can be re-pointed at a new listener mid-sync.</summary>
public sealed class SyncProgressRelay : IProgress<SyncProgress>
{
    private readonly Progress<SyncProgress> _inner;
    private Action<SyncProgress> _target;

    public SyncProgressRelay(Action<SyncProgress> target)
    {
        _target = target;
        _inner = new Progress<SyncProgress>(p => Volatile.Read(ref _target)(p));
    }

    public Action<SyncProgress> Target
    {
        set => Volatile.Write(ref _target, value);
    }

    public void Report(SyncProgress value) => ((IProgress<SyncProgress>)_inner).Report(value);
}
