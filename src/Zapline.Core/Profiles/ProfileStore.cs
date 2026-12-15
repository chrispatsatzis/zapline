using System.Security.Cryptography;
using System.Text.Json;
using Zapline.Core.Models;
using Zapline.Core.Sources;
using Zapline.Core.Storage;

namespace Zapline.Core.Profiles;

/// <summary>
/// Spec §3.3 IProfileStore: the profile list and global settings in settings.json, secrets through
/// <see cref="ISecretProtector"/> (DPAPI). One active profile. Thread-safe; every change is saved atomically
/// and durably (write temp, flush to disk, then replace).
/// A settings file written by a newer version is kept untouched: the store is then read-only
/// (<see cref="IsReadOnly"/>) and changes throw <see cref="SettingsReadOnlyException"/>.
/// </summary>
public sealed class ProfileStore : IAudioSettings
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _gate = new();
    private readonly object _ioGate = new();
    private long _saveSeq;
    private long _writtenSeq;
    private readonly AppPaths _paths;
    private readonly ISecretProtector _protector;
    private readonly SettingsFile _file;
    private readonly bool _readOnly;

    /// <summary>The folders this store reads and writes (Settings → About shows them; tests find profile databases).</summary>
    public AppPaths Paths => _paths;

    private ProfileStore(AppPaths paths, ISecretProtector protector, SettingsFile file, string? warning, bool reset, bool readOnly,
        string? backupPath)
    {
        _paths = paths;
        _protector = protector;
        _file = file;
        LoadWarning = warning;
        SettingsWereReset = reset;
        _readOnly = readOnly;
        CorruptBackupPath = backupPath;
    }

    /// <summary>User-presentable note about a problem found while loading settings.json (null when all was fine).</summary>
    public string? LoadWarning { get; }

    /// <summary>True when settings.json was unreadable and replaced by empty settings (the old file was kept as a backup).</summary>
    public bool SettingsWereReset { get; }

    /// <summary>Where the unreadable settings.json was copied to, when <see cref="SettingsWereReset"/>.</summary>
    public string? CorruptBackupPath { get; }

    /// <summary>True when settings.json was written by a newer version: it is loaded for reading but never rewritten.</summary>
    public bool IsReadOnly => _readOnly;

    public event Action? Changed;

    public IReadOnlyList<Profile> Profiles
    {
        get
        {
            lock (_gate)
            {
                return _file.Profiles.Where(p => p.SetupComplete).Select(ToProfile).ToList();
            }
        }
    }

    public Profile? Active
    {
        get
        {
            lock (_gate)
            {
                var complete = _file.Profiles.Where(p => p.SetupComplete).ToList(); // a half-made profile is never auto-activated
                var stored = complete.FirstOrDefault(p => p.Id == _file.ActiveProfileId) ?? complete.FirstOrDefault();
                return stored is null ? null : ToProfile(stored);
            }
        }
    }

    public WindowPlacement? Window
    {
        get
        {
            lock (_gate)
            {
                return _file.Window;
            }
        }
    }

    /// <summary>The remembered player volume (0-100; a hand-edited value is clamped).</summary>
    public int Volume
    {
        get
        {
            lock (_gate)
            {
                return Math.Clamp(_file.Volume, 0, 100);
            }
        }
    }

    public bool Muted
    {
        get
        {
            lock (_gate)
            {
                return _file.Muted;
            }
        }
    }

    public void SaveAudio(int volume, bool muted)
    {
        byte[] bytes;
        long seq;
        lock (_gate)
        {
            if (_readOnly)
            {
                return; // never rewrite a newer file just to remember the volume
            }

            _file.Volume = Math.Clamp(volume, 0, 100);
            _file.Muted = muted;
            (bytes, seq) = SnapshotLocked();
        }

        WriteSnapshot(bytes, seq);
    }

    public PlaybackSettings Playback
    {
        get
        {
            lock (_gate)
            {
                return _file.Playback?.ToSettings() ?? PlaybackSettings.Default;
            }
        }
    }

    public void SetPlayback(PlaybackSettings settings) => Commit(() => _file.Playback = StoredPlayback.From(settings));

    /// <summary>Settings → About (M5, D8).</summary>
    public UpdateSettings Updates
    {
        get
        {
            lock (_gate)
            {
                return _file.Updates?.ToSettings() ?? UpdateSettings.Default;
            }
        }
    }

    public void SetUpdates(UpdateSettings settings) => Commit(() => _file.Updates = StoredUpdates.From(settings));

    /// <summary>
    /// The playback settings straight from settings.json, before the store (and the UI) exist: <c>App.BeginPlayerCreation</c>
    /// needs them to create the player. Defaults for a missing, unreadable or newer file; never throws.
    /// </summary>
    public static PlaybackSettings ReadPlaybackSettings(AppPaths paths)
    {
        try
        {
            if (!File.Exists(paths.SettingsFile))
            {
                return PlaybackSettings.Default;
            }

            var file = JsonSerializer.Deserialize<SettingsFile>(File.ReadAllText(paths.SettingsFile), Json);
            return file is null || file.Version > SettingsFile.CurrentVersion ? PlaybackSettings.Default
                : file.Playback?.ToSettings() ?? PlaybackSettings.Default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return PlaybackSettings.Default;
        }
    }

    public static ProfileStore Load(AppPaths paths, ISecretProtector protector)
    {
        SettingsFile file;
        string? warning = null;
        string? backup = null;
        var reset = false;
        var readOnly = false;
        try
        {
            file = File.Exists(paths.SettingsFile)
                ? JsonSerializer.Deserialize<SettingsFile>(File.ReadAllText(paths.SettingsFile), Json) ?? new SettingsFile()
                : new SettingsFile();
            if (file.Version > SettingsFile.CurrentVersion)
            {
                readOnly = true;
                warning = $"Your settings were saved by a newer version of Zapline (settings version {file.Version}). "
                    + "They are loaded read-only and won't be changed.";
            }
            else
            {
                Migrate(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file exists but can't be read right now (locked, no permission): don't replace it with empty settings.
            file = new SettingsFile();
            readOnly = true;
            warning = "Zapline couldn't read its settings file, so it started with empty settings and won't change the file. "
                + "Check that Zapline can access its data folder.";
        }
        catch (JsonException)
        {
            backup = paths.SettingsFile + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                File.Copy(paths.SettingsFile, backup, overwrite: true);
            }
            catch (IOException)
            {
                backup = null;
            }

            file = new SettingsFile();
            reset = true;
            warning = backup is null
                ? "Your settings file was unreadable, so Zapline started with empty settings."
                : $"Your settings file was unreadable, so Zapline started with empty settings. The old file was kept as {Path.GetFileName(backup)}.";
        }

        var store = new ProfileStore(paths, protector, file, warning, reset, readOnly, backup);
        if (!readOnly)
        {
            store.SettleIncompleteProfiles();
        }

        return store;
    }

    /// <summary>
    /// A wizard that was closed or crashed before its first sync finished leaves an incomplete profile. With a finished
    /// catalog the profile is completed (its data is kept); without one it is pruned together with its database files.
    /// </summary>
    private void SettleIncompleteProfiles()
    {
        byte[]? snapshot = null;
        long seq = 0;
        lock (_gate)
        {
            var changed = false;
            foreach (var stored in _file.Profiles.Where(p => !p.SetupComplete).ToList())
            {
                var db = _paths.ProfileDatabase(stored.Id);
                if (ProfileDatabase.HasSuccessfulSync(db))
                {
                    stored.SetupComplete = true;
                }
                else
                {
                    _file.Profiles.Remove(stored);
                    ProfileDatabase.DeleteFiles(db);
                }

                changed = true;
            }

            if (changed)
            {
                (snapshot, seq) = SnapshotLocked();
            }
        }

        if (snapshot is not null)
        {
            try
            {
                WriteSnapshot(snapshot, seq);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // best effort: the same cleanup runs again at the next start
            }
        }
    }

    /// <summary>Upgrades an older settings file in memory, one version step at a time. Add a case per new version.</summary>
    internal static void Migrate(SettingsFile file)
    {
        while (file.Version < SettingsFile.CurrentVersion)
        {
            switch (file.Version)
            {
                default: // 0 (or unknown older) to 1: same shape, nothing to convert
                    break;
            }

            file.Version++;
        }
    }

    public static string NewId() => Guid.NewGuid().ToString("N")[..12];

    /// <param name="setupComplete">
    /// False while a wizard is still creating the profile: it is not listed or activated until <see cref="SetActive"/>.
    /// </param>
    public void Add(Profile profile, ProfileSecrets secrets, bool setupComplete = true)
    {
        PrepareFor(secrets);
        Commit(() =>
        {
            var stored = new StoredProfile { Id = profile.Id, Name = profile.Name, SetupComplete = setupComplete };
            Apply(stored, profile);
            ApplySecrets(stored, secrets);
            _file.Profiles.Add(stored);
            if (setupComplete)
            {
                _file.ActiveProfileId ??= profile.Id;
            }
        });
    }

    /// <param name="secrets">Null keeps the stored secrets.</param>
    public void Update(Profile profile, ProfileSecrets? secrets)
    {
        PrepareFor(secrets);
        Commit(() =>
        {
            var stored = _file.Profiles.Single(p => p.Id == profile.Id);
            Apply(stored, profile);
            if (secrets is not null)
            {
                ApplySecrets(stored, secrets);
            }
        });
    }

    /// <summary>Removes the profile and (best effort) its catalog files; close the database first (<c>SyncService.DeleteProfileDataAsync</c>) if it is open, or pass <c>deleteFiles: false</c> and let that method delete them after it closes the database.</summary>
    public void Remove(string id, bool deleteFiles = true)
    {
        Commit(() =>
        {
            _file.Profiles.RemoveAll(p => p.Id == id);
            if (_file.ActiveProfileId == id)
            {
                _file.ActiveProfileId = _file.Profiles.FirstOrDefault(p => p.SetupComplete)?.Id;
            }
        });
        if (deleteFiles)
        {
            ProfileDatabase.DeleteFiles(_paths.ProfileDatabase(id));
        }
    }

    /// <summary>Makes the profile active, and marks its setup as complete.</summary>
    public void SetActive(string id)
    {
        Commit(() =>
        {
            var stored = _file.Profiles.FirstOrDefault(p => p.Id == id) ?? throw new ArgumentException("Unknown profile.", nameof(id));
            stored.SetupComplete = true;
            _file.ActiveProfileId = id;
        });
    }

    /// <summary>
    /// Runs <paramref name="change"/> and serializes the result under the lock, then writes the file outside it so readers
    /// (the UI's Active/Profiles) never wait for the disk. A snapshot older than the last one written is skipped.
    /// </summary>
    private void Commit(Action change)
    {
        byte[] bytes;
        long seq;
        lock (_gate)
        {
            EnsureWritable();
            change();
            (bytes, seq) = SnapshotLocked();
        }

        WriteSnapshot(bytes, seq);
        Changed?.Invoke();
    }

    public void SaveWindow(WindowPlacement placement)
    {
        byte[] bytes;
        long seq;
        lock (_gate)
        {
            if (_readOnly)
            {
                return; // never rewrite a newer file just to remember the window
            }

            _file.Window = placement;
            (bytes, seq) = SnapshotLocked();
        }

        WriteSnapshot(bytes, seq);
    }

    /// <summary>Deviation 8: replaces the account pairs the stored M3U stream URLs refer to.</summary>
    public void SetStreamCredentials(string id, IReadOnlyList<StreamCredential> pairs)
    {
        _protector.Prepare();
        Commit(() =>
        {
            var stored = _file.Profiles.Single(p => p.Id == id);
            stored.ProtectedStreamCredentials = _protector.Protect(JsonSerializer.Serialize(pairs, Json));
        });
    }

    /// <summary>Spec §4.7: sets (DPAPI) or, with null or blank, removes the guide address the user added.</summary>
    public void SetXmltvUrl(string id, string? url)
    {
        if (!string.IsNullOrWhiteSpace(url))
        {
            _protector.Prepare();
        }

        Commit(() =>
        {
            var stored = _file.Profiles.Single(p => p.Id == id);
            stored.ProtectedXmltvUrl = string.IsNullOrWhiteSpace(url) ? null : _protector.Protect(url.Trim());
        });
    }

    /// <summary>Spec §4.1 guide time offset in hours (clamped to −12…+14).</summary>
    public void SetEpgOffset(string id, double hours)
    {
        if (!double.IsFinite(hours))
        {
            return; // NaN or infinity would be stored (and fail to serialize) as the offset
        }

        Commit(() => _file.Profiles.Single(p => p.Id == id).EpgOffsetHours = Math.Clamp(hours, -12, 14));
    }

    /// <summary>
    /// Appends the pairs that aren't stored yet, against the pairs currently in the store (read inside the lock), so a
    /// concurrent <see cref="Update"/> or another sync isn't overwritten. Existing pairs keep their order (placeholder
    /// numbers in stored URLs refer to positions). A removed profile is ignored.
    /// </summary>
    public void MergeStreamCredentials(string id, IReadOnlyList<StreamCredential> pairs)
    {
        _protector.Prepare(); // the decrypt and encrypt below then run under the lock without asking the keychain
        byte[]? bytes = null;
        long seq = 0;
        lock (_gate)
        {
            EnsureWritable();
            var stored = _file.Profiles.FirstOrDefault(p => p.Id == id);
            if (stored is null)
            {
                return;
            }

            List<StreamCredential> merged = [];
            try
            {
                if (Unprotect(stored.ProtectedStreamCredentials) is { } json)
                {
                    merged = JsonSerializer.Deserialize<List<StreamCredential>>(json, Json) ?? [];
                }
            }
            catch (Exception ex) when (ex is CryptographicException and not SecretsUnavailableException or JsonException)
            {
                merged = []; // unreadable for good (another user or machine): start over. A passing failure propagates.
            }

            var before = merged.Count;
            foreach (var pair in pairs.Where(p => !merged.Contains(p)))
            {
                merged.Add(pair);
            }

            if (merged.Count != before || stored.ProtectedStreamCredentials is null)
            {
                stored.ProtectedStreamCredentials = _protector.Protect(JsonSerializer.Serialize(merged, Json));
                (bytes, seq) = SnapshotLocked();
            }
        }

        if (bytes is not null)
        {
            WriteSnapshot(bytes, seq);
        }
    }

    /// <summary>True when a custom guide address is stored (not decrypted: it works when the blob is unreadable).</summary>
    public bool HasGuideAddress(string id)
    {
        lock (_gate)
        {
            return _file.Profiles.FirstOrDefault(p => p.Id == id)?.ProtectedXmltvUrl is not null;
        }
    }

    /// <summary>
    /// True when the profile's saved secrets can't be decrypted here for good (another PC, user or keychain), so they may be
    /// cleared. False when they can be read, and when they can't be read just now (a denied keychain prompt, a locked keychain).
    /// </summary>
    public bool HasUnreadableSecrets(Profile profile)
    {
        try
        {
            _ = GetSecrets(profile);
            return false;
        }
        catch (SourceException ex)
        {
            return !IsUnavailableForNow(ex);
        }
    }

    /// <summary>True when <see cref="GetSecrets"/> failed only for now (a denied keychain prompt, a locked keychain).</summary>
    public static bool IsUnavailableForNow(SourceException ex) => ex.InnerException is SecretsUnavailableException;

    /// <exception cref="SourceException">CredentialsNeeded when the protector can't decrypt (moved PC/user) or the profile no longer exists.</exception>
    public ProfileSecrets GetSecrets(Profile profile)
    {
        string? m3uUrl, username, password, streamCredentials, xmltvUrl;
        lock (_gate)
        {
            var stored = _file.Profiles.FirstOrDefault(p => p.Id == profile.Id)
                ?? throw new SourceException(SyncErrorKind.CredentialsNeeded, "This source no longer exists.");
            (m3uUrl, username, password, streamCredentials, xmltvUrl) = (stored.ProtectedM3uUrl, stored.ProtectedXtreamUsername,
                stored.ProtectedXtreamPassword, stored.ProtectedStreamCredentials, stored.ProtectedXmltvUrl);
        }

        // Decrypted outside the lock: on macOS the first read of the keychain key can wait for the user to answer a prompt,
        // and the UI reads the store (Active, Profiles) meanwhile.
        try
        {
            var pairs = Unprotect(streamCredentials) is { } json
                ? JsonSerializer.Deserialize<List<StreamCredential>>(json, Json)
                : null; // null = none stored, so secrets compare equal to what was added
            return new ProfileSecrets(Unprotect(m3uUrl), Unprotect(username), Unprotect(password), pairs, Unprotect(xmltvUrl));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            throw new SourceException(SyncErrorKind.CredentialsNeeded, SyncResult.Describe(SyncErrorKind.CredentialsNeeded), ex);
        }
    }

    private static Profile ToProfile(StoredProfile s) =>
        new(s.Id, s.Name, s.Kind, s.M3uFilePath, s.XtreamServer, s.UserAgent, s.LiveFormat, s.RefreshHours,
            s.EpgOffsetHours, s.EpgRefreshHours);

    private static void Apply(StoredProfile s, Profile p)
    {
        s.Name = p.Name;
        s.Kind = p.Kind;
        s.M3uFilePath = p.M3uFilePath;
        s.XtreamServer = p.XtreamServer;
        s.UserAgent = p.UserAgent;
        s.LiveFormat = p.LiveFormat;
        s.RefreshHours = p.RefreshHours;
        s.EpgOffsetHours = p.EpgOffsetHours;
        s.EpgRefreshHours = p.EpgRefreshHours;
    }

    private void ApplySecrets(StoredProfile s, ProfileSecrets secrets)
    {
        s.ProtectedM3uUrl = Protect(secrets.M3uUrl);
        s.ProtectedXtreamUsername = Protect(secrets.XtreamUsername);
        s.ProtectedXtreamPassword = Protect(secrets.XtreamPassword);
        if (secrets.StreamCredentials is not null)
        {
            s.ProtectedStreamCredentials = Protect(JsonSerializer.Serialize(secrets.StreamCredentials, Json));
        }

        if (secrets.XmltvUrl is not null)
        {
            var address = secrets.XmltvUrl.Trim();
            s.ProtectedXmltvUrl = address.Length == 0 ? null : Protect(address);
        }
    }

    /// <summary>
    /// Gets the protector ready before <see cref="Commit"/> takes the lock when <see cref="ApplySecrets"/> will encrypt something:
    /// a keychain prompt is then answered while the UI can still read the store.
    /// </summary>
    private void PrepareFor(ProfileSecrets? secrets)
    {
        if (secrets is { } s && (s.M3uUrl is not null || s.XtreamUsername is not null || s.XtreamPassword is not null
                                 || s.StreamCredentials is not null || !string.IsNullOrWhiteSpace(s.XmltvUrl)))
        {
            _protector.Prepare();
        }
    }

    private string? Protect(string? value) => value is null ? null : _protector.Protect(value);

    private string? Unprotect(string? value) => value is null ? null : _protector.Unprotect(value);

    private void EnsureWritable()
    {
        if (_readOnly)
        {
            throw new SettingsReadOnlyException();
        }
    }

    /// <summary>Serializes <see cref="_file"/> (call under <see cref="_gate"/>): cheap, the disk write happens outside the lock.</summary>
    private (byte[] Bytes, long Seq) SnapshotLocked()
    {
        EnsureWritable();
        return (System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(_file, Json)), ++_saveSeq);
    }

    private void WriteSnapshot(byte[] bytes, long seq)
    {
        lock (_ioGate)
        {
            if (seq <= _writtenSeq)
            {
                return; // a newer snapshot already reached the disk
            }

            Directory.CreateDirectory(_paths.DataRoot);
            var temp = _paths.SettingsFile + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true); // durable before the rename
            }

            File.Move(temp, _paths.SettingsFile, overwrite: true);
            _writtenSeq = seq;
        }
    }
}

/// <summary>settings.json was written by a newer Zapline; this version won't overwrite it.</summary>
public sealed class SettingsReadOnlyException() : InvalidOperationException(
    "Your settings were saved by a newer version of Zapline, so this version can't change them. Update Zapline to continue.");
