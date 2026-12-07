using System.Globalization;
using System.Net;
using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Sync;

namespace Zapline.App.Tests;

/// <summary>Review C1/I2 in the shell: what the user is told when a sync could not load everything, and what an abandoned first sync leaves behind.</summary>
public sealed class IncompleteSyncTests
{
    private static readonly LiveTimings NoDebounce = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1));

    /// <summary>A panel with N categories of 3 channels each; <paramref name="delay"/> per category, <paramref name="failing"/> ones answer 503.</summary>
    private static HttpClient Provider(int categories, TimeSpan delay, Func<int, bool>? failing = null) => new(new FakeHttpHandler(async (r, ct) =>
    {
        var q = r.RequestUri!.Query;
        string body;
        if (q.Contains("action=get_live_categories", StringComparison.Ordinal))
        {
            body = "[" + string.Join(",", Enumerable.Range(1, categories).Select(i => $"{{\"category_id\":\"{i}\",\"category_name\":\"Cat {i}\"}}")) + "]";
        }
        else if (q.Contains("action=get_live_streams", StringComparison.Ordinal))
        {
            if (!q.Contains("category_id=", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, ct);
            }

            var id = int.Parse(q.Split("category_id=")[1].Split('&')[0], CultureInfo.InvariantCulture);
            if (failing?.Invoke(id) == true)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            body = "[" + string.Join(",", Enumerable.Range(1, 3).Select(i =>
                $"{{\"num\":{id * 10 + i},\"name\":\"Chan {id}-{i}\",\"stream_id\":{id * 100 + i},\"category_id\":\"{id}\",\"stream_icon\":\"\"}}")) + "]";
        }
        else if (r.RequestUri.AbsolutePath == "/get.php")
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
        else
        {
            body = XtreamResponses.GoodAuth;
        }

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
    }));

    private static (ProfileStore Store, SyncService Sync, Profile Profile) Env(HttpClient http)
    {
        var root = Path.Combine(Path.GetTempPath(), "zapline-incomplete-tests", Guid.NewGuid().ToString("N"));
        var paths = new Core.AppPaths(root, false);
        paths.EnsureCreated();
        var store = ProfileStore.Load(paths, new FakeProtector());
        var sync = new SyncService(store, paths, http, TimeProvider.System, new SyncServiceOptions(
            new CheckpointPolicy(1, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromMilliseconds(100), 3, TimeSpan.Zero, 0),
            null, new XtreamSyncOptions(1, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(10), RetryPassPause: TimeSpan.FromMilliseconds(5), StreamWorkersAfter: TimeSpan.FromHours(1))));
        var profile = new Profile("px", "Xt", SourceKind.Xtream, null, "http://h:8080", "UA/1", LiveFormat.Ts, 24);
        store.Add(profile, new ProfileSecrets(null, "alice", "s3cret"));
        return (store, sync, profile);
    }

    private static ShellViewModel Shell(ProfileStore store, SyncService sync, HttpClient http) =>
        new(store, sync, new PlayerViewModel(new FakePlayer(), null), http, TimeProvider.System, NoDebounce);

    [AvaloniaFact]
    public async Task FirstSync_ThatCouldNotLoadACategory_ShowsARetryableError_NotASuccess()
    {
        var http = Provider(6, TimeSpan.Zero, id => id == 3);
        var (store, sync, _) = Env(http);
        var shell = Shell(store, sync, http);

        await shell.StartAsync();
        await TestCatalog.Until(() => shell.BannerText is not null && !shell.IsSyncing);

        Assert.Equal("Loaded 15 channels · 1 category couldn't be loaded", shell.BannerText);
        Assert.True(shell.BannerIsError); // so the banner offers Retry (and stays until dismissed)
        Assert.True(shell.RefreshCommand.CanExecute(null));
        var live = Assert.IsType<LiveViewModel>(shell.CurrentPage);
        await TestCatalog.Until(() => live.Categories.SingleOrDefault(c => c.Key == CategoryItem.AllKey)?.Count == 15);
        Assert.True(live.Categories.Single(c => c.Key == "3").IsPending); // "…", not "0"
        // The final swap reloads the category list in the background: select the item that is current at each look.
        await TestCatalog.Until(() =>
        {
            var item = live.Categories.Single(c => c.Key == "3");
            if (!ReferenceEquals(live.SelectedCategory, item))
            {
                live.SelectedCategory = item;
            }

            return live.IsListEmpty && !live.IsListLoading && ReferenceEquals(live.SelectedCategory, item);
        });
        Assert.Equal("Not loaded yet", live.EmptyTitle); // no sync is running: it must not promise channels that are not coming
    }

    [AvaloniaFact]
    public async Task Refresh_ThatCouldNotLoadACategory_KeepsItsChannels_AndSaysSo()
    {
        var down = new HashSet<int>();
        var http = Provider(6, TimeSpan.Zero, down.Contains);
        var (store, sync, profile) = Env(http);
        Assert.True((await sync.SyncAsync(profile, null, default)).Success);
        var shell = Shell(store, sync, http);
        await shell.StartAsync();
        down.Add(3);

        await shell.RefreshCommand.ExecuteAsync(null);

        Assert.Equal("Updated · 18 channels · 1 category kept from last time", shell.BannerText);
        Assert.False(shell.BannerIsError);
        var live = Assert.IsType<LiveViewModel>(shell.CurrentPage);
        await TestCatalog.Until(() => live.Categories.SingleOrDefault(c => c.Key == "3")?.Count == 3);
        Assert.False(live.Categories.Single(c => c.Key == "3").IsPending);
    }

    [AvaloniaFact]
    public async Task CancelledFirstSync_StopsPromisingThatPendingCategoriesAreLoading()
    {
        var http = Provider(40, TimeSpan.FromMilliseconds(40));
        var (store, sync, _) = Env(http);
        var shell = Shell(store, sync, http);
        await shell.StartAsync();
        var live = Assert.IsType<LiveViewModel>(shell.CurrentPage);

        // A partial catalog is up: the first categories are in, the last one is not.
        await TestCatalog.Until(() => live.Categories.SingleOrDefault(c => c.Key == "1") is { IsPending: false, Count: 3 }
                                      && live.Categories.SingleOrDefault(c => c.Key == "40") is { IsPending: true });
        Assert.True(shell.IsSyncing);
        Assert.True(live.IsSyncing);
        await TestCatalog.Until(() =>
        {
            live.SelectedCategory = live.Categories.Single(c => c.Key == "40");
            return live.IsListEmpty && !live.IsListLoading && live.EmptyTitle.Length > 0;
        });
        Assert.Equal("Still loading this category", live.EmptyTitle);

        shell.CancelSyncCommand.Execute(null);
        await TestCatalog.Until(() => !shell.IsSyncing);

        Assert.False(live.IsSyncing);
        Assert.Equal("Not loaded yet", live.EmptyTitle);
        Assert.Equal("Press Refresh to load this category.", live.EmptyMessage);
        Assert.True(shell.RefreshCommand.CanExecute(null)); // and Refresh is there to press
    }
}
