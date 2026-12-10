using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using Zapline.App.Services;
using Zapline.Core;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Sources;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Sync;

namespace Zapline.App.ViewModels;

/// <summary>
/// Spec §6.10 Settings. This file: the page and its Sources section (Task 13); <c>SettingsViewModel.Sections.cs</c> adds
/// Playback, Guide, Library and About (Task 14). Every file or DB access runs off the UI thread; no secret is ever put in a
/// property.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly ShellViewModel _shell;
    private readonly ProfileStore _store;
    private readonly SyncService _sync;
    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly AppPaths _paths;
    private readonly Action<string> _openFolder;

    public SettingsViewModel(ShellViewModel shell, ProfileStore store, SyncService sync, HttpClient http, TimeProvider time, AppPaths paths,
        Action<string> openFolder)
    {
        _shell = shell;
        _store = store;
        _sync = sync;
        _http = http;
        _time = time;
        _paths = paths;
        _openFolder = openFolder;
        LoadPlayback();
    }

    /// <summary>The shell, for the bindings that live there ("Add a source", "Refresh now" while syncing; Task 14's guide).</summary>
    public ShellViewModel Guide => _shell;

    public ObservableCollection<SourceItem> Sources { get; } = [];

    [ObservableProperty]
    public partial bool IsLoading { get; private set; } = true;

    [ObservableProperty]
    public partial string? Message { get; internal set; }

    public async Task RefreshAsync()
    {
        IsLoading = true;
        try
        {
            var active = _store.Active?.Id;
            var items = new List<SourceItem>();
            foreach (var p in _store.Profiles)
            {
                // Rows are kept across refreshes (an open editor and its typed text survive); only the texts change.
                var item = Sources.FirstOrDefault(s => s.Id == p.Id && s.IsActive == (p.Id == active)) ?? new SourceItem(p, p.Id == active, this);
                item.Update(p);
                items.Add(item);
            }

            foreach (var item in items)
            {
                try
                {
                    var (success, last) = await _sync.PeekSyncStateAsync(item.Profile);
                    item.LastSyncText = success is { } at ? "Last updated " + RelativeTime(at) : "Never updated";
                    item.LastResultText = last is null ? null
                        : last.Success ? SyncResultText.Banner(last, CultureInfo.CurrentCulture).Text
                        : last.Message; // a stored failure keeps M2's fixed text (never a URL or credential)
                }
                catch (Exception ex)
                {
                    // A newer or corrupt database, or one deleted meanwhile: the row stays, so the source can still be deleted here.
                    ErrorLog.Write("Settings sources", ex);
                    item.LastSyncText = "Couldn't read this source's data";
                    item.LastResultText = null;
                }
            }

            for (var i = Sources.Count - 1; i >= 0; i--)
            {
                if (!items.Contains(Sources[i]))
                {
                    Sources.RemoveAt(i);
                }
            }

            for (var i = 0; i < items.Count; i++)
            {
                var at = Sources.IndexOf(items[i]);
                if (at < 0)
                {
                    Sources.Insert(i, items[i]);
                }
                else if (at != i)
                {
                    Sources.Move(at, i);
                }
            }

            try
            {
                await RefreshHiddenCategoriesAsync();
            }
            catch (Exception ex)
            {
                ErrorLog.Write("Settings hidden categories", ex);
            }
        }
        finally
        {
            IsLoading = false;
        }
    }

    internal async Task RefreshActiveAsync()
    {
        await _shell.RefreshCommand.ExecuteAsync(null);
        if (ReferenceEquals(_shell.CurrentPage, this))
        {
            await RefreshAsync(); // the row shows the new "Last updated" and result
        }
    }

    internal async Task SwitchToAsync(SourceItem item)
    {
        await _shell.SwitchProfileCommand.ExecuteAsync(new ProfileItem(item.Id, item.Name, item.KindText, false));
        await _shell.ShowSettingsCommand.ExecuteAsync(null); // stay on Settings (the switch opened Live)
    }

    internal async Task DeleteAsync(SourceItem item)
    {
        Message = await _shell.DeleteProfileAsync(item.Id);
        if (ReferenceEquals(_shell.CurrentPage, this))
        {
            await RefreshAsync(); // not after "no source left": the wizard owns the page then
        }
    }

    /// <summary>D11: one login request; the secrets are read and used off the UI thread and never leave this method.</summary>
    internal Task<AccountInfo> CheckAccountAsync(Profile profile) => Task.Run(async () =>
    {
        var secrets = _store.GetSecrets(profile);
        var client = new XtreamClient(_http, profile.XtreamServer!, secrets.XtreamUsername ?? "", secrets.XtreamPassword ?? "", profile.UserAgent,
            null, _time);
        var account = await client.AuthenticateAsync(CancellationToken.None).ConfigureAwait(false);
        return AccountInfo.From(account, CultureInfo.CurrentCulture);
    });

    private static readonly string CredentialsUnreadableText =
        $"Saved credentials can't be read on this {(OperatingSystem.IsMacOS() ? "Mac" : "PC")}. Enter the username and password again.";

    /// <summary>macOS: the keychain refused for now (a denied prompt, a locked keychain). Nothing was saved or cleared.</summary>
    internal const string KeychainUnavailableText =
        "Zapline couldn't use its key in your keychain, so nothing was saved. Save again, and choose Allow when macOS asks.";

    /// <summary>Saves an edited source; returns an error text or null.</summary>
    internal async Task<string?> SaveSourceAsync(SourceEditorViewModel e, SourceItem row)
    {
        var connectionChanged = e.ConnectionChanged;
        var guideAddressLost = false;
        try
        {
            var (updated, error) = await Task.Run<(Profile?, string?)>(() =>
            {
                if (e.IsM3uFile && !File.Exists(e.M3uFilePath.Trim()))
                {
                    return ((Profile?)null, "That file doesn't exist."); // a network path can stall: not on the UI thread
                }

                // Built from the stored record, not the snapshot the row was made from: the guide offset and anything else changed since stays.
                if (_store.Profiles.FirstOrDefault(p => p.Id == e.Original.Id) is not { } current)
                {
                    return (null, "This source no longer exists.");
                }

                var server = e.IsXtream && XtreamAddress.TryParse(e.Server, out var address) && address is not null ? address.Server : current.XtreamServer;
                var edited = current with
                {
                    Name = e.Name.Trim(),
                    UserAgent = string.IsNullOrWhiteSpace(e.UserAgent) ? Profile.DefaultUserAgent : e.UserAgent.Trim(),
                    LiveFormat = e.LiveFormat,
                    RefreshHours = e.RefreshHours,
                    XtreamServer = server,
                    M3uFilePath = e.IsM3uFile ? e.M3uFilePath.Trim() : current.M3uFilePath,
                };
                ProfileSecrets? secrets = null;
                // Only blobs that are unreadable for good are cleared. When the keychain refuses for now, a file source keeps
                // them as they are (secrets stays null) and the rest of the edit is saved.
                if (e.IsM3uFile && _store.HasUnreadableSecrets(current))
                {
                    // A file source has no credential boxes: clear the unreadable blobs, the next sync learns the pairs from the file again.
                    guideAddressLost = _store.HasGuideAddress(current.Id);
                    secrets = ProfileSecrets.None with { StreamCredentials = [], XmltvUrl = "" };
                }
                else if (e.Username.Length > 0 || e.Password.Length > 0 || e.M3uUrl.Trim().Length > 0)
                {
                    var unreadable = false;
                    ProfileSecrets stored;
                    try
                    {
                        stored = _store.GetSecrets(current);
                    }
                    catch (SourceException ex) when (ProfileStore.IsUnavailableForNow(ex))
                    {
                        return (null, KeychainUnavailableText); // the typed values are merged with ones that can't be read now
                    }
                    catch (SourceException)
                    {
                        stored = ProfileSecrets.None; // unreadable on this PC (DPAPI): only what was typed can be kept
                        unreadable = true;
                    }

                    if (unreadable && ((e.IsXtream && (e.Username.Length == 0 || e.Password.Length == 0))
                                       || (e.IsM3uUrl && e.M3uUrl.Trim().Length == 0)))
                    {
                        return (null, CredentialsUnreadableText);
                    }

                    secrets = stored with
                    {
                        XtreamUsername = e.Username.Length > 0 ? e.Username : stored.XtreamUsername,
                        XtreamPassword = e.Password.Length > 0 ? e.Password : stored.XtreamPassword,
                        M3uUrl = e.M3uUrl.Trim().Length > 0 ? e.M3uUrl.Trim() : stored.M3uUrl,
                        // Unreadable blobs are cleared (the next sync learns the stream credentials again; the guide address is entered again); readable ones are kept.
                        StreamCredentials = unreadable ? [] : null,
                        XmltvUrl = unreadable ? "" : null,
                    };
                    guideAddressLost = unreadable && _store.HasGuideAddress(current.Id);
                }

                _store.Update(edited, secrets);
                return (edited, null);
            });
            if (updated is null)
            {
                return error;
            }

            row.Editor = null;
            await _shell.OnSourceEditedAsync(e.Original, updated, connectionChanged);
        }
        catch (SettingsReadOnlyException ex)
        {
            return ex.Message;
        }
        catch (SecretsUnavailableException)
        {
            return KeychainUnavailableText; // encrypting the new values needed the keychain, which refused
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return "Couldn't save. Check that Zapline can write to its data folder.";
        }
        catch (Exception ex) when (ex is SourceException or InvalidOperationException)
        {
            return "Couldn't save this source. It may have been removed."; // fixed text: never the exception's own
        }

        await RefreshAsync();
        if (guideAddressLost)
        {
            Message = "Saved. Enter the guide address again in Settings → Guide.";
        }

        return null;
    }

    private string RelativeTime(DateTimeOffset at)
    {
        var ago = _time.GetUtcNow() - at;
        return ago.TotalMinutes < 1 ? "just now"
            : ago.TotalHours < 1 ? $"{(int)ago.TotalMinutes} min ago"
            : ago.TotalDays < 1 ? $"{(int)ago.TotalHours} h ago"
            : at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
    }

    public void Dispose()
    {
    }
}
