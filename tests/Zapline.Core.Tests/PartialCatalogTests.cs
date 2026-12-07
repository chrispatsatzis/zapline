using System.Net;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Storage;
using Zapline.Core.Sync;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

/// <summary>A7: a slow first sync publishes partial catalogs; a refresh of a complete catalog never does.</summary>
public sealed class PartialCatalogTests
{
    private sealed class SteppedTime : TimeProvider
    {
        public long Ticks { get; set; }

        public override long TimestampFrequency => 1000;

        public override long GetTimestamp() => Ticks;

        public void Advance(TimeSpan by) => Ticks += (long)by.TotalMilliseconds;
    }

    // ----- writer ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task Checkpoint_PublishesWhatIsStaged_AndStagingKeepsGrowing()
    {
        using var dir = new TempDir();
        var db = await CatalogWriterTests.NewDb(dir);
        await CatalogWriterTests.Import(db, [new("old", "Old", 0)], [CatalogWriterTests.Ch("o1", "old", 0)]);
        var repo = new CatalogRepository(db);
        await repo.SetFavoriteAsync("o1", true, default);

        var w = new CatalogWriter(db, 2);
        await w.BeginAsync(default);
        await w.AddCategoryAsync(new("a", "A", 0), default);
        await w.AddChannelAsync(CatalogWriterTests.Ch("x", "a", 0), default);
        await w.AddChannelAsync(CatalogWriterTests.Ch("y", "a", 1), default);
        await w.AddChannelAsync(CatalogWriterTests.Ch("z", "a", 2), default);
        await w.CheckpointAsync(default);

        Assert.Equal(3, await repo.CountAsync(ChannelQuery.All, default));
        Assert.Equal(["A"], (await repo.GetCategoriesAsync(default)).Select(c => c.Name));
        Assert.Equal(1, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn,
            "SELECT COUNT(*) FROM sqlite_master WHERE name='ix_channels_category'")));

        await w.AddChannelAsync(CatalogWriterTests.Ch("w", "a", 3), default);
        await w.CommitAsync(default);

        Assert.Equal(4, await repo.CountAsync(ChannelQuery.All, default));
        Assert.Equal(0, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn,
            "SELECT COUNT(*) FROM sqlite_master WHERE name LIKE '%staging%'")));
        Assert.Equal(1, await db.ReadAsync(conn => MigrationsTests.Scalar<long>(conn,
            "SELECT COUNT(*) FROM favorites WHERE key='o1'"))); // user data is not part of the swap
    }

    // ----- policy ---------------------------------------------------------------------------------------------

    [Fact]
    public void Trigger_FirstCheckpoint_NeedsChannelsAndTime()
    {
        var time = new SteppedTime();
        var trigger = new CheckpointTrigger(new CheckpointPolicy(), time); // 1,500 channels, 10 s

        Assert.False(trigger.Due(5000)); // plenty of channels but a quick sync: never churn
        time.Advance(TimeSpan.FromSeconds(11));
        Assert.False(trigger.Due(1499));
        Assert.True(trigger.Due(1500));
    }

    [Fact]
    public void Trigger_NeverPublishesFewerThanTheMinimum()
    {
        var time = new SteppedTime();
        var trigger = new CheckpointTrigger(new CheckpointPolicy(), time);

        time.Advance(TimeSpan.FromMinutes(10)); // a very long wait does not make 52 channels worth opening Live for

        Assert.False(trigger.Due(0));
        Assert.False(trigger.Due(52));
        Assert.False(trigger.Due(299));
        Assert.True(trigger.Due(300));
    }

    [Fact]
    public void Trigger_LongWait_IsMeasuredFromTheEndOfTheCategoryList()
    {
        var time = new SteppedTime();
        var trigger = new CheckpointTrigger(new CheckpointPolicy(), time, categoryListPending: true);

        time.Advance(TimeSpan.FromSeconds(200)); // the list itself took ages
        Assert.False(trigger.Due(400));
        trigger.CategoriesComplete();
        Assert.False(trigger.Due(400));
        time.Advance(TimeSpan.FromSeconds(89));
        Assert.False(trigger.Due(400));
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.False(trigger.Due(299));
        Assert.True(trigger.Due(400)); // 91 s after the list completed
    }

    [Fact]
    public void Trigger_FirstChannelsRule_AppliesBeforeTheListCompletes()
    {
        var time = new SteppedTime();
        var trigger = new CheckpointTrigger(new CheckpointPolicy(), time, categoryListPending: true);

        time.Advance(TimeSpan.FromSeconds(20));

        Assert.True(trigger.Due(1500));
    }

    [Fact]
    public void Trigger_LaterCheckpoints_ByIntervalOrChannelsButNeverTooClose()
    {
        var time = new SteppedTime();
        var trigger = new CheckpointTrigger(new CheckpointPolicy(), time);
        time.Advance(TimeSpan.FromSeconds(91));
        Assert.True(trigger.Due(400));

        time.Advance(TimeSpan.FromSeconds(5));
        Assert.False(trigger.Due(9000)); // too soon after the last one
        time.Advance(TimeSpan.FromSeconds(6));
        Assert.True(trigger.Due(5500)); // 5,000 new channels
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.False(trigger.Due(5600));
        time.Advance(TimeSpan.FromSeconds(31));
        Assert.True(trigger.Due(5600)); // a minute passed
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.False(trigger.Due(5600)); // nothing new: nothing to publish
    }

    // ----- service --------------------------------------------------------------------------------------------

    internal static (SyncService Service, Profile Profile) Setup(TempDir dir, AsyncFakeHandler handler, CheckpointPolicy? policy = null,
        XtreamSyncOptions? xtream = null)
    {
        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        var store = ProfileStore.Load(paths, new FakeProtector());
        var profile = new Profile("px", "Xt", SourceKind.Xtream, null, XtreamFixture.Server, "UA/1", LiveFormat.Ts, 24);
        store.Add(profile, new ProfileSecrets(null, "alice", "s3cret"));
        var service = new SyncService(store, paths, new HttpClient(handler), TimeProvider.System, new SyncServiceOptions(
            policy ?? new CheckpointPolicy(1, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromMilliseconds(80), 5, TimeSpan.Zero, 0),
            new XtreamTimeouts(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5)),
            xtream ?? new XtreamSyncOptions(1, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20),
                RetryPassPause: TimeSpan.FromMilliseconds(5), StreamWorkersAfter: TimeSpan.FromHours(1))));
        return (service, profile);
    }

    private static AsyncFakeHandler SlowCategoryServer(int categories, int delayMs, Func<HttpRequestMessage, Task<HttpResponseMessage>>? bulk = null) =>
        new(async (r, ct) =>
        {
            switch (XtreamFixture.Action(r))
            {
                case "":
                    return XtreamFixture.Json(XtreamFixture.Auth());
                case "get_live_categories":
                    return XtreamFixture.Json(Catalog.Categories(categories));
                case "get_live_streams" when XtreamFixture.Query(r, "category_id") is { } id:
                    await Task.Delay(delayMs, ct);
                    return XtreamFixture.Json(Catalog.CategoryBody(id, 5));
                case "get_live_streams":
                    return bulk is null ? FakeHttpHandler.Status(HttpStatusCode.InternalServerError) : await bulk(r);
                default:
                    return FakeHttpHandler.Status(HttpStatusCode.NotFound);
            }
        });

    private sealed class Collect : IProgress<SyncProgress>
    {
        public List<SyncProgress> All { get; } = [];

        public void Report(SyncProgress value)
        {
            lock (All)
            {
                All.Add(value);
            }
        }
    }

    [Fact]
    public async Task SlowFirstSync_PublishesPartialCatalogs_BeforeItFinishes()
    {
        using var dir = new TempDir();
        var (service, profile) = Setup(dir, SlowCategoryServer(8, 60));
        var seen = new List<int>();
        var repo = await service.OpenRepositoryAsync(profile);
        service.CatalogSwapped += _ => seen.Add((int)repo.CountAsync(ChannelQuery.All, default).GetAwaiter().GetResult());
        var progress = new Collect();

        var result = await service.SyncAsync(profile, progress, default);

        Assert.True(result.Success);
        Assert.Equal(40, result.Channels);
        Assert.True(seen.Count >= 3, "swaps: " + string.Join(",", seen));
        Assert.True(seen[0] is > 0 and < 40, "first swap held " + seen[0]);
        Assert.Equal(seen.Order(), seen); // each publish holds at least as much as the last
        Assert.Equal(40, seen[^1]);
        Assert.Equal(40, await repo.CountAsync(ChannelQuery.All, default));
        Assert.Contains(progress.All, p => p.Usable);
        Assert.False(progress.All.TakeWhile(p => p.Phase != SyncPhase.Saving).First().Usable); // before the first swap nothing is usable
    }

    [Fact]
    public async Task Refresh_OfACompleteCatalog_StaysAtomic()
    {
        using var dir = new TempDir();
        var (service, profile) = Setup(dir, SlowCategoryServer(6, 40));
        Assert.True((await service.SyncAsync(profile, null, default)).Success);
        var repo = await service.OpenRepositoryAsync(profile);
        var swaps = 0;
        var counts = new List<int>();
        service.CatalogSwapped += _ => Interlocked.Increment(ref swaps);
        using var watch = new CancellationTokenSource();
        var poll = Task.Run(async () =>
        {
            while (!watch.IsCancellationRequested)
            {
                counts.Add((int)await repo.CountAsync(ChannelQuery.All, default));
                await Task.Delay(10);
            }
        });
        var progress = new Collect();

        var result = await service.SyncAsync(profile, progress, default);
        await watch.CancelAsync();
        await poll;

        Assert.True(result.Success);
        Assert.Equal(1, swaps);
        Assert.All(counts, c => Assert.Equal(30, c)); // never a partial list over a complete one
        Assert.DoesNotContain(progress.All, p => p.Usable);
    }

    [Fact]
    public async Task QuickFirstSync_NeverPublishesPartials()
    {
        using var dir = new TempDir();
        var (service, profile) = Setup(dir, SlowCategoryServer(4, 0), new CheckpointPolicy()); // shipping policy
        var swaps = 0;
        service.CatalogSwapped += _ => swaps++;

        Assert.True((await service.SyncAsync(profile, null, default)).Success);

        Assert.Equal(1, swaps);
    }

    [Fact]
    public async Task CancelledFirstSync_LeavesThePartialCatalog_AndStaysStale()
    {
        using var dir = new TempDir();
        var (service, profile) = Setup(dir, SlowCategoryServer(30, 60));
        using var cts = new CancellationTokenSource();
        service.CatalogSwapped += _ => cts.Cancel();

        var result = await service.SyncAsync(profile, null, cts.Token);

        Assert.Equal(SyncErrorKind.Cancelled, result.Error);
        var repo = await service.OpenRepositoryAsync(profile);
        Assert.True(await repo.CountAsync(ChannelQuery.All, default) > 0);
        Assert.True(await service.IsStaleAsync(profile)); // not a complete catalog: the next start syncs again
    }

    [Fact]
    public async Task BulkThatBrokeAfterALongWait_IsSkippedNextTime()
    {
        using var dir = new TempDir();
        var bulkCalls = 0;
        var handler = SlowCategoryServer(4, 0, async _ =>
        {
            Interlocked.Increment(ref bulkCalls);
            return await Task.FromResult(ScriptedStream.Response(Catalog.Grouped(4, 5)[..300], 1000, TimeSpan.FromMilliseconds(120)));
        });
        var (service, profile) = Setup(dir, handler, new CheckpointPolicy(),
            new XtreamSyncOptions(2, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20), null, TimeSpan.FromMilliseconds(100),
                StreamWorkersAfter: TimeSpan.FromHours(1)));

        Assert.True((await service.SyncAsync(profile, null, default)).Success);
        Assert.True((await service.SyncAsync(profile, null, default)).Success);

        Assert.Equal(1, bulkCalls);
    }
}
