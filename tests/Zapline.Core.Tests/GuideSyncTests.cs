using System.Net;
using Zapline.Core.Epg;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Storage;
using Zapline.Core.Sync;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

/// <summary>Spec §4.4/§4.5 guide refresh through the real SyncService; every server here is a fake.</summary>
public sealed class GuideSyncTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private const string GuideAddress = "http://guide.example/guide.xml.gz?token=t0ps3cret";

    private static string Guide(int channels) => XmltvFixture.Generate(channels, Now.AddHours(-1), 6);

    private static async Task<(SyncService Service, ProfileStore Store, Profile Profile)> Setup(TempDir dir, HttpMessageHandler handler,
        string? playlist = null, ProfileSecrets? secrets = null, TimeProvider? time = null, SyncServiceOptions? options = null)
    {
        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        var file = M3uFixture.WriteFile(dir, playlist ?? M3uFixture.Generate(20, groups: 2));
        var store = ProfileStore.Load(paths, new FakeProtector());
        var profile = new Profile("p1", "File", SourceKind.M3uFile, file, null, Profile.DefaultUserAgent, LiveFormat.Ts, 24);
        store.Add(profile, secrets ?? ProfileSecrets.None);
        var service = new SyncService(store, paths, new HttpClient(handler), time ?? new ManualTime(Now), options);
        Assert.True((await service.SyncAsync(profile, null, default)).Success);
        return (service, store, profile);
    }

    private static async Task<string> KeyOf(SyncService service, Profile profile, int channel)
    {
        var repo = await service.OpenRepositoryAsync(profile);
        var page = await repo.GetPageAsync(ChannelQuery.All, 0, 100, default);
        return page.Single(c => c.Name == $"UK: CHANNEL {channel} ᴿᴬᵂ").Key;
    }

    private static async Task<int> NowCount(SyncService service, Profile profile)
    {
        var repo = await service.OpenRepositoryAsync(profile);
        var keys = (await repo.GetPageAsync(ChannelQuery.All, 0, 100, default)).Select(c => c.Key).ToList();
        return (await new EpgRepository(repo.Database).GetNowAsync(keys, Now.AddMinutes(30), default)).Count;
    }

    [Fact]
    public async Task DeletingTheProfile_StopsARunningGuideRefresh_AndRemovesTheFiles()
    {
        using var dir = new TempDir();
        var started = new TaskCompletionSource();
        var http = new AsyncFakeHandler(async (r, ct) =>
        {
            if (r.RequestUri!.Host != "guide.example")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct); // a guide server that never answers
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var (service, _, profile) = await Setup(dir, http, secrets: new ProfileSecrets(null, null, null, XmltvUrl: GuideAddress));
        var paths = new AppPaths(dir.Path, false);

        var refresh = service.RefreshGuideAsync(profile, null, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.DeleteProfileDataAsync(profile.Id).WaitAsync(TimeSpan.FromSeconds(10));

        var ex = await Record.ExceptionAsync(() => refresh);
        Assert.True(ex is null or OperationCanceledException, ex?.ToString());
        Assert.False(File.Exists(paths.ProfileDatabase(profile.Id)));
    }

    /// <summary>A guide body that delivers its first bytes and then goes silent, honouring only the token it is read with.</summary>
    private sealed class StallingBody(byte[] first, TaskCompletionSource stalled) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_position < first.Length)
            {
                var n = Math.Min(buffer.Length, first.Length - _position);
                first.AsMemory(_position, n).CopyTo(buffer);
                _position += n;
                return n;
            }

            stalled.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static AsyncFakeHandler StallAfterProgrammes(TaskCompletionSource stalled)
    {
        var first = System.Text.Encoding.UTF8.GetBytes(Guide(2)[..(Guide(2).Length / 2)]);
        return new AsyncFakeHandler((r, _) => Task.FromResult(r.RequestUri!.Host != "guide.example"
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingBody(first, stalled)) }));
    }

    [Fact]
    public async Task ABodyThatStallsMidFile_StopsAtOnceWhenCancelled_NotAfterTheIdleTimer()
    {
        using var dir = new TempDir();
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (service, _, profile) = await Setup(dir, StallAfterProgrammes(stalled), secrets: new ProfileSecrets(null, null, null, XmltvUrl: GuideAddress));
        using var cts = new CancellationTokenSource();

        var refresh = service.RefreshGuideAsync(profile, null, cts.Token);
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();

        var result = await refresh.WaitAsync(TimeSpan.FromSeconds(10)); // the idle timer is 60 s
        Assert.Equal(SyncErrorKind.Cancelled, result.Error);
    }

    [Fact]
    public async Task ABodyThatStallsMidFile_DoesNotHoldUpDeletingTheProfile()
    {
        using var dir = new TempDir();
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (service, _, profile) = await Setup(dir, StallAfterProgrammes(stalled), secrets: new ProfileSecrets(null, null, null, XmltvUrl: GuideAddress));
        var refresh = service.RefreshGuideAsync(profile, null, default);
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await service.DeleteProfileDataAsync(profile.Id).WaitAsync(TimeSpan.FromSeconds(10));

        var result = await refresh.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(result.Success);
        Assert.False(File.Exists(new AppPaths(dir.Path, false).ProfileDatabase(profile.Id)));
    }

    [Fact]
    public async Task RefreshesAfterTheProfileWasDeleted_AreRefused_AndDoNotRecreateTheDatabase()
    {
        using var dir = new TempDir();
        var http = new FakeHttpHandler(_ => FakeHttpHandler.Text(Guide(2), "text/xml"));
        var (service, _, profile) = await Setup(dir, http, secrets: new ProfileSecrets(null, null, null, XmltvUrl: GuideAddress));
        await service.DeleteProfileDataAsync(profile.Id);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RefreshGuideAsync(profile, null, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SyncAsync(profile, null, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SyncLibraryAsync(profile with { Kind = SourceKind.Xtream }, null, default));

        Assert.False(File.Exists(new AppPaths(dir.Path, false).ProfileDatabase(profile.Id)));
    }

    [Fact]
    public async Task GuideAddress_Gzip_ImportsMatchesRecordsAndRaisesSwapped()
    {
        using var dir = new TempDir();
        var http = new FakeHttpHandler(r => r.RequestUri!.AbsolutePath == "/guide.xml.gz"
            ? FakeHttpHandler.Bytes(XmltvFixture.Gzip(Guide(10)))
            : FakeHttpHandler.Status(HttpStatusCode.NotFound));
        var (service, _, profile) = await Setup(dir, http, secrets: new ProfileSecrets(null, null, null, XmltvUrl: GuideAddress));
        string? swapped = null;
        service.GuideSwapped += id => swapped = id;
        var reports = new List<SyncProgress>();

        var result = await service.RefreshGuideAsync(profile, new SyncProgressList(reports), default);

        Assert.True(result.Success, result.Message);
        Assert.Equal((10, 60, 10, false), (result.MatchedChannels, result.Programmes, result.GuideChannels, result.Truncated));
        Assert.Equal("p1", swapped);
        Assert.False(await service.IsGuideStaleAsync(profile));
        Assert.Equal(10, await NowCount(service, profile));
        Assert.Contains(reports, p => p.Noun == "programmes" && p.Step == "Getting the TV guide");
        var state = await (await service.OpenRepositoryAsync(profile)).GetStateAsync(GuideSync.LastResult, default);
        Assert.DoesNotContain("t0ps3cret", state);
        Assert.Equal(result, await service.GetLastGuideResultAsync(profile));
    }

    [Fact]
    public async Task Xtream_BuildsXmltvPhp_FromTheSecrets_AndNeverStoresThem()
    {
        using var dir = new TempDir();
        string? query = null;
        var http = new FakeHttpHandler(r =>
        {
            if (r.RequestUri!.AbsolutePath != "/xmltv.php")
            {
                return FakeHttpHandler.Status(HttpStatusCode.NotFound);
            }

            query = r.RequestUri.Query;
            return FakeHttpHandler.Text(Guide(3), "application/xml");
        });
        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        var store = ProfileStore.Load(paths, new FakeProtector());
        var profile = new Profile("x1", "Xt", SourceKind.Xtream, null, "http://xt.example:8080", "UA/1", LiveFormat.Ts, 24);
        store.Add(profile, new ProfileSecrets(null, "alice", "s3cret"));
        var service = new SyncService(store, paths, new HttpClient(http), new ManualTime(Now));
        var db = await service.OpenDatabaseAsync(profile);
        await CatalogWriterTests.Import(db, [new("a", "A", 0)], [EpgWriterTests.Live("k", "Anything", epgId: "ch1")]);

        var result = await service.RefreshGuideAsync(profile, null, default);

        Assert.True(result.Success, result.Message);
        Assert.Equal(1, result.MatchedChannels);
        Assert.Equal("?username=alice&password=s3cret", query);
        var allState = await db.ReadAsync(conn => MigrationsTests.Scalar<string>(conn, "SELECT group_concat(value, ' ') FROM sync_state"));
        Assert.DoesNotContain("s3cret", allState);
    }

    [Fact]
    public async Task PlaylistGuide_IsStoredTokenized_AndFilledAtDownload()
    {
        using var dir = new TempDir();
        string? query = null;
        var http = new FakeHttpHandler(r =>
        {
            query = r.RequestUri!.Query;
            return FakeHttpHandler.Text(Guide(5), "text/xml");
        });
        var playlist = "#EXTM3U url-tvg=\"http://prov.example:8080/xmltv.php?username=user&password=pass\"\n" + M3uFixture.Generate(5, groups: 1)["#EXTM3U\n".Length..];
        var (service, _, profile) = await Setup(dir, http, playlist);

        var stored = await (await service.OpenRepositoryAsync(profile)).GetStateAsync(GuideSync.TvgUrl, default);
        Assert.Equal("http://prov.example:8080/xmltv.php?username={zl:u:0}&password={zl:p:0}", stored);

        var result = await service.RefreshGuideAsync(profile, null, default);

        Assert.True(result.Success, result.Message);
        Assert.Equal("?username=user&password=pass", query);
        Assert.Equal(5, result.MatchedChannels);
    }

    [Fact]
    public async Task NoSource_DoesNothing_AndStaysStale()
    {
        using var dir = new TempDir();
        var http = new FakeHttpHandler(_ => FakeHttpHandler.Status(HttpStatusCode.NotFound));
        var (service, _, profile) = await Setup(dir, http);
        var swapped = false;
        service.GuideSwapped += _ => swapped = true;

        var result = await service.RefreshGuideAsync(profile, null, default);

        Assert.True(result.NoSource);
        Assert.False(result.Success);
        Assert.Empty(http.Requests);
        Assert.False(swapped);
        Assert.True(await service.IsGuideStaleAsync(profile));
        Assert.Equal("", await (await service.OpenRepositoryAsync(profile)).GetStateAsync(GuideSync.TvgUrl, default));
    }

    [Fact]
    public async Task FailedGuide_IsNotRetriedAutomaticallyBeforeThreeHours_ButAManualUpdateIgnoresTheBackoff()
    {
        using var dir = new TempDir();
        var fail = false;
        var http = new FakeHttpHandler(_ => fail ? FakeHttpHandler.Status(HttpStatusCode.NotFound) : FakeHttpHandler.Text(Guide(4), "text/xml"));
        var clock = new ManualTime(Now);
        var (service, _, profile) = await Setup(dir, http, secrets: new ProfileSecrets(null, null, null, XmltvUrl: GuideAddress), time: clock);
        Assert.True((await service.RefreshGuideAsync(profile, null, default)).Success);
        clock.Now = Now.AddHours(13); // past the 12 h interval
        fail = true;
        Assert.True(await service.IsGuideStaleAsync(profile, automatic: true)); // nothing failed yet
        Assert.False((await service.RefreshGuideAsync(profile, null, default)).Success);

        clock.Now = Now.AddHours(14);
        Assert.False(await service.IsGuideStaleAsync(profile, automatic: true)); // an hourly check right after a failure leaves it alone
        Assert.True(await service.IsGuideStaleAsync(profile)); // a manual update ignores the backoff
        clock.Now = Now.AddHours(16).AddMinutes(1);
        Assert.True(await service.IsGuideStaleAsync(profile, automatic: true)); // retried after three hours
    }

    [Fact]
    public async Task CancelledGuideRefresh_DoesNotStartABackoff()
    {
        using var dir = new TempDir();
        var started = new TaskCompletionSource();
        var http = new AsyncFakeHandler(async (r, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var (service, _, profile) = await Setup(dir, http, secrets: new ProfileSecrets(null, null, null, XmltvUrl: GuideAddress));
        using var cts = new CancellationTokenSource();
        var running = service.RefreshGuideAsync(profile, null, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        await Record.ExceptionAsync(() => running.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.True(await service.IsGuideStaleAsync(profile, automatic: true));
    }

    [Fact]
    public async Task CutOffFile_KeepsWhatParsed_AndTheChannelsItNeverReached()
    {
        using var dir = new TempDir();
        var full = Guide(4);
        var body = full;
        var http = new FakeHttpHandler(_ => FakeHttpHandler.Text(body, "text/xml"));
        var (service, _, profile) = await Setup(dir, http, secrets: new ProfileSecrets(null, null, null, XmltvUrl: GuideAddress));
        Assert.True((await service.RefreshGuideAsync(profile, null, default)).Success);

        body = full[..full.IndexOf("channel=\"ch3\"", StringComparison.Ordinal)];
        var result = await service.RefreshGuideAsync(profile, null, default);

        Assert.True(result.Success, result.Message);
        Assert.True(result.Truncated);
        Assert.Contains("partly", GuideResultText.Banner(result, System.Globalization.CultureInfo.InvariantCulture).Text);
        var repo = await service.OpenRepositoryAsync(profile);
        var ch3 = await new EpgRepository(repo.Database).GetScheduleAsync(await KeyOf(service, profile, 3), Now.AddDays(-1), Now.AddDays(1), default);
        Assert.Equal(6, ch3.Count);
    }

    [Theory]
    [InlineData("404", SyncErrorKind.Unreachable)]
    [InlineData("html", SyncErrorKind.InvalidFormat)]
    [InlineData("rss", SyncErrorKind.InvalidFormat)]
    [InlineData("empty", SyncErrorKind.InvalidFormat)]
    [InlineData("forbidden", SyncErrorKind.InvalidFormat)]
    [InlineData("noprogrammes", SyncErrorKind.InvalidFormat)]
    [InlineData("cutbeforeprogrammes", SyncErrorKind.InvalidFormat)]
    [InlineData("stale", SyncErrorKind.InvalidFormat)]
    [InlineData("nomatch", SyncErrorKind.InvalidFormat)]
    public async Task Failures_KeepTheLiveGuide_RecordTheResult_NotTheSuccess(string mode, SyncErrorKind expected)
    {
        using var dir = new TempDir();
        var fail = false;
        var http = new FakeHttpHandler(_ => !fail ? FakeHttpHandler.Text(Guide(4), "text/xml") : mode switch
        {
            "404" => FakeHttpHandler.Status(HttpStatusCode.NotFound),
            "html" => FakeHttpHandler.Text("<!DOCTYPE html><html><body>Login</body></html>", "text/html"),
            "rss" => FakeHttpHandler.Text("<?xml version=\"1.0\"?><rss><channel><title>News</title></channel></rss>", "text/xml"),
            "forbidden" => FakeHttpHandler.Text("Forbidden", "text/plain"),
            "noprogrammes" => FakeHttpHandler.Text(XmltvFixture.Header + XmltvFixture.Channel("ch0", "Channel 0")
                + XmltvFixture.Channel("ch1", "Channel 1") + XmltvFixture.Footer, "text/xml"),
            "stale" => FakeHttpHandler.Text(XmltvFixture.Generate(4, Now.AddYears(-3), 6), "text/xml"), // all outside the window
            "nomatch" => FakeHttpHandler.Text(XmltvFixture.Header + XmltvFixture.Channel("zz1", "Nothing Alike")
                + XmltvFixture.Programme("zz1", XmltvFixture.Stamp(Now), XmltvFixture.Stamp(Now.AddHours(1)), "Show") + XmltvFixture.Footer, "text/xml"),
            "cutbeforeprogrammes" => FakeHttpHandler.Text(XmltvFixture.Header + XmltvFixture.Channel("ch0", "Channel 0")
                + "<programme start=\"2026120", "text/xml"),
            _ => FakeHttpHandler.Text(XmltvFixture.Header + XmltvFixture.Footer, "text/xml"),
        });
        var clock = new ManualTime(Now);
        var (service, _, profile) = await Setup(dir, http, secrets: new ProfileSecrets(null, null, null, XmltvUrl: GuideAddress), time: clock);
        Assert.True((await service.RefreshGuideAsync(profile, null, default)).Success);
        clock.Now = Now.AddHours(13);
        fail = true;

        var result = await service.RefreshGuideAsync(profile, null, default);

        Assert.Equal(expected, result.Error);
        Assert.DoesNotContain("guide.example", result.Message);
        Assert.DoesNotContain("t0ps3cret", result.Message);
        Assert.DoesNotContain("playlist", result.Message, StringComparison.OrdinalIgnoreCase);
        if (mode == "rss")
        {
            Assert.Equal(GuideSync.NotXmltvText, result.Message);
        }

        if (mode is "noprogrammes" or "stale" or "nomatch")
        {
            Assert.Equal(GuideSync.NoProgrammesText, result.Message); // an empty guide never replaces a good one
        }

        Assert.Equal(result, await service.GetLastGuideResultAsync(profile));
        Assert.True(await service.IsGuideStaleAsync(profile));
        clock.Now = Now;
        Assert.Equal(4, await NowCount(service, profile));
    }

    [Fact]
    public async Task AMalformedAddress_ReadsAsABadAddress_NotAGenericFailure()
    {
        using var dir = new TempDir();
        var http = new FakeHttpHandler(_ => FakeHttpHandler.Status(HttpStatusCode.NotFound));
        var (service, _, profile) = await Setup(dir, http, secrets: new ProfileSecrets(null, null, null, XmltvUrl: "http://[bad/guide.xml"));

        var result = await service.RefreshGuideAsync(profile, null, default);

        Assert.Equal(GuideDownload.BadAddressText, result.Message);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task FirstByteStall_TimesOut_OnTheInjectedClock()
    {
        using var dir = new TempDir();
        var clock = ClockPump.NewClock();
        var handler = new AsyncFakeHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException("unreachable");
        });
        var options = new SyncServiceOptions(Epg: new EpgTimeouts(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(1)));
        var (service, _, profile) = await Setup(dir, handler, secrets: new ProfileSecrets(null, null, null, XmltvUrl: GuideAddress),
            time: clock, options: options);

        var result = await ClockPump.RunAsync(clock, service.RefreshGuideAsync(profile, null, default));

        Assert.Equal(SyncErrorKind.Timeout, result.Error);
    }

    [Fact]
    public async Task LocalFilePath_AsTheGuideAddress()
    {
        using var dir = new TempDir();
        var path = dir.File("guide.xml.gz");
        await File.WriteAllBytesAsync(path, XmltvFixture.Gzip(Guide(2)));
        var http = new FakeHttpHandler(_ => FakeHttpHandler.Status(HttpStatusCode.NotFound));
        var (service, _, profile) = await Setup(dir, http, secrets: new ProfileSecrets(null, null, null, XmltvUrl: path));

        var result = await service.RefreshGuideAsync(profile, null, default);

        Assert.True(result.Success, result.Message);
        Assert.Equal(2, result.MatchedChannels);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public void EpgSource_NeverPrintsItsAccount()
    {
        var profile = new Profile("x", "X", SourceKind.Xtream, null, "http://xt.example:8080", "UA", LiveFormat.Ts, 24);
        var source = EpgSources.Resolve(profile, new ProfileSecrets(null, "alice", "s3cret"), null)!;

        Assert.Contains("s3cret", source.Location);
        Assert.DoesNotContain("s3cret", source.ToString());
    }

    [Theory]
    [InlineData("http://g.example/guide.xml.gz", true)]
    [InlineData("https://g.example/x?token=1", true)]
    [InlineData("file:///C:/guides/guide.xml", true)]
    [InlineData("ftp://g.example/guide.xml", false)]
    [InlineData("guide.xml", false)]
    [InlineData("   ", false)]
    public void GuideAddress_Validation(string address, bool valid) => Assert.Equal(valid, EpgSources.IsValidAddress(address));

    [Fact]
    public void GuideAddress_FullPath_IsValid() =>
        Assert.True(EpgSources.IsValidAddress(Path.Combine(Path.GetTempPath(), "guide.xml")));

    private sealed class SyncProgressList(List<SyncProgress> list) : IProgress<SyncProgress>
    {
        public void Report(SyncProgress value)
        {
            lock (list)
            {
                list.Add(value);
            }
        }
    }
}
