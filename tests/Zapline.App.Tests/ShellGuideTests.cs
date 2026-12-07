using System.Globalization;
using System.Net;
using System.Text;
using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Sync;

namespace Zapline.App.Tests;

/// <summary>Task 9: guide and library follow-ups in the shell. Every server is a fake; the clock is a TestClock.</summary>
public sealed class ShellGuideTests
{
    private static readonly LiveTimings Timings = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(5), FollowUps: true);

    /// <summary>XMLTV for "Channel 0".."Channel n-1": hourly programmes from <paramref name="from"/>.</summary>
    internal static string Xmltv(int channels, DateTimeOffset from, int hours)
    {
        static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0000";
        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<tv>\n");
        for (var c = 0; c < channels; c++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<channel id=\"g{c}\"><display-name>Channel {c}</display-name></channel>\n");
        }

        for (var c = 0; c < channels; c++)
        {
            for (var h = 0; h < hours; h++)
            {
                var start = from.AddHours(h);
                sb.Append(CultureInfo.InvariantCulture,
                    $"<programme start=\"{Stamp(start)}\" stop=\"{Stamp(start.AddHours(1))}\" channel=\"g{c}\"><title>Show {c}-{h}</title></programme>\n");
            }
        }

        return sb.Append("</tv>\n").ToString();
    }

    private static HttpResponseMessage Text(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    /// <summary>An M3U-file catalog whose playlist names a guide address; the guide server is <paramref name="guide"/>.</summary>
    private static async Task<(TestCatalog Cat, ShellViewModel Shell, TestClock Clock, FakeHttpHandler Http)> Open(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> guide)
    {
        var clock = new TestClock();
        var http = new FakeHttpHandler(guide);
        var cat = await TestCatalog.CreateAsync(30, 3, sync: false, http: new HttpClient(http), time: clock);
        await File.WriteAllTextAsync(cat.PlaylistPath,
            "#EXTM3U url-tvg=\"http://guide.example/guide.xml\"\n" + TestCatalog.Playlist(30, 3)["#EXTM3U\n".Length..]);
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), clock, Timings);
        return (cat, shell, clock, http);
    }

    /// <summary>
    /// Task 12: a started shell whose guide is in. The guide names "Channel 0".."Channel n-1" (matching the playlist), plus
    /// <paramref name="extraGuideOnlyChannels"/> channels "Guide Only N" that match nothing: they are stored (every guide
    /// channel is, spec §4.4) with no programmes. Every guide request goes to the returned fake handler.
    /// </summary>
    internal static async Task<(TestCatalog Cat, ShellViewModel Shell, TestClock Clock, FakeHttpHandler Http)> OpenWithGuideAsync(
        int channels, int guideChannels, int extraGuideOnlyChannels = 0)
    {
        var clock = new TestClock();
        var xml = Xmltv(guideChannels, clock.GetUtcNow().AddMinutes(-30), 6);
        if (extraGuideOnlyChannels > 0)
        {
            var extra = new StringBuilder();
            for (var i = 1; i <= extraGuideOnlyChannels; i++)
            {
                extra.Append(CultureInfo.InvariantCulture, $"<channel id=\"x{i}\"><display-name>Guide Only {i}</display-name></channel>\n");
            }

            xml = xml.Replace("<tv>\n", "<tv>\n" + extra, StringComparison.Ordinal);
        }

        var http = new FakeHttpHandler(_ => Text(xml));
        var cat = await TestCatalog.CreateAsync(channels, 3, sync: false, http: new HttpClient(http), time: clock);
        await File.WriteAllTextAsync(cat.PlaylistPath,
            "#EXTM3U url-tvg=\"http://guide.example/guide.xml\"\n" + TestCatalog.Playlist(channels, 3)["#EXTM3U\n".Length..]);
        var shell = new ShellViewModel(cat.Store, cat.Sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), clock, Timings);
        await shell.StartAsync();
        await TestCatalog.Until(() => http.Urls.Count > 0); // the guide has been asked for
        await TestCatalog.Until(() => !shell.IsBusy && shell.Live is { IsListLoading: false, Channels.Count: > 0 });
        await shell.Live!.Channels!.EnsurePageAsync(0);
        await TestCatalog.Until(() => shell.Live.Channels![0].NowTitle is not null);
        return (cat, shell, clock, http);
    }

    [AvaloniaFact]
    public async Task Start_ChannelsThenGuide_LiveRowsShowTheGuide_ChipShowsTheGuide()
    {
        var release = new TaskCompletionSource();
        var clock0 = new TestClock(); // same start instant as the shell's clock
        var (cat, shell, _, http) = await Open(async (r, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return Text(Xmltv(10, clock0.GetUtcNow().AddMinutes(-30), 6));
        });
        using var _c = cat;
        using var _s = shell;

        await shell.StartAsync();
        await TestCatalog.Until(() => shell.IsGuideSyncing && http.Urls.Count == 1);

        Assert.False(shell.IsSyncing);
        Assert.True(shell.IsBusy);
        Assert.StartsWith("Getting the TV guide", shell.ActivityText);
        Assert.Equal(["http://guide.example/guide.xml"], http.Urls);
        release.SetResult();

        await TestCatalog.Until(() => !shell.IsBusy);
        var row = shell.Live!.Channels![0];
        await TestCatalog.Until(() => row.NowTitle == "Show 0-0");
        Assert.DoesNotContain("TV guide", shell.BannerText ?? "");
    }

    [AvaloniaFact]
    public async Task AutomaticFailure_IsSilent_ManualUpdate_ReportsInTheBanner()
    {
        var (cat, shell, _, http) = await Open((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        using var _c = cat;
        using var _s = shell;

        await shell.StartAsync();
        await TestCatalog.Until(() => http.Urls.Count == 1 && !shell.IsBusy); // the automatic guide run has finished
        await TestCatalog.SettleAsync();
        Assert.DoesNotContain("TV guide", shell.BannerText ?? "");

        await shell.UpdateGuideCommand.ExecuteAsync(null);

        Assert.StartsWith("Couldn't update the TV guide", shell.BannerText);
        Assert.True(shell.BannerIsError);
    }

    [AvaloniaFact]
    public async Task SwitchingProfiles_CancelsTheGuideRefresh()
    {
        var started = new TaskCompletionSource();
        var (cat, shell, _, _) = await Open(async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("unreachable");
        });
        using var _c = cat;
        using var _s = shell;
        var second = new Profile("p2", "Second", SourceKind.M3uFile, cat.PlaylistPath, null, Profile.DefaultUserAgent, LiveFormat.Ts, 24);
        cat.Store.Add(second, ProfileSecrets.None);

        await shell.StartAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await TestCatalog.Until(() => shell.IsGuideSyncing);

        await shell.SwitchProfileCommand.ExecuteAsync(shell.Profiles.Single(p => p.Id == "p2"));

        await TestCatalog.Until(() => shell.ActiveProfileName == "Second");
        Assert.False(shell.IsGuideSyncing && shell.GuideSyncProfileId == "p1");
    }

    [AvaloniaFact]
    public async Task Xtream_LibraryFollowsTheGuide_AfterTheChannels()
    {
        var root = Path.Combine(Path.GetTempPath(), "zapline-app-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root, false);
            paths.EnsureCreated();
            var log = new List<string>();
            var http = new FakeHttpHandler(r =>
            {
                var q = r.RequestUri!.Query;
                lock (log)
                {
                    log.Add(r.RequestUri.AbsolutePath + q.Split("&action=").ElementAtOrDefault(1));
                }

                return r.RequestUri.AbsolutePath == "/xmltv.php" ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : q.Contains("action=get_vod_categories", StringComparison.Ordinal) ? Text("""[{"category_id":"5","category_name":"Films"}]""")
                    : q.Contains("action=get_vod_streams", StringComparison.Ordinal) ? Text("""[{"stream_id":7,"name":"Heat","category_id":"5","container_extension":"mkv"}]""")
                    : q.Contains("action=get_series", StringComparison.Ordinal) ? Text("[]")
                    : XtreamResponses.Respond(r);
            });
            var clock = new TestClock();
            var store = ProfileStore.Load(paths, new FakeProtector());
            var profile = new Profile("x1", "Xt", SourceKind.Xtream, null, "http://xt.example:8080", "UA/1", LiveFormat.Ts, 24);
            store.Add(profile, new ProfileSecrets(null, "u", "p"));
            var sync = new SyncService(store, paths, new HttpClient(http), clock);
            var swapped = new TaskCompletionSource();
            sync.LibrarySwapped += _ => swapped.TrySetResult();
            using var shell = new ShellViewModel(store, sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), clock, Timings);

            await shell.StartAsync();
            await swapped.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await TestCatalog.Until(() => !shell.IsBusy);

            var order = log.ToList();
            var streams = order.FindLastIndex(l => l.StartsWith("/player_api.phpget_live_streams", StringComparison.Ordinal));
            var guide = order.IndexOf("/xmltv.php");
            var vod = order.FindIndex(l => l.Contains("get_vod_categories", StringComparison.Ordinal));
            Assert.True(streams >= 0 && streams < guide && guide < vod, string.Join(" | ", order));
            var db = await sync.OpenDatabaseAsync(profile);
            Assert.Equal(1L, await db.ReadAsync(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM movies";
                return (long)cmd.ExecuteScalar()!;
            }));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(root, true);
            }
            catch (IOException)
            {
            }
        }
    }

    [AvaloniaFact]
    public async Task ManualRefresh_StopsARunningLibraryPhase_AndItRunsAgainAfterTheChannels()
    {
        var root = Path.Combine(Path.GetTempPath(), "zapline-app-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root, false);
            paths.EnsureCreated();
            var libraryCalls = 0;
            var started = new TaskCompletionSource();
            var cancelled = new TaskCompletionSource();
            var unwind = new TaskCompletionSource(); // holds the cancelled request open: the old follow-up chain is still "running" when the channels finish
            var http = new FakeHttpHandler(async (r, ct) =>
            {
                var q = r.RequestUri!.Query;
                if (r.RequestUri.AbsolutePath == "/xmltv.php")
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                if (q.Contains("action=get_vod_categories", StringComparison.Ordinal))
                {
                    if (Interlocked.Increment(ref libraryCalls) == 1)
                    {
                        started.TrySetResult();
                        try
                        {
                            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                        }
                        catch (OperationCanceledException)
                        {
                            cancelled.TrySetResult();
                            await unwind.Task;
                            throw;
                        }
                    }

                    return Text("""[{"category_id":"5","category_name":"Films"}]""");
                }

                return q.Contains("action=get_vod_streams", StringComparison.Ordinal) ? Text("""[{"stream_id":7,"name":"Heat","category_id":"5","container_extension":"mkv"}]""")
                    : q.Contains("action=get_series", StringComparison.Ordinal) ? Text("[]")
                    : XtreamResponses.Respond(r);
            });
            var clock = new TestClock();
            var store = ProfileStore.Load(paths, new FakeProtector());
            var profile = new Profile("x1", "Xt", SourceKind.Xtream, null, "http://xt.example:8080", "UA/1", LiveFormat.Ts, 24);
            store.Add(profile, new ProfileSecrets(null, "u", "p"));
            var sync = new SyncService(store, paths, new HttpClient(http), clock);
            var swapped = new TaskCompletionSource();
            sync.LibrarySwapped += _ => swapped.TrySetResult();
            using var shell = new ShellViewModel(store, sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), clock, Timings);

            await shell.StartAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await TestCatalog.Until(() => shell.IsLibrarySyncing);

            await shell.RefreshCommand.ExecuteAsync(null); // the channels are done while the cancelled library request has not yet unwound

            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30)); // the library request was cancelled by the Refresh
            unwind.SetResult();
            await swapped.Task.WaitAsync(TimeSpan.FromSeconds(30)); // and the library phase ran again after the channels
            Assert.Equal(2, libraryCalls);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(root, true);
            }
            catch (IOException)
            {
            }
        }
    }

    [AvaloniaFact]
    public async Task Onboarding_FastFirstSync_StartsTheGuide()
    {
        var (cat, shell, _, http) = await Open((r, ct) => Task.FromResult(Text("<tv></tv>")));
        using var _c = cat;
        using var _s = shell;
        await shell.StartAsync();
        await TestCatalog.Until(() => !shell.IsBusy);
        await TestCatalog.SettleAsync();
        var before = http.Urls.Count;

        // A second profile whose first sync finishes inside the wizard: no hand-off, so nothing else would start its guide.
        var second = Path.Combine(cat.Root, "second.m3u");
        await File.WriteAllTextAsync(second, "#EXTM3U url-tvg=\"http://guide.example/second.xml\"\n" + TestCatalog.Playlist(30, 3)["#EXTM3U\n".Length..]);
        shell.AddSourceCommand.Execute(null);
        var wizard = Assert.IsType<OnboardingViewModel>(shell.CurrentPage);
        wizard.UseM3uFileCommand.Execute(null);
        wizard.M3uFilePath = second;
        await wizard.SaveAndSyncCommand.ExecuteAsync(null);
        Assert.Null(wizard.Handoff);
        await TestCatalog.Until(() => shell.CurrentPage is LiveViewModel { Profile.Name: "second" });

        await TestCatalog.Until(() => http.Urls.Skip(before).Contains("http://guide.example/second.xml"));
    }

    [AvaloniaFact]
    public async Task FailingSeries_DoNotRedownloadTheMovies_AndRefreshRetriesThemAtOnce()
    {
        var root = Path.Combine(Path.GetTempPath(), "zapline-app-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var paths = new AppPaths(root, false);
            paths.EnsureCreated();
            int movies = 0, series = 0;
            var http = new FakeHttpHandler(r =>
            {
                var q = r.RequestUri!.Query;
                if (r.RequestUri.AbsolutePath == "/xmltv.php")
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                if (q.Contains("action=get_vod_categories", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref movies);
                    return Text("""[{"category_id":"5","category_name":"Films"}]""");
                }

                if (q.Contains("action=get_series", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref series);
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                return q.Contains("action=get_vod_streams", StringComparison.Ordinal)
                    ? Text("""[{"stream_id":7,"name":"Heat","category_id":"5","container_extension":"mkv"}]""")
                    : XtreamResponses.Respond(r);
            });
            var clock = new TestClock();
            var store = ProfileStore.Load(paths, new FakeProtector());
            var profile = new Profile("x1", "Xt", SourceKind.Xtream, null, "http://xt.example:8080", "UA/1", LiveFormat.Ts, 24);
            store.Add(profile, new ProfileSecrets(null, "u", "p"));
            // real time with short retries: the TestClock never advances, so the failing series would wait out their retry delays forever
            var sync = new SyncService(store, paths, new HttpClient(http), TimeProvider.System, new SyncServiceOptions(
                null, null, new XtreamSyncOptions(1, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(10), StreamWorkersAfter: TimeSpan.FromHours(1))));
            using var shell = new ShellViewModel(store, sync, new PlayerViewModel(new FakePlayer(), null), TestHttp.Client(), clock, Timings);

            await shell.StartAsync();
            await TestCatalog.Until(() => Volatile.Read(ref series) > 0 && !shell.IsBusy);
            Assert.Equal(1, movies);
            var seriesCalls = Volatile.Read(ref series);

            await shell.RefreshCommand.ExecuteAsync(null); // the user asks: the failed series are tried again at once, the movies are fresh
            await TestCatalog.Until(() => Volatile.Read(ref series) > seriesCalls && !shell.IsBusy);
            Assert.Equal(1, movies);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                Directory.Delete(root, true);
            }
            catch (IOException)
            {
            }
        }
    }

    [AvaloniaFact]
    public async Task Offset_ShiftsLiveAtOnce_WithoutADownload_AndPersists()
    {
        var clock0 = new TestClock();
        var (cat, shell, _, http) = await Open((_, _) => Task.FromResult(Text(Xmltv(10, clock0.GetUtcNow().AddMinutes(-30), 6))));
        using var _c = cat;
        using var _s = shell;
        await shell.StartAsync();
        var live = shell.Live!; // kept: shell.Live is null while the Guide page is showing
        await TestCatalog.Until(() => live.Channels is { Count: > 0 }); // the first page has loaded
        var row = live.Channels![0];
        await TestCatalog.Until(() => row.NowTitle == "Show 0-0");
        var requests = http.Urls.Count;

        await shell.ShowGuideCommand.ExecuteAsync(null);
        shell.GuideOffsetHours = 1; // stored 11:30–12:30 now reads 12:30–13:30: nothing is on at 12:00

        await TestCatalog.Until(() => !row.HasNow || row.NowTitle != "Show 0-0", 30_000);
        Assert.Equal(1, cat.Store.Active!.EpgOffsetHours);
        Assert.Equal(TimeSpan.FromHours(1), shell.Epg!.Offset);
        Assert.Equal(requests, http.Urls.Count);

        shell.GuideOffsetHours = 99;
        await TestCatalog.Until(() => cat.Store.Active!.EpgOffsetHours == 14);
    }

    [AvaloniaFact]
    public async Task GuideAddress_SetRunsAnUpdate_IsNeverShownBack_RemoveClears()
    {
        var (cat, shell, _, http) = await Open((r, _) => Task.FromResult(
            r.RequestUri!.Host == "mine.example" ? Text(Xmltv(3, new TestClock().GetUtcNow().AddHours(-1), 4)) : new HttpResponseMessage(HttpStatusCode.NotFound)));
        using var _c = cat;
        using var _s = shell;
        await shell.StartAsync();
        await TestCatalog.Until(() => http.Urls.Count >= 1 && !shell.IsBusy);
        await shell.ShowGuideCommand.ExecuteAsync(null);
        Assert.False(shell.HasGuideAddress);

        shell.GuideAddressText = "not an address";
        await shell.SaveGuideAddressCommand.ExecuteAsync(null);
        Assert.NotNull(shell.GuideAddressError);
        Assert.False(shell.HasGuideAddress);

        shell.GuideAddressText = "http://mine.example/guide.xml?token=t0ps3cret";
        await shell.SaveGuideAddressCommand.ExecuteAsync(null);

        await TestCatalog.Until(() => http.Urls.Any(u => u.Contains("mine.example", StringComparison.Ordinal)) && !shell.IsGuideSyncing);
        Assert.True(shell.HasGuideAddress);
        Assert.Equal("", shell.GuideAddressText);
        Assert.StartsWith("TV guide updated", shell.BannerText);
        Assert.DoesNotContain("t0ps3cret", await File.ReadAllTextAsync(Path.Combine(cat.Root, "settings.json")));
        var guide = (GuideViewModel)shell.CurrentPage!;
        await TestCatalog.Until(() => guide.StatusText?.StartsWith("Guide updated", StringComparison.Ordinal) == true);
        Assert.DoesNotContain("t0ps3cret", guide.StatusText);

        await shell.ClearGuideAddressCommand.ExecuteAsync(null);
        Assert.False(shell.HasGuideAddress);
        Assert.Null(cat.Store.GetSecrets(cat.Store.Active!).XmltvUrl);
    }
}
