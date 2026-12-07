using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Data.Sqlite;
using Zapline.Core.Models;
using Zapline.Core.Sources;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Storage;
using Zapline.Core.Sync;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

/// <summary>
/// The slow-provider rework: a finished category is written at once whatever the others are doing (no head-of-line
/// blocking), the stored order and numbers do not depend on the completion order, the category list feeds the workers
/// while it is still arriving, a re-sync fetches the biggest categories first. All with fake servers whose responses
/// are released by the test, so nothing here depends on how fast the machine is.
/// </summary>
public sealed class HeadOfLineSyncTests
{
    private static readonly XtreamTimeouts Timeouts = new(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5));
    private static readonly ProfileSecrets Secrets = new(null, "alice", "s3cret");
    private static readonly Profile TheProfile = new("p", "Xt", SourceKind.Xtream, null, XtreamFixture.Server, "UA/1", LiveFormat.Ts, 24);

    private static XtreamSyncOptions Options(int concurrency, bool skipBulk = true, IReadOnlyDictionary<string, int>? counts = null,
        TimeSpan? streamAfter = null) =>
        new(concurrency, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20), null, null, skipBulk, streamAfter, counts);

    private static XtreamSourceClient Client(HttpMessageHandler h, XtreamSyncOptions o) =>
        new(TheProfile, Secrets, new HttpClient(h), Timeouts, o);

    private static Task<HttpResponseMessage> Json(string body) => Task.FromResult(XtreamFixture.Json(body));

    /// <summary>A server whose per-category answers are produced by <paramref name="category"/>; everything else is fixed.</summary>
    private static AsyncFakeHandler Server(int categories, Func<string, CancellationToken, Task<HttpResponseMessage>> category,
        Func<CancellationToken, Task<HttpResponseMessage>>? categoryList = null) =>
        new((r, ct) => XtreamFixture.Action(r) switch
        {
            "" => Json(XtreamFixture.Auth()),
            "get_live_categories" => categoryList is null ? Json(Catalog.Categories(categories)) : categoryList(ct),
            "get_live_streams" when XtreamFixture.Query(r, "category_id") is { } id => category(id, ct),
            _ => Task.FromResult(FakeHttpHandler.Status(HttpStatusCode.InternalServerError)),
        });

    private static async Task Until(Func<bool> condition, string what)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (limit.IsCancellationRequested)
            {
                Assert.Fail("Timed out waiting for " + what);
            }

            await Task.Delay(5);
        }
    }

    private static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Records every sink call in arrival order, and tells the test each time a category completes.</summary>
    private sealed class RecordingSink : ISyncSink
    {
        private readonly object _gate = new();
        private readonly SemaphoreSlim _loaded = new(0);
        private readonly List<string> _loadedKeys = [];

        public List<ChannelRecord> Channels { get; } = [];

        public List<CategoryRecord> Categories { get; } = [];

        public int ChannelCount
        {
            get
            {
                lock (_gate)
                {
                    return Channels.Count;
                }
            }
        }

        public string[] Loaded
        {
            get
            {
                lock (_gate)
                {
                    return [.. _loadedKeys];
                }
            }
        }

        public ValueTask AddCategoryAsync(CategoryRecord category, CancellationToken ct)
        {
            lock (_gate)
            {
                Categories.Add(category);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask AddChannelAsync(ChannelRecord channel, CancellationToken ct)
        {
            lock (_gate)
            {
                Channels.Add(channel);
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask MarkCategoryLoadedAsync(string key, CancellationToken ct)
        {
            lock (_gate)
            {
                _loadedKeys.Add(key);
            }

            _loaded.Release();
            return ValueTask.CompletedTask;
        }

        public Task WaitForOneCategoryAsync() => _loaded.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // ----- A: no head-of-line blocking ------------------------------------------------------------------------

    [Fact]
    public async Task SlowFirstCategory_DoesNotBlockTheOnesBehindIt()
    {
        var release = Gate();
        var h = Server(6, async (id, ct) =>
        {
            if (id == "1")
            {
                await release.Task.WaitAsync(ct);
            }

            return XtreamFixture.Json(Catalog.CategoryBody(id, 5));
        });
        var sink = new RecordingSink();

        var sync = Client(h, Options(4)).SyncAsync(sink, null, default);
        await Until(() => sink.ChannelCount == 25, "categories 2-6 to be written while category 1 is still downloading");

        Assert.False(sync.IsCompleted);
        Assert.DoesNotContain("1", sink.Loaded);
        Assert.DoesNotContain(sink.Channels, c => c.CategoryKey == "1");

        release.SetResult();
        var stats = await sync;
        Assert.Equal(30, stats.Channels);
        Assert.Equal("1", sink.Loaded[^1]); // it finished last and was written last
    }

    [Fact]
    public async Task SlowFirstCategory_LaterOnesAreInACheckpoint_BeforeItFinishes()
    {
        using var dir = new TempDir();
        var release = Gate();
        var handler = new AsyncFakeHandler(async (r, ct) =>
        {
            switch (XtreamFixture.Action(r))
            {
                case "":
                    return XtreamFixture.Json(XtreamFixture.Auth());
                case "get_live_categories":
                    return XtreamFixture.Json(Catalog.Categories(6));
                case "get_live_streams" when XtreamFixture.Query(r, "category_id") is { } id:
                    if (id == "1")
                    {
                        await release.Task.WaitAsync(ct);
                    }

                    return XtreamFixture.Json(Catalog.CategoryBody(id, 5));
                default:
                    return FakeHttpHandler.Status(HttpStatusCode.InternalServerError);
            }
        });
        var (service, profile) = PartialCatalogTests.Setup(dir, handler,
            new CheckpointPolicy(25, TimeSpan.Zero, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5), 100_000, TimeSpan.Zero, 0), Options(4));
        var repo = await service.OpenRepositoryAsync(profile);
        IReadOnlyList<CategorySummary>? atCheckpoint = null;
        var firstSwap = Gate();
        service.CatalogSwapped += _ =>
        {
            if (atCheckpoint is null && repo.CountAsync(ChannelQuery.All, default).GetAwaiter().GetResult() >= 25)
            {
                atCheckpoint = repo.GetCategoriesAsync(default).GetAwaiter().GetResult();
                firstSwap.TrySetResult();
            }
        };

        var sync = service.SyncAsync(profile, null, default);
        await firstSwap.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(sync.IsCompleted); // category 1 has not finished
        release.SetResult();
        Assert.True((await sync).Success);

        Assert.NotNull(atCheckpoint);
        Assert.Equal(["1", "2", "3", "4", "5", "6"], atCheckpoint.Select(c => c.Key));
        Assert.Equal([false, true, true, true, true, true], atCheckpoint.Select(c => c.Loaded));
        Assert.Equal([0, 5, 5, 5, 5, 5], atCheckpoint.Select(c => c.ChannelCount));
        Assert.All(await repo.GetCategoriesAsync(default), c => Assert.True(c.Loaded)); // the final swap loads everything
    }

    // ----- A: the result does not depend on the completion order -----------------------------------------------

    /// <summary>Per-category body: positions with an even index have no provider number (num 0); stream 9999 is in categories 2 and 5.</summary>
    private static string Body(string id)
    {
        var c = int.Parse(id, CultureInfo.InvariantCulture);
        var sb = new StringBuilder("[");
        for (var i = 1; i <= 4; i++)
        {
            var sid = c * 1000 + i;
            sb.Append(CultureInfo.InvariantCulture,
                $$"""{"num":{{(i % 2 == 0 ? 0 : sid)}},"name":"Channel {{sid}}","stream_id":{{sid}},"category_id":"{{id}}"},""");
        }

        if (c is 2 or 5)
        {
            sb.Append(CultureInfo.InvariantCulture, $$"""{"num":0,"name":"Shared","stream_id":9999,"category_id":"{{id}}"},""");
        }

        sb.Length--;
        return sb.Append(']').ToString();
    }

    private static async Task<(List<string[]> Rows, List<string> Arrival)> RunInOrderAsync(IReadOnlyList<int> completionOrder)
    {
        using var dir = new TempDir();
        var db = await CatalogWriterTests.NewDb(dir);
        var gates = Enumerable.Range(1, completionOrder.Count).ToDictionary(i => i.ToString(CultureInfo.InvariantCulture), _ => Gate());
        var h = Server(completionOrder.Count, async (id, ct) =>
        {
            await gates[id].Task.WaitAsync(ct);
            return XtreamFixture.Json(Body(id));
        });
        var tracking = new TrackingWriter(new CatalogWriter(db, 7));
        await tracking.Writer.BeginAsync(default);

        var sync = Client(h, Options(completionOrder.Count)).SyncAsync(tracking, null, default);
        await Until(() => h.CategoryRequests.Count() == completionOrder.Count, "every category to be requested");
        foreach (var category in completionOrder)
        {
            gates[category.ToString(CultureInfo.InvariantCulture)].SetResult();
            await tracking.WaitForOneCategoryAsync();
        }

        await sync;
        await tracking.Writer.CommitAsync(default);
        var rows = await db.ReadAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, key, number, category_key, sort, name FROM channels ORDER BY id";
            using var r = cmd.ExecuteReader();
            var list = new List<string[]>();
            while (r.Read())
            {
                list.Add(Enumerable.Range(0, r.FieldCount).Select(i => Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture)!).ToArray());
            }

            return list;
        });
        db.Dispose();
        return (rows, tracking.Arrival);
    }

    /// <summary>A real writer that also records the order channels arrived in and tells the test when a category completes.</summary>
    private sealed class TrackingWriter(CatalogWriter writer) : ISyncSink
    {
        private readonly SemaphoreSlim _loaded = new(0);

        public CatalogWriter Writer { get; } = writer;

        public List<string> Arrival { get; } = [];

        public ValueTask AddCategoryAsync(CategoryRecord category, CancellationToken ct) => Writer.AddCategoryAsync(category, ct);

        public ValueTask AddChannelAsync(ChannelRecord channel, CancellationToken ct)
        {
            Arrival.Add(channel.Key);
            return Writer.AddChannelAsync(channel, ct);
        }

        public ValueTask MarkCategoryLoadedAsync(string key, CancellationToken ct)
        {
            _loaded.Release();
            return Writer.MarkCategoryLoadedAsync(key, ct);
        }

        public ValueTask CategoriesCompleteAsync(CancellationToken ct) => ValueTask.CompletedTask;

        public Task WaitForOneCategoryAsync() => _loaded.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CompletionOrder_NeverChangesTheStoredOrderOrNumbers()
    {
        var inOrder = await RunInOrderAsync([1, 2, 3, 4, 5, 6, 7]);
        var reversed = await RunInOrderAsync([7, 6, 5, 4, 3, 2, 1]);
        var shuffled = await RunInOrderAsync([4, 1, 7, 3, 6, 2, 5]);

        Assert.Equal(inOrder.Rows, reversed.Rows);
        Assert.Equal(inOrder.Rows, shuffled.Rows);
        Assert.NotEqual(inOrder.Arrival, reversed.Arrival); // the runs really did write in different orders
        Assert.NotEqual(inOrder.Arrival, shuffled.Arrival);

        var rows = inOrder.Rows;
        Assert.Equal(7 * 4 + 1, rows.Count); // stream 9999 is in two categories and stored once
        var keys = rows.Select(r => r[1]).ToList();
        Assert.Equal("1001", keys[0]);
        Assert.Equal(["2001", "2002", "2003", "2004", "9999", "3001"], keys.Skip(4).Take(6)); // the provider's order, not the arrival order
        var row = (string key) => rows.Single(r => r[1] == key);
        Assert.Equal("1001", row("1001")[2]); // a provider number is kept
        Assert.Equal("2", row("1002")[2]); // the others are numbered by rank
        Assert.Equal("9", row("9999")[2]);
        Assert.Equal("2", row("9999")[3]); // the copy in the lower category survives, however the race went
        Assert.Equal(Enumerable.Range(1, rows.Count).Select(i => i.ToString(CultureInfo.InvariantCulture)), rows.Select(r => r[0]));
    }

    // ----- B: the category list feeds the workers while it arrives ---------------------------------------------

    /// <summary>Delivers <paramref name="first"/>, waits for <paramref name="open"/>, then delivers <paramref name="rest"/>.</summary>
    private sealed class GatedStream(string first, string rest, Task open) : Stream
    {
        private readonly byte[] _first = Encoding.UTF8.GetBytes(first);
        private readonly byte[] _rest = Encoding.UTF8.GetBytes(rest);
        private int _pos;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_pos == _first.Length)
            {
                await open.WaitAsync(ct).ConfigureAwait(false);
            }

            var all = _pos < _first.Length ? _first : _rest;
            var offset = _pos < _first.Length ? _pos : _pos - _first.Length;
            var n = Math.Min(buffer.Length, all.Length - offset);
            all.AsMemory(offset, n).CopyTo(buffer);
            _pos += n;
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpResponseMessage Streamed(Stream body) => new(HttpStatusCode.OK) { Content = new StreamContent(body) };

    private static (string First, string Tail) SplitList(int count, int firstCount)
    {
        var all = Catalog.Categories(count);
        var cut = all.IndexOf($"{{\"category_id\":\"{firstCount + 1}\"", StringComparison.Ordinal);
        return (all[..(cut - 1)], all[(cut - 1)..]); // "[{..},{..}" then ",{..}]"
    }

    [Fact]
    public async Task Workers_StartBeforeTheCategoryListCompletes()
    {
        var listOpen = Gate();
        var (first, rest) = SplitList(8, 3);
        var h = Server(8, (id, _) => Json(Catalog.CategoryBody(id, 4)),
            _ => Task.FromResult(Streamed(new GatedStream(first, rest, listOpen.Task))));
        var sink = new RecordingSink();
        var reports = new List<SyncProgress>();

        var sync = Client(h, Options(4)).SyncAsync(sink, new Collect(reports), default);
        await Until(() => sink.ChannelCount == 12, "the first three categories to be fetched and written while the list is still arriving");

        Assert.False(sync.IsCompleted);
        Assert.Equal(["1", "2", "3"], h.CategoryRequests.Order());
        Assert.Equal(["1", "2", "3"], sink.Categories.Select(c => c.Key)); // the categories are emitted as they are parsed
        Assert.All(sink.Categories, c => Assert.False(c.Loaded));
        lock (reports)
        {
            var during = reports.Where(p => p.Step == "Getting channels").ToList();
            Assert.NotEmpty(during);
            Assert.All(during, p => Assert.False(p.TotalKnown)); // "3 categories", not "3 of 3"
            Assert.All(during, p => Assert.Null(p.Remaining));
        }

        listOpen.SetResult();
        var stats = await sync;

        Assert.Equal(32, stats.Channels);
        Assert.Equal(8, h.CategoryRequests.Count());
        Assert.Equal(["1", "2", "3", "4", "5", "6", "7", "8"], sink.Categories.Select(c => c.Key));
        Assert.True(stats.BulkUnsupported is null); // SkipBulk was already set: nothing new learned
    }

    [Fact]
    public async Task ASlowCategoryList_MeansNoBulkAttempt_AndIsRemembered()
    {
        var listOpen = Gate();
        var (first, rest) = SplitList(6, 2);
        var h = Server(6, (id, _) => Json(Catalog.CategoryBody(id, 3)),
            _ => Task.FromResult(Streamed(new GatedStream(first, rest, listOpen.Task))));
        var sink = new RecordingSink();

        // Not told to skip the bulk list: the list is still arriving after `streamAfter`, which is what says "slow server".
        var sync = Client(h, Options(3, skipBulk: false, streamAfter: TimeSpan.Zero) with { BulkUnsupportedListAfter = TimeSpan.Zero }).SyncAsync(sink, null, default);
        await Until(() => sink.ChannelCount == 6, "the first two categories to be written");
        listOpen.SetResult();
        var stats = await sync;

        Assert.Equal(18, stats.Channels);
        Assert.Equal(0, h.Count(u => u.Query.Contains("action=get_live_streams", StringComparison.Ordinal) && !u.Query.Contains("category_id", StringComparison.Ordinal)));
        Assert.True(stats.BulkUnsupported);
    }

    [Fact]
    public async Task ACategoryListThatMerelyNeededAFewSeconds_ProvesNothingAboutTheBulkList()
    {
        var listOpen = Gate();
        var (first, rest) = SplitList(6, 2);
        var h = Server(6, (id, _) => Json(Catalog.CategoryBody(id, 3)),
            _ => Task.FromResult(Streamed(new GatedStream(first, rest, listOpen.Task))));
        var sink = new RecordingSink();

        // Workers started early (the list was still arriving), but it finishes well under the 30 s that would mean "slow server".
        var sync = Client(h, Options(3, skipBulk: false, streamAfter: TimeSpan.Zero)).SyncAsync(sink, null, default);
        await Until(() => sink.ChannelCount == 6, "the first two categories to be written");
        listOpen.SetResult();
        var stats = await sync;

        Assert.Equal(18, stats.Channels);
        Assert.Null(stats.BulkUnsupported); // not remembered: the next sync may well get the bulk list in a second
    }

    [Fact]
    public async Task ARetriedCategoryList_OnlyEnqueuesTheNewCategories()
    {
        var calls = 0;
        var full = Catalog.Categories(5);
        var h = Server(5, (id, _) => Json(Catalog.CategoryBody(id, 2)), _ =>
            Interlocked.Increment(ref calls) == 1
                ? Task.FromResult(XtreamFixture.Truncated(full, full.IndexOf("{\"category_id\":\"4\"", StringComparison.Ordinal) + 12)) // broken inside category 4
                : Json(full));
        var sink = new RecordingSink();

        var stats = await Client(h, Options(2)).SyncAsync(sink, null, default);

        Assert.Equal(2, calls);
        Assert.Equal(10, stats.Channels);
        Assert.Equal(["1", "2", "3", "4", "5"], h.CategoryRequests.Order()); // each exactly once
        Assert.Equal(5, sink.Categories.Count);
    }

    // ----- C: biggest first on a re-sync -------------------------------------------------------------------------

    [Fact]
    public async Task ReSync_FetchesTheBiggestCategoriesFirst_AndAFirstSyncKeepsListOrder()
    {
        var counts = new Dictionary<string, int> { ["1"] = 1, ["2"] = 50, ["3"] = 10, ["4"] = 200, ["5"] = 5 };
        var h = Server(6, (id, _) => Json(Catalog.CategoryBody(id, 1)));
        await Client(h, Options(1, counts: counts)).SyncAsync(new ListSink(), null, default);

        Assert.Equal(["6", "4", "2", "3", "5", "1"], h.CategoryRequests); // 6 was not there last time: unknown size goes first

        var first = Server(6, (id, _) => Json(Catalog.CategoryBody(id, 1)));
        await Client(first, Options(1)).SyncAsync(new ListSink(), null, default);

        Assert.Equal(["1", "2", "3", "4", "5", "6"], first.CategoryRequests);
    }

    [Fact]
    public async Task ReSync_ThroughTheService_UsesTheCountsOfTheLastSync()
    {
        using var dir = new TempDir();
        var h = Server(5, (id, _) => Json(Catalog.CategoryBody(id, int.Parse(id, CultureInfo.InvariantCulture) switch { 1 => 2, 2 => 9, 3 => 1, 4 => 7, _ => 4 })));
        var (service, profile) = PartialCatalogTests.Setup(dir, h, new CheckpointPolicy(), Options(1, skipBulk: false));

        Assert.True((await service.SyncAsync(profile, null, default)).Success);
        var firstRun = h.CategoryRequests.ToList();
        Assert.Equal(["1", "2", "3", "4", "5"], firstRun);

        Assert.True((await service.SyncAsync(profile, null, default)).Success);

        Assert.Equal(["2", "4", "5", "1", "3"], h.CategoryRequests.Skip(firstRun.Count));
    }

    // ----- D/E: progress ------------------------------------------------------------------------------------------

    private sealed class Collect(List<SyncProgress> into) : IProgress<SyncProgress>
    {
        public void Report(SyncProgress value)
        {
            lock (into)
            {
                into.Add(value);
            }
        }
    }

    [Fact]
    public async Task TimeLeft_IsHiddenUntilTwentyCategoriesAreDone()
    {
        var h = Server(30, async (id, ct) =>
        {
            await Task.Delay(3, ct);
            return XtreamFixture.Json(Catalog.CategoryBody(id, 2));
        });
        var reports = new List<SyncProgress>();

        await Client(h, Options(2)).SyncAsync(new ListSink(), new Collect(reports), default);

        List<SyncProgress> steps;
        lock (reports)
        {
            steps = [.. reports.Where(p => p.Step == "Getting channels")];
        }

        Assert.All(steps.Where(p => !p.TotalKnown), p => Assert.Null(p.Remaining)); // never an estimate while the list is still arriving
        Assert.All(steps.Where(p => p.StepIndex < 20), p => Assert.Null(p.Remaining));
        Assert.Contains(steps, p => p.StepIndex >= 20 && p.Remaining is not null);
        Assert.Contains(steps, p => p is { StepIndex: 30, StepCount: 30 });
    }

    [Fact]
    public void ProgressText_ShowsCategoriesChannelsAndTimeLeft()
    {
        var inv = CultureInfo.InvariantCulture;

        Assert.Equal("Getting channels · 37 of 910 categories · 4,800 channels · about 12 min left",
            SyncProgressText.Format(new SyncProgress(SyncPhase.Downloading, 4800, 0, null, "Getting channels", 37, 910,
                Remaining: TimeSpan.FromMinutes(11.6)), inv));
        Assert.Equal("Getting channels · 5 categories · 600 channels",
            SyncProgressText.Format(new SyncProgress(SyncPhase.Downloading, 600, 0, null, "Getting channels", 5, 5, TotalKnown: false), inv));
        Assert.Equal("Getting channels · 800 of 910 categories · 24,000 channels · less than a minute left",
            SyncProgressText.Format(new SyncProgress(SyncPhase.Downloading, 24000, 0, null, "Getting channels", 800, 910,
                Remaining: TimeSpan.FromSeconds(40)), inv));
        Assert.Equal("Still loading · 212 of 910 categories · 8,400 channels",
            SyncProgressText.Banner(new SyncProgress(SyncPhase.Downloading, 8400, 0, null, "Getting channels", 212, 910, Usable: true), inv));
        Assert.Equal("Getting channels · 100 of 910 categories · 1,000 channels · about 1 h 05 min left",
            SyncProgressText.Format(new SyncProgress(SyncPhase.Downloading, 1000, 0, null, "Getting channels", 100, 910,
                Remaining: TimeSpan.FromMinutes(65)), inv));
    }

    [Fact]
    public async Task ACheckpoint_KeepsSayingHowManyCategoriesAreDone()
    {
        using var dir = new TempDir();
        var h = Server(8, async (id, ct) =>
        {
            await Task.Delay(30, ct);
            return XtreamFixture.Json(Catalog.CategoryBody(id, 5));
        });
        var (service, profile) = PartialCatalogTests.Setup(dir, h, xtream: Options(1));
        var reports = new List<SyncProgress>();

        await service.SyncAsync(profile, new Collect(reports), default);

        lock (reports)
        {
            var usable = reports.Where(p => p.Usable && p.Phase == SyncPhase.Downloading).ToList();
            Assert.NotEmpty(usable);
            Assert.Contains(usable, p => p is { Step: "Getting channels", StepCount: > 0 }); // category progress survives the checkpoint
        }
    }
}
