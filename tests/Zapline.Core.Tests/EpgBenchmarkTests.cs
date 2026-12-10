using System.Diagnostics;
using Zapline.Core.Epg;
using Zapline.Core.Models;
using Zapline.Core.Storage;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

/// <summary>Spec §8: synthetic 8-day guide; now/next and Guide-window queries &lt; 50 ms (median of 5 after a warm-up).</summary>
[Collection("Benchmarks")]
[Trait("Category", "Timing")]
public sealed class EpgBenchmarkTests(ITestOutputHelper output)
{
    private const int Channels = 3000;
    private const int Hours = 8 * 24;

    [Fact]
    public async Task GuideQueries_StayUnder50Ms()
    {
        using var dir = new TempDir();
        using var db = await CatalogWriterTests.NewDb(dir);
        var cats = Enumerable.Range(0, 30).Select(i => new CategoryRecord("c" + i, "C" + i, i));
        var chans = Enumerable.Range(0, Channels).Select(i => EpgWriterTests.Live("k" + i, "Channel " + i, "g" + i, i, "c" + (i % 30)));
        await CatalogWriterTests.Import(db, cats, chans);

        var start = EpgWriterTests.T0 - 24 * 3600;
        var w = new EpgWriter(db);
        await w.BeginAsync(default);
        for (var c = 0; c < Channels; c++)
        {
            await w.AddChannelAsync(new XmltvChannel("g" + c, ["Channel " + c]), default);
        }

        for (var c = 0; c < Channels; c++)
        {
            for (var h = 0; h < Hours; h++)
            {
                await w.AddProgrammeAsync(new XmltvProgramme("g" + c, start + h * 3600L, start + (h + 1) * 3600L, $"Show {c}/{h}", "A description of moderate length for realism."), default);
            }
        }

        var sw = Stopwatch.StartNew();
        await w.CommitAsync(new EpgWriter.CommitOptions(), default);
        output.WriteLine($"swap with map recompute: {sw.ElapsedMilliseconds} ms");

        var repo = new EpgRepository(db);
        var now = DateTimeOffset.FromUnixTimeSeconds(EpgWriterTests.T0 + 1234);
        var visible = Enumerable.Range(1000, 200).Select(i => "k" + i).ToArray();
        var rows = Enumerable.Range(2000, 20).Select(i => "k" + i).ToArray();

        var nowMs = await Time(() => repo.GetNowAsync(visible, now, default));
        var windowMs = await Time(() => repo.GetWindowAsync(rows, now.AddMinutes(-30), now.AddHours(3), default));
        var day = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var scheduleMs = await Time(() => repo.GetScheduleAsync("k42", day, day.AddDays(1), default));
        var nowNextMs = await Time(() => repo.GetNowNextAsync("k42", now, default));
        output.WriteLine($"now×200 {nowMs:0.0} ms, window 20×3h {windowMs:0.0} ms, schedule 1 day {scheduleMs:0.0} ms, now/next {nowNextMs:0.0} ms");

        Assert.All(new[] { nowMs, windowMs, scheduleMs, nowNextMs }, ms => Assert.True(ms < 50, $"{ms:0.0} ms"));
        Assert.Equal(200, (await repo.GetNowAsync(visible, now, default)).Count);
    }

    private static async Task<double> Time<T>(Func<Task<T>> action)
    {
        await action();
        var runs = new double[5];
        for (var i = 0; i < runs.Length; i++)
        {
            var sw = Stopwatch.StartNew();
            await action();
            runs[i] = sw.Elapsed.TotalMilliseconds;
        }

        Array.Sort(runs);
        return runs[2];
    }
}
