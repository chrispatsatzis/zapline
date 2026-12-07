using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Storage;
using Zapline.Core.Sync;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class SyncServiceTests
{
    private static (SyncService Service, ProfileStore Store, Profile Profile, ManualTime Time) Setup(TempDir dir, string playlist, FakeProtector? protector = null)
    {
        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        var file = M3uFixture.WriteFile(dir, playlist);
        var store = ProfileStore.Load(paths, protector ?? new FakeProtector());
        var profile = new Profile("p1", "File", SourceKind.M3uFile, file, null, Profile.DefaultUserAgent, LiveFormat.Ts, 24);
        store.Add(profile, ProfileSecrets.None);
        var time = new ManualTime(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        return (new SyncService(store, paths, new HttpClient(), time), store, profile, time);
    }

    [Fact]
    public async Task Success_ImportsRecordsStateAndRaisesSwapped()
    {
        using var dir = new TempDir();
        var (service, _, profile, time) = Setup(dir, M3uFixture.Generate(100, groups: 5));
        string? swapped = null;
        service.CatalogSwapped += id => swapped = id;

        var result = await service.SyncAsync(profile, null, default);

        Assert.True(result.Success);
        Assert.Equal((100, 5), (result.Channels, result.Categories));
        Assert.Equal("p1", swapped);
        var repo = await service.OpenRepositoryAsync(profile);
        Assert.Equal(100, await repo.CountAsync(ChannelQuery.All, default));
        Assert.Equal(time.Now, (await service.GetLastResultAsync(profile))?.FinishedAt);
        Assert.False(await service.IsStaleAsync(profile));
    }

    [Fact]
    public async Task M3uSync_KeepsTheAccountOutOfSqlite_AndInDpapi()
    {
        using var dir = new TempDir();
        var (service, store, profile, _) = Setup(dir, M3uFixture.Generate(50, groups: 2));

        Assert.True((await service.SyncAsync(profile, null, default)).Success);

        Assert.Equal([new StreamCredential("user", "pass")], store.GetSecrets(profile).StreamCredentials);
        var db = new AppPaths(dir.Path, false).ProfileDatabase(profile.Id);
        foreach (var file in new[] { db, db + "-wal" }.Where(File.Exists))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, System.Text.Encoding.Latin1);
            Assert.DoesNotContain("/live/user/pass/", await reader.ReadToEndAsync());
        }

        var settings = await File.ReadAllTextAsync(new AppPaths(dir.Path, false).SettingsFile);
        Assert.DoesNotContain("\"pass\"", settings);
        Assert.Contains("protectedStreamCredentials", settings);
    }

    [Fact]
    public async Task Failure_KeepsCatalog_RecordsFailure_KeepsLastSuccess()
    {
        using var dir = new TempDir();
        var (service, _, profile, time) = Setup(dir, M3uFixture.Generate(10, groups: 2));
        await service.SyncAsync(profile, null, default);
        var firstSuccess = time.Now;
        File.WriteAllText(profile.M3uFilePath!, "<html>login</html>");
        time.Now = time.Now.AddHours(1);

        var result = await service.SyncAsync(profile, null, default);

        Assert.False(result.Success);
        Assert.Equal(SyncErrorKind.InvalidFormat, result.Error);
        var repo = await service.OpenRepositoryAsync(profile);
        Assert.Equal(10, await repo.CountAsync(ChannelQuery.All, default));
        Assert.Equal(SyncErrorKind.InvalidFormat, (await service.GetLastResultAsync(profile))?.Error);
        Assert.Equal(firstSuccess, await service.GetLastSuccessAsync(profile));
    }

    [Fact]
    public async Task Cancelled_KeepsCatalog()
    {
        using var dir = new TempDir();
        var (service, _, profile, _) = Setup(dir, M3uFixture.Generate(10, groups: 2));
        await service.SyncAsync(profile, null, default);
        File.WriteAllText(profile.M3uFilePath!, M3uFixture.Generate(50_000));
        using var cts = new CancellationTokenSource();
        var progress = new CancelAfterFirst(cts);

        var result = await service.SyncAsync(profile, progress, cts.Token);

        Assert.Equal(SyncErrorKind.Cancelled, result.Error);
        Assert.Equal(10, await (await service.OpenRepositoryAsync(profile)).CountAsync(ChannelQuery.All, default));
    }

    [Fact]
    public async Task Stale_WhenNeverSynced_OrOlderThanInterval()
    {
        using var dir = new TempDir();
        var (service, _, profile, time) = Setup(dir, M3uFixture.Generate(3, groups: 1));
        Assert.True(await service.IsStaleAsync(profile));

        await service.SyncAsync(profile, null, default);
        time.Now = time.Now.AddHours(23);
        Assert.False(await service.IsStaleAsync(profile));
        time.Now = time.Now.AddHours(2);
        Assert.True(await service.IsStaleAsync(profile));
    }

    [Fact]
    public async Task CredentialsNeeded_IsReported_NoDataLost()
    {
        using var dir = new TempDir();
        var protector = new FakeProtector();
        var (service, store, _, _) = Setup(dir, M3uFixture.Generate(3, groups: 1), protector);
        var xt = ProfileStoreTests.Xtream("x1");
        store.Add(xt, new ProfileSecrets(null, "a", "b"));
        protector.FailUnprotect = true;

        var result = await service.SyncAsync(xt, null, default);

        Assert.Equal(SyncErrorKind.CredentialsNeeded, result.Error);
        Assert.Equal(2, store.Profiles.Count);
    }

    [Fact]
    public async Task ReadOnlySettings_FailWithClearMessage_KeepCatalog()
    {
        using var dir = new TempDir();
        var (_, _, profile, time) = Setup(dir, M3uFixture.Generate(3, groups: 1));
        var paths = new AppPaths(dir.Path, false);
        // The same settings, but marked as written by a newer Zapline: loaded read-only, never rewritten.
        File.WriteAllText(paths.SettingsFile, File.ReadAllText(paths.SettingsFile).Replace("\"version\": 1", "\"version\": 999", StringComparison.Ordinal));
        var store = ProfileStore.Load(paths, new FakeProtector());
        Assert.True(store.IsReadOnly);
        var service = new SyncService(store, paths, new HttpClient(), time);

        var result = await service.SyncAsync(profile, null, default); // the playlist's account must be merged into the (read-only) store

        Assert.False(result.Success);
        Assert.Equal(SyncErrorKind.SettingsReadOnly, result.Error);
        Assert.Equal(SyncResult.Describe(SyncErrorKind.SettingsReadOnly), result.Message);
        Assert.Contains("newer Zapline", result.Message, StringComparison.Ordinal);
        Assert.NotEqual(SyncResult.Describe((SyncErrorKind)(-1)), result.Message);
    }

    [Fact]
    public async Task StorageFailure_OnOpen_IsAFailedResult_AndTheNextAttemptRetries()
    {
        using var dir = new TempDir();
        var (service, _, profile, _) = Setup(dir, M3uFixture.Generate(20, groups: 2));
        var dbPath = new AppPaths(dir.Path, false).ProfileDatabase(profile.Id);
        Directory.CreateDirectory(dbPath); // a folder where the database file should be: opening it fails

        var failed = await service.SyncAsync(profile, null, default);

        Assert.False(failed.Success);
        Assert.Equal(SyncErrorKind.StorageFailed, failed.Error);
        Assert.Equal(SyncResult.Describe(SyncErrorKind.StorageFailed), failed.Message);
        Directory.Delete(dbPath);

        var retried = await service.SyncAsync(profile, null, default); // the failed open must not be cached

        Assert.True(retried.Success);
        Assert.Equal(20, await (await service.OpenRepositoryAsync(profile)).CountAsync(ChannelQuery.All, default));
    }

    [Fact]
    public async Task PublicCreateClient_FilesNoMovies_ThePlaylistSyncDoes()
    {
        using var dir = new TempDir();
        var (service, store, profile, _) = Setup(dir, M3uFixture.Generate(40, groups: 4, vodEvery: 10));
        var sink = new ListSink();

        await service.CreateClient(profile, store.GetSecrets(profile)).SyncAsync(sink, null, default);

        Assert.Empty(sink.Movies); // the public overload is for callers that bring a sink without movie support
        await service.SyncAsync(profile, null, default);
        Assert.True((await (await service.OpenRepositoryAsync(profile)).Database.ReadAsync(conn => MigrationsTests.Scalar<long>(conn,
            "SELECT COUNT(*) FROM movies"))) > 0);
    }

    [Fact]
    public async Task DeleteProfileData_RemovesTheDatabaseFiles_AndAFreshOpenStartsEmpty()
    {
        using var dir = new TempDir();
        var (service, _, profile, _) = Setup(dir, M3uFixture.Generate(20, groups: 2));
        await service.SyncAsync(profile, null, default);
        var db = new AppPaths(dir.Path, false).ProfileDatabase(profile.Id);
        Assert.True(File.Exists(db));

        await service.DeleteProfileDataAsync(profile.Id);

        Assert.False(File.Exists(db));
        Assert.False(File.Exists(db + "-wal"));
        Assert.False(File.Exists(db + "-shm"));
    }

    [Fact]
    public async Task Dispose_ClosesTheDatabases_SoTheWalIsCheckpointed()
    {
        using var dir = new TempDir();
        var (service, _, profile, _) = Setup(dir, M3uFixture.Generate(20, groups: 2));
        await service.SyncAsync(profile, null, default);
        var db = new AppPaths(dir.Path, false).ProfileDatabase(profile.Id);

        service.Dispose();

        Assert.False(File.Exists(db + "-wal") && new FileInfo(db + "-wal").Length > 0);
    }

    private static (SyncService Service, ProfileStore Store, Profile Profile, ManualTime Time) SetupUrl(TempDir dir, HttpMessageHandler handler)
    {
        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        var store = ProfileStore.Load(paths, new FakeProtector());
        var profile = new Profile("u1", "Url", SourceKind.M3uUrl, null, null, Profile.DefaultUserAgent, LiveFormat.Ts, 24);
        store.Add(profile, new ProfileSecrets("http://prov.example/list.m3u", null, null));
        var time = new ManualTime(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero));
        return (new SyncService(store, paths, new HttpClient(handler), time), store, profile, time);
    }

    [Fact]
    public async Task ConcurrentSyncs_AreSerialized()
    {
        using var dir = new TempDir();
        var handler = new GatedHandler(M3uFixture.Generate(200, groups: 4));
        var (service, _, profile, _) = SetupUrl(dir, handler);

        var first = service.SyncAsync(profile, null, default);
        var second = service.SyncAsync(profile, null, default);
        await handler.WaitForEntryAsync();
        await Task.Delay(300); // the second sync would have entered by now if the gate didn't hold it back
        Assert.Equal(1, handler.Entered);
        handler.Release();
        var results = await Task.WhenAll(first, second);

        Assert.All(results, r => Assert.True(r.Success));
        Assert.Equal(2, handler.Entered);
        Assert.Equal(1, handler.MaxConcurrent);
        Assert.Equal(200, await (await service.OpenRepositoryAsync(profile)).CountAsync(ChannelQuery.All, default));
    }

    [Fact]
    public async Task UnexpectedException_IsRecordedAsFailure_OldCatalogKept_NoRawMessage()
    {
        using var dir = new TempDir();
        var fail = false;
        var playlist = M3uFixture.Generate(10, groups: 2);
        var handler = new RouteHandler(() => fail
            ? new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StreamContent(new ExplodingStream()) }
            : FakeHttpHandler.Text(playlist));
        var (service, _, profile, time) = SetupUrl(dir, handler);
        Assert.True((await service.SyncAsync(profile, null, default)).Success);
        var firstSuccess = time.Now;
        fail = true;
        time.Now = time.Now.AddHours(1);

        var result = await service.SyncAsync(profile, null, default);

        Assert.False(result.Success);
        Assert.DoesNotContain("secretpass", result.Message);
        Assert.DoesNotContain("boom", result.Message);
        Assert.Equal(SyncResult.Describe((SyncErrorKind)(-1)), result.Message);
        var recorded = await service.GetLastResultAsync(profile);
        Assert.False(recorded?.Success);
        Assert.Equal(result.Message, recorded?.Message);
        Assert.Equal(10, await (await service.OpenRepositoryAsync(profile)).CountAsync(ChannelQuery.All, default));
        Assert.Equal(firstSuccess, await service.GetLastSuccessAsync(profile));
    }

    [Fact]
    public async Task Failure_NeverLeaksRawExceptionText()
    {
        using var dir = new TempDir();
        var (service, _, profile, _) = Setup(dir, M3uFixture.Generate(5, groups: 1));
        File.Delete(profile.M3uFilePath!);

        var result = await service.SyncAsync(profile, null, default);

        Assert.False(result.Success);
        Assert.DoesNotContain(dir.Path, result.Message ?? "");
    }

    [Fact]
    public async Task Stale_WhenTheClockMovedBack()
    {
        using var dir = new TempDir();
        var (service, _, profile, time) = Setup(dir, M3uFixture.Generate(3, groups: 1));
        await service.SyncAsync(profile, null, default);
        Assert.False(await service.IsStaleAsync(profile));

        time.Now = time.Now.AddDays(-2);

        Assert.True(await service.IsStaleAsync(profile));
    }

    [Fact]
    public async Task Favorites_SurviveResync()
    {
        using var dir = new TempDir();
        var (service, _, profile, _) = Setup(dir, M3uFixture.Generate(20, groups: 2));
        await service.SyncAsync(profile, null, default);
        var repo = await service.OpenRepositoryAsync(profile);
        var channel = (await repo.GetPageAsync(ChannelQuery.All, 3, 1, default)).Single();
        await repo.SetFavoriteAsync(channel.Key, true, default);

        Assert.True((await service.SyncAsync(profile, null, default)).Success);

        var favs = await repo.GetPageAsync(new ChannelQuery(ChannelListKind.Favorites), 0, 10, default);
        Assert.Equal([channel.Key], favs.Select(c => c.Key));
        Assert.True(await repo.IsFavoriteAsync(channel.Key, default));
    }

    [Fact]
    public async Task AspectPrefs_SurviveResync()
    {
        using var dir = new TempDir();
        var (service, _, profile, _) = Setup(dir, M3uFixture.Generate(20, groups: 2));
        await service.SyncAsync(profile, null, default);
        var repo = await service.OpenRepositoryAsync(profile);
        var channel = (await repo.GetPageAsync(ChannelQuery.All, 3, 1, default)).Single();
        await repo.SetAspectAsync(channel.Key, "original", default);

        Assert.True((await service.SyncAsync(profile, null, default)).Success);

        Assert.Equal("original", await repo.GetAspectAsync(channel.Key, default));
    }

    /// <summary>Fails mid-body with a non-source exception whose message carries credentials.</summary>
    private sealed class ExplodingStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw Boom();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => throw Boom();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private static InvalidOperationException Boom() => new("boom http://prov.example/live/secretuser/secretpass/1.ts");
    }

    private sealed class RouteHandler(Func<HttpResponseMessage> route) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(route());
    }

    /// <summary>Records concurrent entry; every request blocks until <see cref="Release"/>.</summary>
    private sealed class GatedHandler(string playlist) : HttpMessageHandler
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _current;
        private int _max;
        private int _total;

        public int Entered => Volatile.Read(ref _total);

        public int MaxConcurrent => Volatile.Read(ref _max);

        public Task WaitForEntryAsync() => _entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        public void Release() => _gate.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var now = Interlocked.Increment(ref _current);
            Interlocked.Increment(ref _total);
            int seen;
            while ((seen = Volatile.Read(ref _max)) < now && Interlocked.CompareExchange(ref _max, now, seen) != seen)
            {
            }

            _entered.TrySetResult();
            try
            {
                await _gate.Task.WaitAsync(ct);
                return FakeHttpHandler.Text(playlist);
            }
            finally
            {
                Interlocked.Decrement(ref _current);
            }
        }
    }

    private sealed class CancelAfterFirst(CancellationTokenSource cts) : IProgress<SyncProgress>
    {
        public void Report(SyncProgress value)
        {
            if (value.Items > 0)
            {
                cts.Cancel();
            }
        }
    }
}
