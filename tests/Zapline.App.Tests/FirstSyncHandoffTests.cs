using System.Globalization;
using System.Net;
using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Sync;

namespace Zapline.App.Tests;

/// <summary>A7: a slow first sync lets the wizard finish into Live while the rest of the channels keep loading.</summary>
public sealed class FirstSyncHandoffTests
{
    private static readonly LiveTimings NoDebounce = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1));

    private static HttpClient SlowProvider(int categories) => new(new FakeHttpHandler(async (r, ct) =>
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

            await Task.Delay(60, ct);
            var id = int.Parse(q.Split("category_id=")[1].Split('&')[0], CultureInfo.InvariantCulture);
            body = "[" + string.Join(",", Enumerable.Range(1, 3).Select(i =>
                $"{{\"num\":{id * 10 + i},\"name\":\"Chan {id}-{i}\",\"stream_id\":{id * 100 + i},\"category_id\":\"{id}\",\"stream_icon\":\"\"}}")) + "]";
        }
        else
        {
            body = XtreamResponses.GoodAuth;
        }

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
    }));

    private static (ProfileStore Store, SyncService Sync) Env(HttpClient http)
    {
        var root = Path.Combine(Path.GetTempPath(), "zapline-handoff-tests", Guid.NewGuid().ToString("N"));
        var paths = new Core.AppPaths(root, false);
        paths.EnsureCreated();
        var store = ProfileStore.Load(paths, new FakeProtector());
        var sync = new SyncService(store, paths, http, TimeProvider.System, new SyncServiceOptions(
            new CheckpointPolicy(1, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromMilliseconds(100), 3, TimeSpan.Zero, 0),
            null, new XtreamSyncOptions(1, TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(10), StreamWorkersAfter: TimeSpan.FromHours(1))));
        return (store, sync);
    }

    private static async Task Login(OnboardingViewModel vm)
    {
        (vm.ServerText, vm.Username, vm.Password) = ("h:8080", "alice", "s3cret");
        await vm.ConnectCommand.ExecuteAsync(null);
    }

    [AvaloniaFact]
    public async Task Wizard_FinishesEarly_WhileTheSyncKeepsRunning()
    {
        var http = SlowProvider(10);
        var (store, sync) = Env(http);
        var vm = new OnboardingViewModel(store, sync, http, TimeProvider.System);
        Profile? completed = null;
        vm.Completed += p => completed = p;
        await Login(vm);

        await vm.SaveAndSyncCommand.ExecuteAsync(null);

        Assert.NotNull(completed);
        Assert.Equal(OnboardingStep.Done, vm.Step);
        var handoff = Assert.IsType<SyncHandoff>(vm.Handoff);
        Assert.False(handoff.Task.IsCompleted); // 10 categories x 60 ms are still coming
        Assert.Equal(completed!.Id, store.Active?.Id); // active, so the next launch opens it
        var result = await handoff.Task;
        Assert.True(result.Success);
        Assert.Equal(30, result.Channels);
    }

    [AvaloniaFact]
    public async Task Shell_AdoptsTheRunningSync_ShowsABanner_AndEndsWithTheCompleteCatalog()
    {
        var http = SlowProvider(12);
        var (store, sync) = Env(http);
        var shell = new ShellViewModel(store, sync, new PlayerViewModel(new FakePlayer(), null), http, TimeProvider.System, NoDebounce);
        await shell.StartAsync();
        var vm = Assert.IsType<OnboardingViewModel>(shell.CurrentPage);
        await Login(vm);

        await vm.SaveAndSyncCommand.ExecuteAsync(null);
        await TestCatalog.Until(() => shell.CurrentPage is LiveViewModel);

        Assert.True(shell.IsSyncing);
        var texts = new List<string?>();
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.SyncText))
            {
                texts.Add(shell.SyncText);
            }
        };
        await TestCatalog.Until(() => !shell.IsSyncing);
        var live = Assert.IsType<LiveViewModel>(shell.CurrentPage);
        await TestCatalog.Until(() => live.Categories.SingleOrDefault(c => c.Key == CategoryItem.AllKey)?.Count == 36);

        Assert.Contains(texts, t => t is not null && t.StartsWith("Still loading", StringComparison.Ordinal) && t.Contains("categories", StringComparison.Ordinal));
        Assert.Null(shell.SyncText);
    }
}
