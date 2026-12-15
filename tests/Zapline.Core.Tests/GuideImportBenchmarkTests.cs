using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Storage;
using Zapline.Core.Sync;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

/// <summary>Spec §8: a big guide imports in bounded time and memory, and user writes stay responsive meanwhile. Slow: ZAPLINE_SLOW=1 only.</summary>
[Collection("Benchmarks")]
[Trait("Category", "Timing")]
public sealed class GuideImportBenchmarkTests
{
    [Fact]
    public async Task EightDays_ThreeThousandChannels_ImportsInBoundedTimeAndMemory()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("ZAPLINE_SLOW") == "1", "set ZAPLINE_SLOW=1 to run the big guide import");
        using var dir = new TempDir();
        var now = DateTimeOffset.UtcNow;
        var start = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).AddDays(-1);
        var guide = dir.File("big.xml.gz");
        await using (var file = File.Create(guide))
        await using (var gz = new GZipStream(file, CompressionLevel.Fastest))
        await using (var w = new StreamWriter(gz, new UTF8Encoding(false)))
        {
            await w.WriteAsync(XmltvFixture.Header);
            for (var c = 0; c < 3000; c++)
            {
                await w.WriteAsync(XmltvFixture.Channel($"ch{c}", $"Channel {c}"));
            }

            for (var c = 0; c < 3000; c++)
            {
                for (var h = 0; h < 192; h++)
                {
                    var t = start.AddHours(h);
                    await w.WriteAsync(XmltvFixture.Programme($"ch{c}", XmltvFixture.Stamp(t), XmltvFixture.Stamp(t.AddHours(1)),
                        $"Show {c}-{h}", "A description long enough to look like a real one, with a sentence or two of text."));
                }
            }

            await w.WriteAsync(XmltvFixture.Footer);
        }

        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        var store = ProfileStore.Load(paths, new FakeProtector());
        var playlist = M3uFixture.WriteFile(dir, "#EXTM3U\n" + string.Concat(Enumerable.Range(0, 3000)
            .Select(i => $"#EXTINF:-1 tvg-id=\"ch{i}\",Channel {i}\nhttp://h/live/u/p/{i}.ts\n")));
        var profile = new Profile("p1", "Big", SourceKind.M3uFile, playlist, null, Profile.DefaultUserAgent, LiveFormat.Ts, 24);
        store.Add(profile, new ProfileSecrets(null, null, null, XmltvUrl: guide));
        var service = new SyncService(store, paths, new HttpClient(), TimeProvider.System);
        Assert.True((await service.SyncAsync(profile, null, default)).Success);

        long peak = 0;
        using var sampling = new CancellationTokenSource();
        var sampler = Task.Run(async () =>
        {
            while (!sampling.IsCancellationRequested)
            {
                peak = Math.Max(peak, GC.GetTotalMemory(false));
                await Task.Delay(50);
            }
        });
        var repo = await service.OpenRepositoryAsync(profile);
        var key = (await repo.GetPageAsync(ChannelQuery.All, 0, 1, default))[0].Key;
        var sw = Stopwatch.StartNew();
        var import = service.RefreshGuideAsync(profile, null, default);

        // Review I5: a user write (a favorite) during the import never waits long behind the guide's writes.
        long worstFavorite = 0;
        var favorites = 0;
        while (!import.IsCompleted)
        {
            var fav = Stopwatch.StartNew();
            await repo.SetFavoriteAsync(key, favorites % 2 == 0, default);
            worstFavorite = Math.Max(worstFavorite, fav.ElapsedMilliseconds);
            favorites++;
            await Task.WhenAny(import, Task.Delay(250));
        }

        var result = await import;
        sw.Stop();
        await sampling.CancelAsync();
        await sampler;

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"import: {sw.ElapsedMilliseconds} ms, {result.Programmes:N0} programmes kept, {result.MatchedChannels} matched, managed peak {peak / 1_048_576} MB, file {new FileInfo(guide).Length / 1_048_576} MB; favorite writes during it: {favorites}, worst {worstFavorite} ms");
        Assert.True(result.Success, result.Message);
        Assert.True(worstFavorite < 500, $"a favorite write waited {worstFavorite} ms");
        Assert.Equal(3000, result.MatchedChannels);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60), $"{sw.ElapsedMilliseconds} ms");
        Assert.True(peak < 300L * 1_048_576, $"peak {peak / 1_048_576} MB");
    }
}
