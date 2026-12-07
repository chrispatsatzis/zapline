using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Core.Sync;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

/// <summary>The small review fixes around the sync: progress ordering, atomic state, and the exit race.</summary>
public sealed class SyncMinorFixesTests
{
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
    public void MarkUsable_ReannouncesTheLatestReport_WithTheFlag()
    {
        var sink = new Collect();
        var usable = new UsableFlag();
        var progress = new UsableProgress(sink, usable);
        progress.Report(new SyncProgress(SyncPhase.Downloading, 100, 0, null, "Getting channels", 3, 10));

        progress.MarkUsable(() => new SyncProgress(SyncPhase.Downloading, 1, 0, null));
        progress.Report(new SyncProgress(SyncPhase.Downloading, 150, 0, null, "Getting channels", 4, 10));

        Assert.Equal([100, 100, 150], sink.All.Select(p => p.Items));
        Assert.Equal([false, true, true], sink.All.Select(p => p.Usable)); // every report after the first publish says so
        Assert.Equal(3, sink.All[1].StepIndex); // the chip keeps its "3 of 10"
    }

    [Fact]
    public async Task MarkUsable_NeverStepsTheChipBack_WhileTheSourceKeepsReporting()
    {
        var sink = new Collect();
        var progress = new UsableProgress(sink, new UsableFlag());
        using var stop = new CancellationTokenSource();
        var marks = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                progress.MarkUsable(() => new SyncProgress(SyncPhase.Downloading, 0, 0, null));
            }
        });

        for (var i = 1; i <= 20_000; i++)
        {
            progress.Report(new SyncProgress(SyncPhase.Downloading, i, 0, null));
        }

        await stop.CancelAsync();
        await marks;

        var items = sink.All.Select(p => p.Items).Where(n => n > 0).ToList();
        Assert.Equal(items.Order(), items); // a re-announcement of a stale report would have gone backwards
    }

    [Fact]
    public async Task Dispose_WaitsForTheWriteInFlight_InsteadOfClosingTheConnectionUnderIt()
    {
        using var dir = new TempDir();
        var db = new ProfileDatabase(dir.File("p.db"));
        await db.InitializeAsync();
        var inside = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();
        var write = db.WriteAsync(conn =>
        {
            inside.Set();
            release.Wait(TimeSpan.FromSeconds(10));
            ProfileDatabase.Execute(conn, "CREATE TABLE late(x)"); // would throw on a closed connection
        });
        inside.Wait(TimeSpan.FromSeconds(10));

        var dispose = Task.Run(db.Dispose);
        await Task.Delay(100); // Dispose is waiting on the gate, not finished
        Assert.False(dispose.IsCompleted);
        release.Set();

        await write; // completed normally: the connection was still open
        await dispose;
        await Assert.ThrowsAsync<ObjectDisposedException>(() => db.WriteAsync(_ => { }));
    }

    [Fact]
    public async Task Dispose_WithoutAWriteInFlight_IsImmediate_AndIdempotent()
    {
        using var dir = new TempDir();
        var db = new ProfileDatabase(dir.File("p.db"));
        await db.InitializeAsync();

        db.Dispose();
        db.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => db.WriteAsync(_ => { }));
    }

    private static async Task<CatalogWriter> Staging(ProfileDatabase db)
    {
        var w = new CatalogWriter(db, 100);
        await w.BeginAsync(default);
        await w.AddCategoryAsync(new("a", "A", 0), default);
        return w;
    }

    private static async Task<List<string>> Keys(CatalogRepository repo, string category) =>
        (await repo.GetPageAsync(ChannelQuery.ForCategory(category), 0, 100, default)).Select(c => c.Key).ToList();

    [Fact]
    public async Task Checkpoint_FilesOrphanChannelsUnderOther_BeforePublishing()
    {
        using var dir = new TempDir();
        var db = await CatalogWriterTests.NewDb(dir);
        var repo = new CatalogRepository(db);
        var w = await Staging(db);
        await w.AddChannelAsync(CatalogWriterTests.Ch("a1", "a", 0), default);
        await w.AddChannelAsync(CatalogWriterTests.Ch("z1", "99", 1), default); // its category is not in the list (yet)
        await w.AddChannelAsync(CatalogWriterTests.Ch("u1", "uncategorized", 2), default);

        await w.CheckpointAsync(default);

        Assert.Equal(["A", "Other (99)", "Uncategorized"], (await repo.GetCategoriesAsync(default)).Select(c => c.Name));
        Assert.Equal(["z1"], await Keys(repo, "99"));
    }


    [Fact]
    public async Task EstimateCountsBufferedChannels_AndTheStagedCountIsExactAfterAFlush()
    {
        using var dir = new TempDir();
        var db = await CatalogWriterTests.NewDb(dir);
        var w = await Staging(db);
        await w.AddChannelAsync(CatalogWriterTests.Ch("a1", "a", 5), default);
        await w.AddChannelAsync(CatalogWriterTests.Ch("a1", "a", 1), default); // the same stream again, with a lower key: replaces its twin

        Assert.Equal(2, w.ChannelsEstimate);
        await w.CheckpointAsync(default);

        Assert.Equal(1, w.ChannelsWritten);
        Assert.Equal(1, w.ChannelsEstimate);
    }
}
