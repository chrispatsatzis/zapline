using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Sources;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class ProfileStoreTests
{
    internal static Profile Xtream(string id = "p1") =>
        new(id, "My TV", SourceKind.Xtream, null, "http://xt.example:8080", Profile.DefaultUserAgent, LiveFormat.M3u8, 24);

    [Fact]
    public void AddReloadUpdateRemove_RoundTrips()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        var store = ProfileStore.Load(paths, new FakeProtector());
        store.Add(Xtream(), new ProfileSecrets(null, "alice", "s3cret"));
        store.Add(Xtream("p2") with { Name = "Second" }, new ProfileSecrets(null, "bob", "pw"));
        store.SetActive("p2");

        var reloaded = ProfileStore.Load(paths, new FakeProtector());
        Assert.Equal(["p1", "p2"], reloaded.Profiles.Select(p => p.Id));
        Assert.Equal("p2", reloaded.Active?.Id);
        Assert.Equal(new ProfileSecrets(null, "alice", "s3cret"), reloaded.GetSecrets(reloaded.Profiles[0]));

        reloaded.Update(reloaded.Profiles[0] with { LiveFormat = LiveFormat.Ts }, null);
        reloaded.Remove("p2");
        var again = ProfileStore.Load(paths, new FakeProtector());
        Assert.Equal(LiveFormat.Ts, Assert.Single(again.Profiles).LiveFormat);
        Assert.Equal("p1", again.Active?.Id);
        Assert.Equal("alice", again.GetSecrets(again.Profiles[0]).XtreamUsername);
    }

    [Fact]
    public void SettingsFile_HasNoPlaintextSecrets()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        var store = ProfileStore.Load(paths, new FakeProtector());
        store.Add(Xtream(), new ProfileSecrets(null, "alice-user", "s3cret-pass"));
        store.Add(Xtream("p2") with { Kind = SourceKind.M3uUrl, XtreamServer = null },
            new ProfileSecrets("http://prov/get.php?username=u9&password=p9", null, null));

        var raw = File.ReadAllText(paths.SettingsFile);

        Assert.Contains("\"version\": 1", raw);
        Assert.DoesNotContain("alice-user", raw);
        Assert.DoesNotContain("s3cret-pass", raw);
        Assert.DoesNotContain("get.php", raw);
        Assert.DoesNotContain("p9", raw);
    }

    [Fact]
    public void DecryptFailure_IsCredentialsNeeded_ProfileKept()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        ProfileStore.Load(paths, new FakeProtector()).Add(Xtream(), new ProfileSecrets(null, "a", "b"));

        var store = ProfileStore.Load(paths, new FakeProtector { FailUnprotect = true });
        var ex = Assert.Throws<SourceException>(() => store.GetSecrets(store.Profiles[0]));

        Assert.Equal(SyncErrorKind.CredentialsNeeded, ex.Kind);
        Assert.Single(store.Profiles);
    }

    [Fact]
    public void FirstAdd_BecomesActive_RemoveActivePicksNext()
    {
        using var dir = new TempDir();
        var store = ProfileStore.Load(new AppPaths(dir.Path, false), new FakeProtector());
        Assert.Null(store.Active);

        store.Add(Xtream("a"), ProfileSecrets.None);
        store.Add(Xtream("b"), ProfileSecrets.None);
        Assert.Equal("a", store.Active?.Id);

        store.Remove("a");
        Assert.Equal("b", store.Active?.Id);
    }

    [Fact]
    public void CorruptSettings_StartsEmpty_KeepsTimestampedBackup_AndSaysSo()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        File.WriteAllText(paths.SettingsFile, "{ not json");

        var store = ProfileStore.Load(paths, new FakeProtector());

        Assert.Empty(store.Profiles);
        Assert.True(store.SettingsWereReset);
        Assert.NotNull(store.LoadWarning);
        Assert.NotNull(store.CorruptBackupPath);
        Assert.Matches(@"settings\.json\.corrupt-\d{14}$", store.CorruptBackupPath);
        Assert.Equal("{ not json", File.ReadAllText(store.CorruptBackupPath!));
    }

    [Fact]
    public void HealthySettings_HaveNoWarning()
    {
        using var dir = new TempDir();
        var store = ProfileStore.Load(new AppPaths(dir.Path, false), new FakeProtector());

        Assert.Null(store.LoadWarning);
        Assert.False(store.SettingsWereReset);
        Assert.False(store.IsReadOnly);
    }

    [Fact]
    public void NewerVersion_IsKeptUntouched_AndRefusesToSave()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        const string newer = "{\"version\": 7, \"profiles\": [], \"futureThing\": true}";
        File.WriteAllText(paths.SettingsFile, newer);

        var store = ProfileStore.Load(paths, new FakeProtector());

        Assert.True(store.IsReadOnly);
        Assert.NotNull(store.LoadWarning);
        Assert.False(store.SettingsWereReset);
        Assert.Throws<SettingsReadOnlyException>(() => store.Add(Xtream(), ProfileSecrets.None));
        Assert.Empty(store.Profiles);
        store.SaveWindow(new WindowPlacement(1, 2, 3, 4, false)); // silently skipped
        Assert.Equal(newer, File.ReadAllText(paths.SettingsFile));
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));
    }

    [Fact]
    public void OlderVersion_IsMigratedAndSavedAsCurrent()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        File.WriteAllText(paths.SettingsFile, "{\"version\": 0, \"profiles\": []}");

        var store = ProfileStore.Load(paths, new FakeProtector());
        store.Add(Xtream(), ProfileSecrets.None);

        Assert.False(store.IsReadOnly);
        Assert.Contains($"\"version\": {SettingsFile.CurrentVersion}", File.ReadAllText(paths.SettingsFile));
    }

    [Fact]
    public void Save_LeavesNoTempFile()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        var store = ProfileStore.Load(paths, new FakeProtector());
        store.Add(Xtream(), ProfileSecrets.None);
        store.Add(Xtream("p2"), ProfileSecrets.None);

        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));
        Assert.Equal(2, ProfileStore.Load(paths, new FakeProtector()).Profiles.Count);
    }

    [Fact]
    public void GetSecrets_ForRemovedProfile_IsCredentialsNeeded()
    {
        using var dir = new TempDir();
        var store = ProfileStore.Load(new AppPaths(dir.Path, false), new FakeProtector());
        var profile = Xtream();
        store.Add(profile, new ProfileSecrets(null, "a", "b"));
        store.Remove(profile.Id);

        var ex = Assert.Throws<SourceException>(() => store.GetSecrets(profile));

        Assert.Equal(SyncErrorKind.CredentialsNeeded, ex.Kind);
    }

    [Fact]
    public void MergeStreamCredentials_AppendsOnly_AndKeepsConcurrentChanges()
    {
        using var dir = new TempDir();
        var store = ProfileStore.Load(new AppPaths(dir.Path, false), new FakeProtector());
        var profile = Xtream();
        store.Add(profile, ProfileSecrets.None);
        store.MergeStreamCredentials(profile.Id, [new StreamCredential("a", "1")]);

        // A concurrent Update (e.g. the user edits the source while a sync runs) stored another pair.
        store.SetStreamCredentials(profile.Id, [new StreamCredential("a", "1"), new StreamCredential("b", "2")]);
        store.MergeStreamCredentials(profile.Id, [new StreamCredential("a", "1"), new StreamCredential("c", "3")]);

        Assert.Equal([new StreamCredential("a", "1"), new StreamCredential("b", "2"), new StreamCredential("c", "3")],
            store.GetSecrets(profile).StreamCredentials);
        store.Remove(profile.Id);
        store.MergeStreamCredentials(profile.Id, [new StreamCredential("z", "9")]); // removed profile: ignored
    }

    [Fact]
    public void IncompleteProfile_IsNeitherListedNorActive_UntilSetActive()
    {
        using var dir = new TempDir();
        var store = ProfileStore.Load(new AppPaths(dir.Path, false), new FakeProtector());

        store.Add(Xtream("w"), new ProfileSecrets(null, "a", "b"), setupComplete: false);

        Assert.Null(store.Active);
        Assert.Empty(store.Profiles);
        Assert.Equal("a", store.GetSecrets(Xtream("w")).XtreamUsername); // the wizard's sync still reads its secrets
        store.SetActive("w");
        Assert.Equal("w", store.Active?.Id);
        Assert.Single(store.Profiles);
    }

    [Fact]
    public void IncompleteProfile_WithoutCatalog_IsPrunedAtLoad_WithItsDatabaseFiles()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        var store = ProfileStore.Load(paths, new FakeProtector());
        store.Add(Xtream("done"), ProfileSecrets.None);
        store.Add(Xtream("half"), ProfileSecrets.None, setupComplete: false);
        File.WriteAllText(paths.ProfileDatabase("half"), "not a catalog");

        var restarted = ProfileStore.Load(paths, new FakeProtector());

        Assert.Equal("done", restarted.Active?.Id);
        Assert.False(File.Exists(paths.ProfileDatabase("half")));
        Assert.DoesNotContain("half", File.ReadAllText(paths.SettingsFile), StringComparison.Ordinal);
    }

    [Fact]
    public async Task IncompleteProfile_WithAFinishedCatalog_IsKeptAndCompleted()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        var store = ProfileStore.Load(paths, new FakeProtector());
        store.Add(Xtream("half"), ProfileSecrets.None, setupComplete: false);
        using (var db = new Zapline.Core.Storage.ProfileDatabase(paths.ProfileDatabase("half")))
        {
            await db.InitializeAsync();
            await new Zapline.Core.Storage.CatalogRepository(db).SetStateAsync("last_success", "2026-12-05T00:00:00.0000000+00:00", default);
        }

        var restarted = ProfileStore.Load(paths, new FakeProtector());

        Assert.Equal("half", restarted.Active?.Id);
        Assert.True(File.Exists(paths.ProfileDatabase("half")));
    }

    [Fact]
    public void UnreadableSettingsFile_IsReadOnlyWithAWarning_NotACrash_AndNotOverwritten()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        File.WriteAllText(paths.SettingsFile, "{ \"version\": 1, \"profiles\": [] }");
        using var locked = new FileStream(paths.SettingsFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var store = ProfileStore.Load(paths, new FakeProtector());

        Assert.True(store.IsReadOnly);
        Assert.NotNull(store.LoadWarning);
        Assert.Throws<SettingsReadOnlyException>(() => store.Add(Xtream(), ProfileSecrets.None));
    }

    [Fact]
    public void ConcurrentChanges_AllReachTheFile_InOrder()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        var store = ProfileStore.Load(paths, new FakeProtector());

        Parallel.For(0, 40, i => store.Add(Xtream("p" + i), ProfileSecrets.None));

        Assert.Equal(40, ProfileStore.Load(paths, new FakeProtector()).Profiles.Count);
    }

    [Fact]
    public void Dpapi_RoundTrip_OnWindows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "DPAPI is Windows-only");
        var dpapi = new DpapiSecretProtector();

        var blob = dpapi.Protect("s3cret");

        Assert.DoesNotContain("s3cret", blob);
        Assert.Equal("s3cret", dpapi.Unprotect(blob));
        Assert.Throws<System.Security.Cryptography.CryptographicException>(() => dpapi.Unprotect("bm90IGRwYXBp"));
    }

    [Fact]
    public void GuideAddress_IsProtected_SurvivesUpdates_AndClears()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        var store = ProfileStore.Load(paths, new FakeProtector());
        store.Add(Xtream(), new ProfileSecrets(null, "alice", "s3cret", XmltvUrl: "http://guide.example/x.xml?token=abc"));

        var raw = File.ReadAllText(paths.SettingsFile);
        Assert.DoesNotContain("guide.example", raw);
        Assert.Contains("protectedXmltvUrl", raw);

        store.Update(store.Profiles[0] with { Name = "Renamed" }, new ProfileSecrets(null, "alice", "s3cret"));
        Assert.Equal("http://guide.example/x.xml?token=abc", store.GetSecrets(store.Profiles[0]).XmltvUrl);

        store.SetXmltvUrl("p1", null);
        Assert.Null(ProfileStore.Load(paths, new FakeProtector()).GetSecrets(store.Profiles[0]).XmltvUrl);
    }

    [Fact]
    public void GuideOffsetAndInterval_RoundTrip_WithDefaults()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        var store = ProfileStore.Load(paths, new FakeProtector());
        store.Add(Xtream(), new ProfileSecrets(null, "alice", "s3cret"));

        Assert.Equal((0.0, 12), (store.Profiles[0].EpgOffsetHours, store.Profiles[0].EpgRefreshHours));
        store.SetEpgOffset("p1", -1.5);

        var again = ProfileStore.Load(paths, new FakeProtector()).Profiles[0];
        Assert.Equal(-1.5, again.EpgOffsetHours);
        Assert.Equal(TimeSpan.FromHours(-1.5), again.EpgOffset);
        Assert.Equal(TimeSpan.FromHours(12), again.EpgRefreshInterval);
    }

    [Fact]
    public void SetEpgOffset_IgnoresNaNAndInfinity_ClampsTheRest()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        var store = ProfileStore.Load(paths, new FakeProtector());
        store.Add(Xtream(), new ProfileSecrets(null, "alice", "s3cret"));
        store.SetEpgOffset("p1", 2);

        store.SetEpgOffset("p1", double.NaN);
        store.SetEpgOffset("p1", double.PositiveInfinity);
        Assert.Equal(2.0, ProfileStore.Load(paths, new FakeProtector()).Profiles[0].EpgOffsetHours);

        store.SetEpgOffset("p1", 99);
        Assert.Equal(14.0, ProfileStore.Load(paths, new FakeProtector()).Profiles[0].EpgOffsetHours);
    }

    [Fact]
    public void GuideAddress_IsTrimmed_OnAddAndUpdate_AndBlankClearsIt()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        var store = ProfileStore.Load(paths, new FakeProtector());
        store.Add(Xtream(), new ProfileSecrets(null, "alice", "s3cret", XmltvUrl: "  http://guide.example/x.xml \n"));
        Assert.Equal("http://guide.example/x.xml", store.GetSecrets(store.Profiles[0]).XmltvUrl);

        store.Update(store.Profiles[0], new ProfileSecrets(null, "alice", "s3cret", XmltvUrl: " http://guide.example/y.xml "));
        Assert.Equal("http://guide.example/y.xml", store.GetSecrets(store.Profiles[0]).XmltvUrl);

        store.Update(store.Profiles[0], new ProfileSecrets(null, "alice", "s3cret", XmltvUrl: "   "));
        Assert.Null(store.GetSecrets(store.Profiles[0]).XmltvUrl);
    }

    [Fact]
    public void ProfileSecrets_NeverPrintTheirValues()
    {
        var secrets = new ProfileSecrets("http://m3u.example/p?pw=hunter2", "alice", "s3cret", [new StreamCredential("bob", "pw9")],
            "http://guide.example/x.xml?token=abc");

        var text = secrets.ToString() + secrets.StreamCredentials![0];

        foreach (var secret in new[] { "hunter2", "alice", "s3cret", "bob", "pw9", "token=abc", "guide.example" })
        {
            Assert.DoesNotContain(secret, text);
        }
    }

    [Fact]
    public void Updates_DefaultOn_AndAnOldFileReadsAsOn()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        Assert.True(UpdateSettings.Default.CheckOnStart);
        Assert.True(ProfileStore.Load(paths, new FakeProtector()).Updates.CheckOnStart); // no file

        File.WriteAllText(paths.SettingsFile, "{ \"version\": 1, \"profiles\": [], \"playback\": { \"deinterlace\": false } }");
        var store = ProfileStore.Load(paths, new FakeProtector());
        Assert.True(store.Updates.CheckOnStart); // a pre-M5 file
        Assert.False(store.Playback.Deinterlace);
    }

    [Fact]
    public void Updates_RoundTrip_AsCamelCaseJson_AndLeaveTheRestAlone()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        var store = ProfileStore.Load(paths, new FakeProtector());
        store.Add(Xtream(), new ProfileSecrets(null, "alice", "s3cret"));
        store.SetPlayback(new PlaybackSettings(BufferMegabytes: 128));
        var changes = 0;
        store.Changed += () => changes++;

        store.SetUpdates(new UpdateSettings(CheckOnStart: false));

        Assert.Equal(1, changes);
        var raw = File.ReadAllText(paths.SettingsFile);
        Assert.Contains("\"updates\"", raw, StringComparison.Ordinal);
        Assert.Contains("\"checkOnStart\": false", raw, StringComparison.Ordinal);
        Assert.Contains($"\"version\": {SettingsFile.CurrentVersion}", raw, StringComparison.Ordinal);
        var reloaded = ProfileStore.Load(paths, new FakeProtector());
        Assert.False(reloaded.Updates.CheckOnStart);
        Assert.Equal(128, reloaded.Playback.BufferMegabytes);
        Assert.Equal("p1", Assert.Single(reloaded.Profiles).Id);

        reloaded.SetUpdates(UpdateSettings.Default);
        Assert.True(ProfileStore.Load(paths, new FakeProtector()).Updates.CheckOnStart);
    }

    [Fact]
    public void Updates_InANewerFile_AreReadOnly()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        File.WriteAllText(paths.SettingsFile, $"{{ \"version\": {SettingsFile.CurrentVersion + 1}, \"profiles\": [] }}");
        var store = ProfileStore.Load(paths, new FakeProtector());

        Assert.True(store.Updates.CheckOnStart);
        Assert.Throws<SettingsReadOnlyException>(() => store.SetUpdates(new UpdateSettings(false)));
    }
}
