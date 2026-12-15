using System.Globalization;
using System.Text;
using Avalonia.Threading;
using Zapline.Core;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Storage;
using Zapline.Core.Sync;

namespace Zapline.App.Tests;

/// <summary>A temp data root with an M3U-file profile synced through the real SyncService.</summary>
internal sealed class TestCatalog : IDisposable
{
    private TestCatalog(string root, AppPaths paths, ProfileStore store, FakeProtector protector, SyncService sync, Profile profile,
        CatalogRepository repo)
    {
        Root = root;
        Paths = paths;
        Store = store;
        Protector = protector;
        Sync = sync;
        Profile = profile;
        Repo = repo;
    }

    public string Root { get; }

    public AppPaths Paths { get; }

    public ProfileStore Store { get; }

    /// <summary>The store's protector: <see cref="FakeProtector.DenyNext"/> acts out a denied keychain prompt.</summary>
    public FakeProtector Protector { get; }

    public SyncService Sync { get; }

    public Profile Profile { get; }

    public CatalogRepository Repo { get; }

    public string PlaylistPath => Path.Combine(Root, "list.m3u");

    /// <summary>
    /// Channels "Channel 0".."Channel n-1", group "Group {i % groups}", URL http://h/live/u/p/{1000+i}.ts,
    /// numbers = position + 1.
    /// </summary>
    public static async Task<TestCatalog> CreateAsync(int channels = 30, int groups = 3, bool sync = true, HttpClient? http = null,
        Func<int, string>? logo = null, TimeProvider? time = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "zapline-app-tests", Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root, false);
        paths.EnsureCreated();
        await File.WriteAllTextAsync(Path.Combine(root, "list.m3u"), Playlist(channels, groups, logo));
        var protector = new FakeProtector();
        var store = ProfileStore.Load(paths, protector);
        var profile = new Profile("p1", "Test TV", SourceKind.M3uFile, Path.Combine(root, "list.m3u"), null,
            Profile.DefaultUserAgent, LiveFormat.Ts, 24);
        store.Add(profile, ProfileSecrets.None);
        var service = new SyncService(store, paths, http ?? TestHttp.Client(), time ?? TimeProvider.System);
        if (sync)
        {
            var result = await service.SyncAsync(profile, null, default);
            Assert.True(result.Success, result.Message);
        }

        return new TestCatalog(root, paths, store, protector, service, profile, await service.OpenRepositoryAsync(profile));
    }

    /// <summary>A second M3U-file profile on the same playlist (its own database; not synced yet).</summary>
    public Profile AddSecondProfile()
    {
        var p = Profile with { Id = ProfileStore.NewId(), Name = "Second" };
        Store.Add(p, ProfileSecrets.None);
        return p;
    }

    public static string Playlist(int channels, int groups, Func<int, string>? logo = null)
    {
        var sb = new StringBuilder("#EXTM3U\n");
        for (var i = 0; i < channels; i++)
        {
            sb.Append(CultureInfo.InvariantCulture, $"#EXTINF:-1 tvg-logo=\"{(logo is null ? $"http://logo/{i}.png" : logo(i))}\" group-title=\"Group {i % groups}\",Channel {i}\n");
            sb.Append(CultureInfo.InvariantCulture, $"http://h/live/u/p/{1000 + i}.ts\n");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Pumps the dispatcher until <paramref name="condition"/> holds (async continuations run on it). The condition is
    /// observable state, so this is not a sleep: the deadline is only a failure guard, far beyond any real run time.
    /// </summary>
    public static async Task Until(Func<bool> condition, int failAfterMs = 30_000)
    {
        var deadline = Environment.TickCount64 + failAfterMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                Assert.Fail("condition not met");
            }

            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }
    }

    /// <summary>
    /// For "nothing else happens" assertions: lets already-started background work (repository reads, posted
    /// continuations) run to completion by making several round trips through the thread pool and the dispatcher.
    /// </summary>
    public static async Task SettleAsync(int rounds = 8)
    {
        for (var i = 0; i < rounds; i++)
        {
            await Task.Run(() => { });
            await Task.Yield();
            Dispatcher.UIThread.RunJobs();
        }
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
