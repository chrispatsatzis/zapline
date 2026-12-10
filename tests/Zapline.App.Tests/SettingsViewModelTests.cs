using System.Net;
using System.Reflection;
using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core.Models;
using Zapline.Core.Profiles;

namespace Zapline.App.Tests;

public sealed class SettingsViewModelTests
{
    internal const string Password = "s3cret-Pa55";
    internal const string Username = "alice-xt";

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    /// <summary>A fake Xtream login answer; the catalog actions are never requested.</summary>
    private static Task<HttpResponseMessage> XtreamServer(HttpRequestMessage r, CancellationToken _) => Task.FromResult(
        r.RequestUri!.AbsolutePath.EndsWith("player_api.php", StringComparison.Ordinal) && !r.RequestUri.Query.Contains("action=", StringComparison.Ordinal)
            ? Json("""{"user_info":{"auth":1,"status":"Active","exp_date":"1924992000","max_connections":"2","active_cons":"1","is_trial":"0","allowed_output_formats":["m3u8","ts"]},"server_info":{}}""")
            : new HttpResponseMessage(HttpStatusCode.NotFound));

    /// <summary>The test library (M3U file, active) plus an Xtream source on the fake server; Settings open. Task 14 reuses it.</summary>
    internal static async Task<(TestLibrary Lib, SettingsViewModel Page, Profile Xtream)> Open()
    {
        var lib = await TestLibrary.CreateAsync(http: XtreamServer); // one fake client for sync and shell: nothing reaches the network
        var xtream = new Profile(ProfileStore.NewId(), "My Xtream", SourceKind.Xtream, null, "http://xt.test:8080", Profile.DefaultUserAgent,
            LiveFormat.M3u8, 24);
        lib.Cat.Store.Add(xtream, new ProfileSecrets(null, Username, Password));
        await lib.Shell.ShowSettingsCommand.ExecuteAsync(null);
        var page = (SettingsViewModel)lib.Shell.CurrentPage!;
        await TestCatalog.Until(() => page.Sources.Count == 2 && !page.IsLoading);
        return (lib, page, xtream);
    }

    private static Profile Active(TestLibrary lib) => lib.Cat.Store.Profiles.Single(p => p.Id == lib.Cat.Store.Active!.Id);

    private static void CorruptStoredPassword(ProfileStore store, string id)
    {
        var file = typeof(ProfileStore).GetField("_file", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(store)!;
        var profiles = (System.Collections.IEnumerable)file.GetType().GetProperty("Profiles")!.GetValue(file)!;
        foreach (var p in profiles)
        {
            if ((string)p.GetType().GetProperty("Id")!.GetValue(p)! == id)
            {
                p.GetType().GetProperty("ProtectedXtreamPassword")!.SetValue(p, "fake:!!not-base64!!");
            }
        }
    }

    internal static IEnumerable<string> Strings(object vm) => vm.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.PropertyType == typeof(string) && p.GetIndexParameters().Length == 0)
        .Select(p => p.GetValue(vm) as string).OfType<string>();

    [AvaloniaFact]
    public async Task Sources_ShowKindAddressAndSync_RefreshOnlyOnTheActiveOne()
    {
        var (lib, page, _) = await Open();
        using var _l = lib;
        var active = page.Sources[0];
        var other = page.Sources[1];

        Assert.True(active.IsActive);
        Assert.Equal("M3U file", active.KindText);
        Assert.StartsWith("Last updated", active.LastSyncText, StringComparison.Ordinal);
        Assert.StartsWith("Updated · 200 channels", active.LastResultText, StringComparison.Ordinal);
        Assert.True(active.CanRefresh);
        Assert.False(other.CanRefresh);
        Assert.True(other.CanSwitch);
        Assert.Equal("xt.test:8080", other.AddressText);
        Assert.Equal("Never updated", other.LastSyncText);
    }

    [AvaloniaFact]
    public async Task CheckAccount_ShowsTheAccount_NeverItsSecrets()
    {
        var (lib, page, _) = await Open();
        using var _l = lib;
        var xt = page.Sources[1];

        await xt.CheckAccountCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => xt.Account is not null);

        Assert.Equal("Active", xt.Account!.Status);
        Assert.Equal("1 of 2 in use", xt.Account.Connections);
        Assert.Equal("No", xt.Account.Trial);
        Assert.Equal("HLS, TS", xt.Account.Formats);
        foreach (var text in Strings(xt).Concat(Strings(xt.Account)).Concat(Strings(page)))
        {
            Assert.DoesNotContain(Password, text, StringComparison.Ordinal);
            Assert.DoesNotContain(Username, text, StringComparison.Ordinal);
        }
    }

    [AvaloniaFact]
    public async Task Edit_EmptyPasswordKeepsTheStoredOne()
    {
        var (lib, page, xtream) = await Open();
        using var _l = lib;
        var xt = page.Sources[1];
        xt.EditCommand.Execute(null);
        var editor = xt.Editor!;
        Assert.Equal("", editor.Password);
        Assert.Equal("", editor.Username); // D11: shown as the placeholder "Unchanged" only; never read back

        editor.Name = "Renamed";
        editor.UserAgent = "MyUA/2";
        await editor.SaveCommand.ExecuteAsync(null);

        var saved = lib.Cat.Store.Profiles.Single(p => p.Id == xtream.Id);
        Assert.Equal("Renamed", saved.Name);
        Assert.Equal("MyUA/2", saved.UserAgent);
        Assert.Equal(Password, lib.Cat.Store.GetSecrets(saved).XtreamPassword);
        Assert.Equal(Username, lib.Cat.Store.GetSecrets(saved).XtreamUsername);
        Assert.Null(xt.Editor);
    }

    [AvaloniaFact]
    public async Task Edit_RejectsABadServer()
    {
        var (lib, page, _) = await Open();
        using var _l = lib;
        var xt = page.Sources[1];
        xt.EditCommand.Execute(null);
        xt.Editor!.Server = "not a url";
        await xt.Editor.SaveCommand.ExecuteAsync(null);

        Assert.NotNull(xt.Editor);
        Assert.NotNull(xt.Editor.Error);
    }

    [AvaloniaFact]
    public async Task Delete_NonActive_RemovesItAndItsData_ActiveSwitchesToTheNext()
    {
        var (lib, page, xtream) = await Open();
        using var _l = lib;

        // A profile's data is its database file (+ -wal/-shm); Settings' row read already opened it (review C15).
        var dbFile = lib.Cat.Paths.ProfileDatabase(xtream.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(dbFile)!);
        if (!File.Exists(dbFile))
        {
            File.WriteAllText(dbFile, "");
        }

        await page.Sources[1].DeleteCommand.ExecuteAsync(null); // the view asks first; the command runs after "Delete"
        Assert.DoesNotContain(lib.Cat.Store.Profiles, p => p.Id == xtream.Id);
        Assert.False(File.Exists(dbFile));
        Assert.Single(page.Sources);

        // Deleted ids are tombstoned by SyncService ("ids are never reused"): the replacement gets a new id (review I11).
        var again = xtream with { Id = ProfileStore.NewId() };
        lib.Cat.Store.Add(again, new ProfileSecrets(null, Username, Password));
        await page.RefreshAsync();
        await page.Sources[0].DeleteCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => lib.Cat.Store.Active?.Id == again.Id);
    }

    [AvaloniaFact]
    public async Task DeleteProfile_Active_ClosesSearchAndStopsTheIndexerBeforeItsFilesGo()
    {
        var (lib, _, _) = await Open();
        using var _l = lib;
        var oldId = lib.Cat.Profile.Id;
        var oldIndexer = lib.Shell.SearchIndexer;
        Assert.NotNull(oldIndexer);
        var dbFile = lib.Cat.Paths.ProfileDatabase(oldId);

        lib.Shell.OpenSearchCommand.Execute(null);
        Assert.True(lib.Shell.IsSearchOpen);

        await lib.Shell.DeleteProfileAsync(oldId);

        Assert.False(lib.Shell.IsSearchOpen);
        Assert.NotSame(oldIndexer, lib.Shell.SearchIndexer); // the old one was stopped and replaced by the next profile's
        Assert.DoesNotContain(lib.Cat.Store.Profiles, p => p.Id == oldId);
        Assert.False(File.Exists(dbFile));
        Assert.False(File.Exists(dbFile + "-wal"));
        Assert.False(File.Exists(dbFile + "-shm"));
        Assert.NotEqual(oldId, lib.Cat.Store.Active?.Id);
        Assert.IsType<SettingsViewModel>(lib.Shell.CurrentPage); // the next source's page: Settings stays open

        // Nothing came back after the old indexer and the old library settled: the order was close, then delete.
        await TestCatalog.SettleAsync();
        Assert.False(File.Exists(dbFile));
        Assert.False(File.Exists(dbFile + "-wal"));
        Assert.False(File.Exists(dbFile + "-shm"));
    }

    [AvaloniaFact]
    public async Task DeleteProfile_TheLastSource_ShowsOnboarding()
    {
        using var lib = await TestLibrary.CreateAsync();
        var id = lib.Cat.Profile.Id;

        Assert.Null(await lib.Shell.DeleteProfileAsync(id));

        Assert.Empty(lib.Cat.Store.Profiles);
        Assert.IsType<OnboardingViewModel>(lib.Shell.CurrentPage);
        Assert.False(File.Exists(lib.Cat.Paths.ProfileDatabase(id)));
    }

    [AvaloniaFact]
    public async Task EditingTheActiveSource_ReopensLiveWithTheStoredRecord_KeepingTheCategory()
    {
        var (lib, page, _) = await Open();
        using var _l = lib;
        lib.Shell.ShowLiveCommand.Execute(null);
        var live = lib.Shell.Live!;
        var group = live.Categories.First(c => c.Name.StartsWith("Group", StringComparison.Ordinal));
        live.SelectedCategory = group;
        await TestCatalog.Until(() => live.Channels is not null && !live.IsListLoading);
        await lib.Shell.ShowSettingsCommand.ExecuteAsync(null);
        page = (SettingsViewModel)lib.Shell.CurrentPage!;

        var row = page.Sources[0];
        row.EditCommand.Execute(null);
        row.Editor!.UserAgent = "MyUA/3";
        row.Editor.RefreshHours = 6;
        await row.Editor.SaveCommand.ExecuteAsync(null);
        Assert.Null(row.Editor?.Error);

        Assert.Equal(6, Active(lib).RefreshHours);
        Assert.IsType<SettingsViewModel>(lib.Shell.CurrentPage);
        lib.Shell.ShowLiveCommand.Execute(null);
        Assert.NotSame(live, lib.Shell.Live);
        Assert.Equal("MyUA/3", lib.Shell.Live!.Profile.UserAgent); // Live was reopened with the stored record
        Assert.Equal(6, lib.Shell.Live.Profile.RefreshHours);
        Assert.Equal(group.Key, lib.Shell.Live.SelectedCategory?.Key);
    }

    [AvaloniaFact]
    public async Task EditWithUnreadableSecrets_OnlyAUsernameTyped_IsRefusedWithAFixedText_AndNothingIsSaved()
    {
        var (lib, page, xtream) = await Open();
        using var _l = lib;
        CorruptStoredPassword(lib.Cat.Store, xtream.Id);

        var row = page.Sources[1];
        row.EditCommand.Execute(null);
        row.Editor!.Username = "new-user";
        row.Editor.Name = "Renamed";
        await row.Editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal($"Saved credentials can't be read on this {(OperatingSystem.IsMacOS() ? "Mac" : "PC")}. Enter the username and password again.", row.Editor.Error);
        Assert.Equal("My Xtream", lib.Cat.Store.Profiles.Single(p => p.Id == xtream.Id).Name);
        Assert.DoesNotContain("new-user", row.Editor.Error, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public async Task EditingARemovedSource_ReportsAFixedText()
    {
        var (lib, page, xtream) = await Open();
        using var _l = lib;
        var row = page.Sources[1];
        row.EditCommand.Execute(null);
        row.Editor!.Name = "Renamed";
        lib.Cat.Store.Remove(xtream.Id);

        await row.Editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("This source no longer exists.", row.Editor.Error);
    }

    [AvaloniaFact]
    public async Task EditingAMissingM3uFile_IsRefusedOffTheUiThread()
    {
        var (lib, page, _) = await Open();
        using var _l = lib;
        var row = page.Sources[0];
        row.EditCommand.Execute(null);
        row.Editor!.M3uFilePath = Path.Combine(lib.Cat.Paths.DataRoot, "missing.m3u");
        await row.Editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("That file doesn't exist.", row.Editor.Error);
    }

    [AvaloniaFact]
    public async Task RefreshingTheList_KeepsAnOpenEditorAndItsTypedText()
    {
        var (lib, page, _) = await Open();
        using var _l = lib;
        var other = page.Sources[1];
        other.EditCommand.Execute(null);
        other.Editor!.Password = "typing-in-progress";

        var first = page.Sources[0];
        first.EditCommand.Execute(null);
        first.Editor!.Name = "Renamed first";
        await first.Editor.SaveCommand.ExecuteAsync(null);

        Assert.Same(other, page.Sources[1]);
        Assert.NotNull(other.Editor);
        Assert.Equal("typing-in-progress", other.Editor.Password);
        Assert.Equal("Renamed first", page.Sources[0].Name);
    }

    [AvaloniaFact]
    public async Task OpeningSettings_DoesNotCreateADatabaseForANeverSyncedSource()
    {
        var (lib, page, xtream) = await Open();
        using var _l = lib;
        Assert.False(File.Exists(lib.Cat.Paths.ProfileDatabase(xtream.Id)));
        Assert.Equal("Never updated", page.Sources[1].LastSyncText);
    }

    [AvaloniaFact]
    public async Task CheckAccount_ATimeout_ShowsAFixedText_NotAnEmptyCard()
    {
        using var lib = await TestLibrary.CreateAsync(http: (_, _) => throw new InvalidOperationException("unexpected"));
        var xtream = new Profile(ProfileStore.NewId(), "My Xtream", SourceKind.Xtream, null, "http://xt.test:8080", Profile.DefaultUserAgent,
            LiveFormat.M3u8, 24);
        lib.Cat.Store.Add(xtream, new ProfileSecrets(null, Username, Password));
        await lib.Shell.ShowSettingsCommand.ExecuteAsync(null);
        var page = (SettingsViewModel)lib.Shell.CurrentPage!;
        await TestCatalog.Until(() => page.Sources.Count == 2 && !page.IsLoading);

        var row = page.Sources[1];
        await row.CheckAccountCommand.ExecuteAsync(null);

        Assert.Equal("Couldn't check the account. Try again.", row.AccountError);
        Assert.Null(row.Account);
        Assert.False(row.IsCheckingAccount);
    }

    [AvaloniaFact]
    public async Task OpeningSettings_StopsLive()
    {
        using var lib = await TestLibrary.CreateAsync();
        var live = lib.Shell.Live!;
        await live.Channels!.EnsurePageAsync(0);
        live.SelectedChannel = live.Channels[0];
        await TestCatalog.Until(() => lib.Player.Loads.Count == 1);
        await lib.Shell.ShowSettingsCommand.ExecuteAsync(null);
        Assert.False(lib.Shell.Player.HasStream);
    }

    /// <summary>I1: Settings → Guide shows the active profile's stored offset (it is only ever loaded by ShowGuideAsync).</summary>
    [AvaloniaFact]
    public async Task SettingsGuideCard_ShowsTheStoredOffset()
    {
        using var lib = await TestLibrary.CreateAsync();
        lib.Cat.Store.SetEpgOffset(lib.Cat.Profile.Id, 2);
        await lib.Shell.ShowSettingsCommand.ExecuteAsync(null);
        Assert.Equal(2m, lib.Shell.GuideOffsetHours); // fails: 0 (never loaded)
    }

    /// <summary>I2: saving a source edit writes back the stale EpgOffsetHours of the snapshot the row was built from.</summary>
    [AvaloniaFact]
    public async Task EditingASource_KeepsAGuideOffsetSetOnTheSamePage()
    {
        var (lib, page, _) = await SettingsViewModelTests.Open();
        using var _l = lib;
        lib.Shell.GuideOffsetHours = 3; // Settings → Guide card, same page
        await TestCatalog.Until(() => Active(lib).EpgOffsetHours == 3);

        var row = page.Sources[0];
        row.EditCommand.Execute(null);
        row.Editor!.Name = "Renamed";
        await row.Editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal("Renamed", Active(lib).Name);
        Assert.Equal(3, Active(lib).EpgOffsetHours); // fails: 0
    }

    /// <summary>I3: an edit of the active source (user-agent here; server and live format the same way) never reaches Live.</summary>
    [AvaloniaFact]
    public async Task EditingTheActiveSource_LivePlaysWithTheNewUserAgent()
    {
        var (lib, page, _) = await SettingsViewModelTests.Open();
        using var _l = lib;
        var row = page.Sources[0];
        row.EditCommand.Execute(null);
        row.Editor!.UserAgent = "MyUA/2";
        await row.Editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal("MyUA/2", Active(lib).UserAgent);

        lib.Shell.ShowLiveCommand.Execute(null);
        var live = lib.Shell.Live!;
        await live.Channels!.EnsurePageAsync(0);
        var before = lib.Player.Loads.Count;
        live.SelectedChannel = live.Channels[3];
        await TestCatalog.Until(() => lib.Player.Loads.Count > before);
        Assert.Equal("MyUA/2", lib.Player.Loads[^1].UserAgent); // fails: Zapline's default (Live keeps the old Profile record)
    }

    /// <summary>I4: the "Credentials needed" recovery path. Re-typing the account in Edit must work when the stored secrets can't be read.</summary>
    [AvaloniaFact]
    public async Task EditWithUnreadableSecrets_SavesTheTypedAccount()
    {
        var (lib, page, xtream) = await SettingsViewModelTests.Open();
        using var _l = lib;
        CorruptStoredPassword(lib.Cat.Store, xtream.Id); // what a moved portable folder looks like to DPAPI

        var row = page.Sources[1];
        row.EditCommand.Execute(null);
        row.Editor!.Username = "new-user";
        row.Editor.Password = "new-pass";
        var ex = await Record.ExceptionAsync(() => row.Editor.SaveCommand.ExecuteAsync(null));
        Assert.Null(ex); // fails: SourceException (CredentialsNeeded) escapes the command
        Assert.Equal("new-pass", lib.Cat.Store.GetSecrets(xtream).XtreamPassword);
    }

    /// <summary>I5: one source whose database can't be opened (newer schema, corrupt file) must not leave Settings empty and loading.</summary>
    [AvaloniaFact]
    public async Task OneUnreadableSourceDatabase_StillListsEverySource()
    {
        using var lib = await TestLibrary.CreateAsync();
        var broken = lib.Cat.AddSecondProfile();
        var file = lib.Cat.Paths.ProfileDatabase(broken.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, new string('x', 4096)); // "file is not a database"

        var ex = await Record.ExceptionAsync(() => lib.Shell.ShowSettingsCommand.ExecuteAsync(null));
        Assert.Null(ex); // fails: SqliteException
        var page = Assert.IsType<SettingsViewModel>(lib.Shell.CurrentPage);
        Assert.False(page.IsLoading);
        Assert.Equal(2, page.Sources.Count); // so the broken one can be deleted from here
    }

    /// <summary>I6: deleting the active source when settings.json is read-only must leave the app usable.</summary>
    [AvaloniaFact]
    public async Task DeleteActive_ReadOnlySettings_ReportsAndKeepsTheSourceOpen()
    {
        var (lib, page, _) = await SettingsViewModelTests.Open();
        using var _l = lib;
        typeof(ProfileStore).GetField("_readOnly", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(lib.Cat.Store, true);
        var activeId = lib.Cat.Store.Active!.Id;

        var ex = await Record.ExceptionAsync(() => lib.Shell.DeleteProfileAsync(activeId));
        Assert.Null(ex); // fails: SettingsReadOnlyException from SetActive, after Live and the library were already closed
        lib.Shell.ShowLiveCommand.Execute(null);
        Assert.IsType<LiveViewModel>(lib.Shell.CurrentPage);
    }

    /// <summary>M: unhiding a Live category from Settings resets Live to "All channels" (InitializeAsync, not ReloadAsync).</summary>
    [AvaloniaFact]
    public async Task UnhideLiveCategory_KeepsLivesSelectedCategory()
    {
        var (lib, page, _) = await SettingsViewModelTests.Open();
        using var _l = lib;
        lib.Shell.ShowLiveCommand.Execute(null);
        var live = lib.Shell.Live!;
        var group = live.Categories.First(c => c.Key.Contains("Group", StringComparison.Ordinal) || c.Name.StartsWith("Group", StringComparison.Ordinal));
        live.SelectedCategory = group;
        await TestCatalog.Until(() => live.Channels is not null && !live.IsListLoading);
        var other = live.Categories.Last(c => c.Name.StartsWith("Group", StringComparison.Ordinal) && c.Key != group.Key);
        await lib.Shell.Library!.SetCategoryHiddenAsync(ItemKind.Live, other.Key, true, CancellationToken.None);

        await lib.Shell.ShowSettingsCommand.ExecuteAsync(null);
        page = (SettingsViewModel)lib.Shell.CurrentPage!;
        var row = page.HiddenCategories.Single(r => r.Key == other.Key);
        await page.UnhideCommand.ExecuteAsync(row);

        lib.Shell.ShowLiveCommand.Execute(null);
        await TestCatalog.Until(() => !live.IsListLoading);
        Assert.Equal(group.Key, live.SelectedCategory?.Key); // fails: All channels
    }

    /// <summary>
    /// M: SyncService.OpenDatabaseAsync does not refuse a deleted id, so any late reader recreates the deleted file. Settings'
    /// RefreshAsync holds a profile list taken before its awaits, so a refresh that overlaps a delete makes exactly this call.
    /// </summary>
    [AvaloniaFact]
    public async Task ALateRead_AfterDelete_DoesNotRecreateTheDatabase()
    {
        var (lib, _, xtream) = await SettingsViewModelTests.Open();
        using var _l = lib;
        var file = lib.Cat.Paths.ProfileDatabase(xtream.Id);
        Assert.Null(await lib.Shell.DeleteProfileAsync(xtream.Id));
        Assert.False(File.Exists(file));

        try
        {
            await lib.Cat.Sync.GetLastSuccessAsync(xtream); // what the overlapping RefreshAsync loop does next
        }
        catch (Exception)
        {
            // refusing is fine
        }

        Assert.False(File.Exists(file)); // fails: the file is back (empty v6 schema)
    }
}
