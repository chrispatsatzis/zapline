using Avalonia.Headless.XUnit;
using System.ComponentModel;
using System.Net;
using Zapline.App.ViewModels;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Sync;

namespace Zapline.App.Tests;

public sealed class OnboardingViewModelTests
{
    private static (OnboardingViewModel Vm, ProfileStore Store, string Root) Make(HttpClient? http = null, bool existingProfile = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "zapline-onb-tests", Guid.NewGuid().ToString("N"));
        var paths = new Core.AppPaths(root, false);
        paths.EnsureCreated();
        var store = ProfileStore.Load(paths, new FakeProtector());
        if (existingProfile)
        {
            store.Add(new Profile("p0", "Existing", SourceKind.M3uFile, Path.Combine(root, "old.m3u"), null, Profile.DefaultUserAgent, LiveFormat.Ts, 24),
                ProfileSecrets.None);
        }

        http ??= XtreamResponses.Client();
        var vm = new OnboardingViewModel(store, new SyncService(store, paths, http, TimeProvider.System), http, TimeProvider.System);
        return (vm, store, root);
    }

    [AvaloniaFact]
    public void StartsInXtreamMode_ConnectNeedsAllFields()
    {
        var (vm, _, _) = Make();
        Assert.Equal(OnboardingMode.Xtream, vm.Mode);
        Assert.False(vm.ConnectCommand.CanExecute(null));
        vm.ServerText = "h:8080";
        vm.Username = "u";
        vm.Password = "p";
        Assert.True(vm.ConnectCommand.CanExecute(null));
        Assert.Equal("http://h:8080", vm.NormalizedServer);
    }

    [AvaloniaFact]
    public void Connect_PasswordOfOnlySpaces_IsNotEnough()
    {
        var (vm, _, _) = Make();
        (vm.ServerText, vm.Username, vm.Password) = ("h:8080", "u", "   ");
        Assert.False(vm.ConnectCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task Connect_TrimsServerUserAndPassword_AndSavesThemTrimmed()
    {
        var handler = new FakeHttpHandler(r => XtreamResponses.Respond(r));
        var (vm, store, _) = Make(new HttpClient(handler));
        (vm.ServerText, vm.Username, vm.Password) = ("  h:8080  ", "  alice\t", "s3cret \n");

        await vm.ConnectCommand.ExecuteAsync(null);

        Assert.Equal(OnboardingStep.Account, vm.Step);
        Assert.Contains("username=alice&password=s3cret", handler.Urls[0]);
        await vm.SaveAndSyncCommand.ExecuteAsync(null);
        var profile = Assert.Single(store.Profiles);
        var secrets = store.GetSecrets(profile);
        Assert.Equal("alice", secrets.XtreamUsername);
        Assert.Equal("s3cret", secrets.XtreamPassword);
        Assert.Equal("http://h:8080", profile.XtreamServer);
    }

    [AvaloniaFact]
    public async Task M3uUrl_IsSavedTrimmed()
    {
        var (vm, store, _) = Make(new HttpClient(new FakeHttpHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(TestCatalog.Playlist(3, 1)) })));
        vm.Mode = OnboardingMode.M3uUrl;
        vm.M3uUrl = "  " + Link + " \n";

        await vm.ConnectCommand.ExecuteAsync(null);

        var profile = Assert.Single(store.Profiles);
        Assert.Equal(Link, store.GetSecrets(profile).M3uUrl);
    }

    [AvaloniaFact]
    public void PastingFullXtreamUrl_PrefillsLogin()
    {
        var (vm, _, _) = Make();
        vm.ServerText = "http://h:8080/get.php?username=alice&password=s3cret&type=m3u_plus&output=ts";

        Assert.Equal("http://h:8080", vm.ServerText);
        Assert.Equal("alice", vm.Username);
        Assert.Equal("s3cret", vm.Password);
    }

    [AvaloniaFact]
    public async Task Connect_GoodLogin_ShowsAccount()
    {
        var (vm, _, _) = Make();
        (vm.ServerText, vm.Username, vm.Password) = ("h:8080", "alice", "s3cret");

        await vm.ConnectCommand.ExecuteAsync(null);

        Assert.Equal(OnboardingStep.Account, vm.Step);
        Assert.Equal("Active · expires 1 Jan 2030 · 1 of 2 connections", vm.AccountSummary);
        Assert.Equal(LiveFormat.M3u8, vm.LiveFormat);
        Assert.Null(vm.ErrorText);
    }

    [AvaloniaFact]
    public async Task SwitchingMode_ClearsTheErrorOfTheOtherForm()
    {
        var (vm, _, _) = Make(XtreamResponses.Client(XtreamResponses.BadAuth));
        (vm.ServerText, vm.Username, vm.Password) = ("h:8080", "alice", "wrong");
        await vm.ConnectCommand.ExecuteAsync(null);
        Assert.NotNull(vm.ErrorText);

        vm.UseM3uUrlCommand.Execute(null);

        Assert.Equal(OnboardingMode.M3uUrl, vm.Mode);
        Assert.Null(vm.ErrorText);
    }

    [AvaloniaFact]
    public async Task Connect_BadLogin_ShowsExactError()
    {
        var (vm, _, _) = Make(XtreamResponses.Client(XtreamResponses.BadAuth));
        (vm.ServerText, vm.Username, vm.Password) = ("h:8080", "alice", "wrong");

        await vm.ConnectCommand.ExecuteAsync(null);

        Assert.Equal(OnboardingStep.Source, vm.Step);
        Assert.Equal("Wrong username or password.", vm.ErrorText);
    }

    [AvaloniaFact]
    public void M3uUrlThatIsXtream_OffersApi_DefaultOn()
    {
        var (vm, _, _) = Make();
        vm.Mode = OnboardingMode.M3uUrl;
        vm.M3uUrl = "http://h:8080/get.php?username=alice&password=s3cret&type=m3u_plus";

        Assert.True(vm.ShowXtreamOffer);
        Assert.True(vm.UseXtreamInstead);
        Assert.Equal("http://h:8080/get.php?username=***&password=***&type=m3u_plus", vm.MaskedM3uUrl);
    }

    [AvaloniaFact]
    public async Task M3uUrlThatIsXtream_ConnectUsesApi()
    {
        var (vm, _, _) = Make();
        vm.Mode = OnboardingMode.M3uUrl;
        vm.M3uUrl = "http://h:8080/get.php?username=alice&password=s3cret&type=m3u_plus";

        await vm.ConnectCommand.ExecuteAsync(null);

        Assert.Equal(OnboardingMode.Xtream, vm.Mode);
        Assert.Equal(OnboardingStep.Account, vm.Step);
        Assert.Equal(("http://h:8080", "alice"), (vm.ServerText, vm.Username));
    }

    [AvaloniaFact]
    public async Task SaveAndSync_StoresProfile_ReportsProgress_Completes()
    {
        var (vm, store, _) = Make();
        (vm.ServerText, vm.Username, vm.Password) = ("h:8080", "alice", "s3cret");
        await vm.ConnectCommand.ExecuteAsync(null);
        Profile? completed = null;
        vm.Completed += p => completed = p;

        await vm.SaveAndSyncCommand.ExecuteAsync(null);

        Assert.NotNull(completed);
        var profile = Assert.Single(store.Profiles);
        Assert.Equal((SourceKind.Xtream, "http://h:8080", LiveFormat.M3u8), (profile.Kind, profile.XtreamServer, profile.LiveFormat));
        Assert.Equal("h", profile.Name);
        Assert.Equal("alice", store.GetSecrets(profile).XtreamUsername);
        Assert.Equal(OnboardingStep.Done, vm.Step);
        Assert.Contains("2", vm.ProgressText);
    }

    [AvaloniaFact]
    public async Task FailedSync_Back_RemovesHalfMadeProfile()
    {
        var (vm, store, root) = Make();
        vm.Mode = OnboardingMode.M3uFile;
        var bad = Path.Combine(root, "bad.m3u");
        await File.WriteAllTextAsync(bad, "<html>no</html>");
        vm.M3uFilePath = bad;

        await vm.SaveAndSyncCommand.ExecuteAsync(null);

        Assert.Equal(OnboardingStep.Failed, vm.Step);
        Assert.Equal("That doesn't look like an M3U playlist.", vm.ErrorText);
        Assert.Empty(store.Profiles); // the half-made profile is stored (its sync needs it) but never listed
        var settings = Path.Combine(root, "settings.json");
        Assert.Contains("bad", await File.ReadAllTextAsync(settings), StringComparison.Ordinal);
        await vm.BackCommand.ExecuteAsync(null);
        Assert.DoesNotContain("bad", await File.ReadAllTextAsync(settings), StringComparison.Ordinal);
        Assert.Empty(store.Profiles);
        Assert.Equal(OnboardingStep.Source, vm.Step);
    }

    [AvaloniaFact]
    public async Task ReadOnlySettings_SaveShowsMessage_NoCrash()
    {
        var root = Path.Combine(Path.GetTempPath(), "zapline-onb-tests", Guid.NewGuid().ToString("N"));
        var paths = new Core.AppPaths(root, false);
        paths.EnsureCreated();
        await File.WriteAllTextAsync(paths.SettingsFile, "{\"version\":999}");
        var store = ProfileStore.Load(paths, new FakeProtector());
        Assert.True(store.IsReadOnly);
        var http = XtreamResponses.Client();
        var vm = new OnboardingViewModel(store, new SyncService(store, paths, http, TimeProvider.System), http, TimeProvider.System);
        (vm.ServerText, vm.Username, vm.Password) = ("h:8080", "alice", "s3cret");
        await vm.ConnectCommand.ExecuteAsync(null);
        var done = false;
        vm.Completed += _ => done = true;

        await vm.SaveAndSyncCommand.ExecuteAsync(null);

        Assert.False(done);
        Assert.Contains("newer version of Zapline", vm.ErrorText, StringComparison.Ordinal);
        Assert.Empty(store.Profiles);
        Assert.NotEqual(OnboardingStep.Syncing, vm.Step);
    }

    [AvaloniaFact]
    public async Task M3uFile_SyncsAndCompletes()
    {
        var (vm, store, root) = Make();
        vm.Mode = OnboardingMode.M3uFile;
        var file = Path.Combine(root, "ok.m3u");
        await File.WriteAllTextAsync(file, TestCatalog.Playlist(12, 2));
        vm.M3uFilePath = file;
        var done = false;
        vm.Completed += _ => done = true;

        await vm.SaveAndSyncCommand.ExecuteAsync(null);

        Assert.True(done);
        Assert.Equal(("ok", SourceKind.M3uFile), (store.Profiles[0].Name, store.Profiles[0].Kind));
    }

    /// <summary>An M3U link whose download never finishes (until cancelled): the wizard sits in its Syncing step.</summary>
    private static (HttpClient Http, FakeHttpHandler Handler) Hanging()
    {
        var handler = new FakeHttpHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        return (new HttpClient(handler), handler);
    }

    private const string Link = "http://prov.example/list.m3u";

    [AvaloniaFact]
    public async Task Cancel_DuringSync_RemovesTheHalfMadeProfile_AndKeepsThePreviousActive()
    {
        var (http, handler) = Hanging();
        var (vm, store, root) = Make(http, existingProfile: true);
        vm.Mode = OnboardingMode.M3uUrl;
        vm.M3uUrl = Link;
        var completed = false;
        var cancelled = 0;
        vm.Completed += _ => completed = true;
        vm.Cancelled += () => cancelled++;
        var connect = vm.ConnectCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => handler.Urls.Count == 1);

        Assert.Single(store.Profiles); // the half-made profile isn't listed (or active) while it is still syncing
        Assert.Equal("p0", store.Active!.Id);
        Assert.True(vm.CanCancel);

        await vm.CancelCommand.ExecuteAsync(null);
        await connect;

        Assert.Equal(1, cancelled);
        Assert.False(completed);
        Assert.Equal("p0", Assert.Single(store.Profiles).Id);
        Assert.Equal("p0", store.Active!.Id);
        Assert.Empty(Directory.GetFiles(Path.Combine(root, "profiles"), "*.db*")); // the abandoned catalog is deleted too
        Assert.NotEqual(OnboardingStep.Done, vm.Step);
    }

    [AvaloniaFact]
    public async Task UnexpectedExceptionWhileChecking_IsAFixedMessage_NotACrash()
    {
        var http = new HttpClient(new FakeHttpHandler((_, _) =>
            throw new InvalidOperationException("boom http://prov.example/player_api.php?username=alice&password=s3cret")));
        var (vm, _, _) = Make(http);
        vm.ServerText = "prov.example";
        vm.Username = "alice";
        vm.Password = "s3cret";

        await vm.ConnectCommand.ExecuteAsync(null);

        Assert.False(vm.IsBusy);
        Assert.NotNull(vm.ErrorText);
        Assert.DoesNotContain("s3cret", vm.ErrorText, StringComparison.Ordinal);
        Assert.DoesNotContain("boom", vm.ErrorText, StringComparison.Ordinal);
        Assert.True(vm.ConnectCommand.CanExecute(null)); // can retry
    }

    [AvaloniaFact]
    public async Task NewProfile_BecomesActive_OnlyAfterItsSyncSucceeds()
    {
        var (vm, store, root) = Make(existingProfile: true);
        vm.Mode = OnboardingMode.M3uFile;
        var file = Path.Combine(root, "ok.m3u");
        await File.WriteAllTextAsync(file, TestCatalog.Playlist(5, 1));
        vm.M3uFilePath = file;
        string? activeWhenCompleted = null;
        Profile? created = null;
        vm.Completed += p =>
        {
            created = p;
            activeWhenCompleted = store.Active?.Id;
        };

        await vm.SaveAndSyncCommand.ExecuteAsync(null);

        Assert.NotNull(created);
        Assert.NotEqual("p0", created.Id);
        Assert.Equal(created.Id, activeWhenCompleted);
    }

    [AvaloniaFact]
    public async Task Cancel_ReportsCanCancelChanges_WhenAProfileIsCreated()
    {
        var (vm, _, root) = Make(existingProfile: true);
        vm.Mode = OnboardingMode.M3uFile;
        var file = Path.Combine(root, "bad.m3u");
        await File.WriteAllTextAsync(file, "<html>no</html>");
        vm.M3uFilePath = file;
        var changes = new List<string?>();
        vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        await vm.SaveAndSyncCommand.ExecuteAsync(null);

        Assert.Contains(nameof(OnboardingViewModel.CanCancel), changes); // a created profile changes what "other profiles" means
        await vm.BackCommand.ExecuteAsync(null);
        Assert.Equal(2, changes.Count(c => c == nameof(OnboardingViewModel.CanCancel)));
    }

    [AvaloniaFact]
    public async Task DoubleSubmit_IsRejected_WhileSavingAndSyncing()
    {
        var (http, handler) = Hanging();
        var (vm, store, root) = Make(http);
        vm.Mode = OnboardingMode.M3uUrl;
        vm.M3uUrl = Link;
        var first = vm.ConnectCommand.ExecuteAsync(null); // the M3U link path saves and syncs straight away
        await TestCatalog.Until(() => handler.Urls.Count == 1);

        Assert.True(vm.IsBusy);
        Assert.False(vm.ConnectCommand.CanExecute(null));
        Assert.False(vm.SaveAndSyncCommand.CanExecute(null));
        await vm.ConnectCommand.ExecuteAsync(null); // reaches the save directly, as a double click would
        await vm.SaveAndSyncCommand.ExecuteAsync(null);

        Assert.Empty(store.Profiles); // still half-made, hence unlisted
        using (var settings = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "settings.json"))))
        {
            Assert.Equal(1, settings.RootElement.GetProperty("profiles").GetArrayLength()); // saved once, not twice
        }

        Assert.Single(handler.Urls);
        vm.CancelSyncCommand.Execute(null);
        await first;
        Assert.Equal(OnboardingStep.Failed, vm.Step);
        Assert.False(vm.IsBusy);
    }

    [AvaloniaFact]
    public async Task EditingTheLoginAfterConnect_InvalidatesIt()
    {
        var (vm, store, _) = Make();
        (vm.ServerText, vm.Username, vm.Password) = ("h:8080", "alice", "s3cret");
        await vm.ConnectCommand.ExecuteAsync(null);
        Assert.Equal(OnboardingStep.Account, vm.Step);
        Assert.True(vm.SaveAndSyncCommand.CanExecute(null));

        vm.Password = "something-else";

        Assert.Equal(OnboardingStep.Source, vm.Step);
        Assert.Null(vm.AccountSummary);
        Assert.False(vm.SaveAndSyncCommand.CanExecute(null));
        await vm.SaveAndSyncCommand.ExecuteAsync(null); // a stray call must not store unvalidated credentials
        Assert.Empty(store.Profiles);
    }

    [AvaloniaFact]
    public async Task UnparseableServerAfterConnect_DoesNotCrashSave()
    {
        var (vm, store, _) = Make();
        (vm.ServerText, vm.Username, vm.Password) = ("h:8080", "alice", "s3cret");
        await vm.ConnectCommand.ExecuteAsync(null);

        vm.ServerText = "not a url"; // whitespace: not an address

        Assert.Equal(OnboardingStep.Source, vm.Step);
        await vm.SaveAndSyncCommand.ExecuteAsync(null);
        Assert.Empty(store.Profiles);
        Assert.Null(vm.ErrorText);
    }

    [AvaloniaFact]
    public async Task SavedProfile_UsesTheValidatedSnapshot()
    {
        var (vm, store, _) = Make();
        (vm.ServerText, vm.Username, vm.Password) = ("h:8080", "alice", "s3cret");
        await vm.ConnectCommand.ExecuteAsync(null);

        await vm.SaveAndSyncCommand.ExecuteAsync(null);

        var profile = Assert.Single(store.Profiles);
        Assert.Equal("http://h:8080", profile.XtreamServer);
        Assert.Equal(("alice", "s3cret"), (store.GetSecrets(profile).XtreamUsername, store.GetSecrets(profile).XtreamPassword));
    }

    [AvaloniaFact]
    public async Task EditingWhileConnecting_DiscardsTheStaleAnswer()
    {
        var gate = new TaskCompletionSource();
        var seen = 0;
        var handler = new FakeHttpHandler(async (r, _) =>
        {
            Interlocked.Increment(ref seen);
            await gate.Task; // ignores the cancellation token on purpose: the answer arrives after the edit
            return XtreamResponses.Respond(r);
        });
        var (vm, store, _) = Make(new HttpClient(handler));
        (vm.ServerText, vm.Username, vm.Password) = ("h:8080", "alice", "s3cret");
        var connect = vm.ConnectCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => Volatile.Read(ref seen) == 1);
        Assert.True(vm.IsBusy);

        vm.Username = "bob"; // edit while the check is running
        Assert.False(vm.IsBusy);
        gate.SetResult();
        await connect;

        Assert.Equal(OnboardingStep.Source, vm.Step);
        Assert.Null(vm.AccountSummary);
        Assert.Null(vm.ErrorText);
        Assert.False(vm.SaveAndSyncCommand.CanExecute(null));
        Assert.Empty(store.Profiles);
    }

    [AvaloniaFact]
    public async Task ChangingMode_WhileOnTheAccountStep_ReturnsToSource()
    {
        var (vm, _, _) = Make();
        (vm.ServerText, vm.Username, vm.Password) = ("h:8080", "alice", "s3cret");
        await vm.ConnectCommand.ExecuteAsync(null);

        vm.Mode = OnboardingMode.M3uUrl;

        Assert.Equal(OnboardingStep.Source, vm.Step);
        Assert.Null(vm.AccountSummary);
    }

    [AvaloniaFact]
    public async Task XtreamSyncFailure_CanBeRetried()
    {
        var failStreams = true;
        var http = new HttpClient(new FakeHttpHandler(r =>
        {
            var q = r.RequestUri!.Query;
            if (failStreams && q.Contains("action=get_live", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            return XtreamResponses.Respond(r);
        }));
        var (vm, store, _) = Make(http);
        (vm.ServerText, vm.Username, vm.Password) = ("h:8080", "alice", "s3cret");
        await vm.ConnectCommand.ExecuteAsync(null);
        await vm.SaveAndSyncCommand.ExecuteAsync(null);
        Assert.Equal(OnboardingStep.Failed, vm.Step);
        Assert.True(vm.SaveAndSyncCommand.CanExecute(null)); // "Try again" is enabled for a validated login
        failStreams = false;

        await vm.SaveAndSyncCommand.ExecuteAsync(null);

        Assert.Equal(OnboardingStep.Done, vm.Step);
        Assert.Single(store.Profiles); // the retry updated the half-made profile
    }

    [AvaloniaTheory]
    [InlineData("ftp://prov.example/list.m3u")]
    [InlineData("file:///etc/passwd")]
    [InlineData("prov.example/list.m3u")]
    public void M3uUrl_MustBeHttpOrHttps(string url)
    {
        var (vm, _, _) = Make();
        vm.Mode = OnboardingMode.M3uUrl;
        vm.M3uUrl = url;

        Assert.False(vm.ConnectCommand.CanExecute(null));
        Assert.False(vm.SaveAndSyncCommand.CanExecute(null));
        vm.M3uUrl = "https://prov.example/list.m3u";
        Assert.True(vm.ConnectCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public void PastingAUrlWithOnlyAPassword_StillSplitsIt()
    {
        var (vm, _, _) = Make();
        vm.ServerText = "http://h:8080/get.php?password=s3cret";

        Assert.Equal("http://h:8080", vm.ServerText);
        Assert.Equal("s3cret", vm.Password);
    }

    [AvaloniaFact]
    public async Task Back_IsOnlyForTheAccountAndFailedSteps()
    {
        var (vm, _, _) = Make();
        (vm.ServerText, vm.Username, vm.Password) = ("h:8080", "alice", "s3cret");
        await vm.BackCommand.ExecuteAsync(null); // Source step: nothing to go back to
        Assert.Equal(OnboardingStep.Source, vm.Step);

        await vm.ConnectCommand.ExecuteAsync(null);
        await vm.BackCommand.ExecuteAsync(null);

        Assert.Equal(OnboardingStep.Source, vm.Step);
        Assert.Null(vm.AccountSummary);
        Assert.False(vm.SaveAndSyncCommand.CanExecute(null));
    }

    [AvaloniaFact]
    public async Task M3uFile_WithAGuideAddress_StoresItAsASecret_InvalidStops()
    {
        var (vm, store, root) = Make();
        vm.Mode = OnboardingMode.M3uFile;
        var file = Path.Combine(root, "ok.m3u");
        await File.WriteAllTextAsync(file, TestCatalog.Playlist(12, 2));
        vm.M3uFilePath = file;

        vm.GuideAddress = "guide.xml";
        await vm.SaveAndSyncCommand.ExecuteAsync(null);
        Assert.Equal(OnboardingViewModel.GuideAddressInvalidText, vm.ErrorText);
        Assert.Empty(store.Profiles);

        vm.GuideAddress = "http://g.example/guide.xml?token=abc";
        var done = false;
        vm.Completed += _ => done = true;
        await vm.SaveAndSyncCommand.ExecuteAsync(null);

        Assert.True(done);
        Assert.Equal("http://g.example/guide.xml?token=abc", store.GetSecrets(store.Profiles[0]).XmltvUrl);
        Assert.DoesNotContain("token=abc", await File.ReadAllTextAsync(Path.Combine(root, "settings.json")));
    }

    [AvaloniaFact]
    public async Task NewSources_TakeTheDefaultUserAgentFromPlaybackSettings()
    {
        var (vm, store, root) = Make();
        store.SetPlayback(new PlaybackSettings(DefaultUserAgent: "MyUA/9"));
        vm.Mode = OnboardingMode.M3uFile;
        var file = Path.Combine(root, "ok.m3u");
        await File.WriteAllTextAsync(file, TestCatalog.Playlist(12, 2));
        vm.M3uFilePath = file;
        await vm.SaveAndSyncCommand.ExecuteAsync(null);

        Assert.Equal("MyUA/9", Assert.Single(store.Profiles).UserAgent);
    }
}
