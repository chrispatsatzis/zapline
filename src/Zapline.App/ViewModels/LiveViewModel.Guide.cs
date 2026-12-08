using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Zapline.Core.Epg;
using Zapline.Core.Models;

namespace Zapline.App.ViewModels;

/// <summary>Spec §6.3 guide parts of Live: the row's now-programme, the detail pane's now/next and today's schedule.</summary>
public sealed partial class LiveViewModel
{
    public const string NoProgrammeText = "No programme information";
    public const string NoGuideDataText = "No TV guide data for this channel.";

    private readonly EpgRepository? _epg;
    private bool? _hasGuide;
    private CancellationTokenSource? _guideTickCts;
    private int _detailGuideGeneration;

    public ObservableCollection<ScheduleItem> Schedule { get; } = [];

    /// <summary>Detail pane line "Guide channel: … (automatic|chosen)"; null without a guide (Task 12).</summary>
    [ObservableProperty]
    public partial string? GuideMatchText { get; private set; }

    [ObservableProperty]
    public partial GuideMatchViewModel? GuideMatch { get; private set; }

    /// <summary>Set by the shell: runs a guide update when a chosen guide channel has no programmes kept (D9).</summary>
    internal Func<Task>? RequestGuideUpdate { get; set; }

    /// <summary>Asks the view to bring the schedule's current programme into view.</summary>
    public event Action<int>? ScheduleNowIndexChanged;

    [ObservableProperty]
    public partial bool HasDetailNow { get; set; }

    [ObservableProperty]
    public partial string DetailNowTitle { get; set; } = NoProgrammeText;

    [ObservableProperty]
    public partial string? DetailNowTimes { get; set; } = NoGuideDataText;

    [ObservableProperty]
    public partial string? DetailNowDescription { get; set; }

    [ObservableProperty]
    public partial double DetailNowProgress { get; set; }

    [ObservableProperty]
    public partial bool HasDetailNext { get; set; }

    [ObservableProperty]
    public partial string DetailNextTitle { get; set; } = "";

    [ObservableProperty]
    public partial string? DetailNextTimes { get; set; }

    [ObservableProperty]
    public partial bool HasSchedule { get; set; }

    /// <summary>The minute tick is armed (only while the profile has guide data).</summary>
    internal bool IsGuideTicking => _guideTickCts is { IsCancellationRequested: false };

    /// <summary>The guide was replaced, or its offset changed: re-read rows and detail, and arm the tick if data appeared.</summary>
    public async Task GuideChangedAsync()
    {
        if (_disposed || _epg is null)
        {
            return;
        }

        _hasGuide = null;
        if (Channels is { } list)
        {
            foreach (var item in list.LoadedItems)
            {
                item.SetNow(null, _time.GetUtcNow()); // forces a re-read of every loaded row
            }

            await list.RefreshNowAsync();
        }

        if (Detail is { } detail)
        {
            await RefreshGuideMatchAsync(detail.Key);
            await LoadDetailGuideAsync(detail.Key);
        }

        await ArmGuideTickAsync();
    }

    /// <summary>Opens the "Choose guide channel" panel for the detail pane's channel (Task 12, D9).</summary>
    public GuideMatchViewModel OpenGuideMatch()
    {
        GuideMatch?.Dispose();
        var detail = Detail!;
        return GuideMatch = NewGuideMatch(detail.Key, detail.Name);
    }

    /// <summary>A panel for any channel (the Guide's row menu uses it too); after a pick the rows and the detail re-read.</summary>
    internal GuideMatchViewModel NewGuideMatch(string key, string name, Func<Task>? alsoChanged = null) =>
        new(key, name, new EpgOverrides(_repo.Database, _epg), _time, async needsUpdate =>
        {
            GuideMatch = null;
            await GuideChangedAsync();     // the match line, now/next, today's schedule and every loaded row's now title
            if (alsoChanged is not null)
            {
                await alsoChanged();
            }

            if (needsUpdate && !_disposed && RequestGuideUpdate is { } update)
            {
                await update();
            }
        });

    private async Task RefreshGuideMatchAsync(string key)
    {
        try
        {
            if (_epg is null || !await _epg.HasProgrammesAsync(CancellationToken.None))
            {
                GuideMatchText = null;
                return;
            }

            var match = await new EpgOverrides(_repo.Database, _epg).GetAsync(key, CancellationToken.None);
            if (!_disposed && Detail?.Key == key)
            {
                GuideMatchText = GuideMatchViewModel.GuideMatchText(match);
            }
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            // the guide is being swapped: the next swap retries
        }
    }

    private Task<IReadOnlyDictionary<string, ProgrammeInfo>> FetchNowAsync(IReadOnlyCollection<string> keys, CancellationToken ct) =>
        _epg!.GetNowAsync(keys, _time.GetUtcNow(), ct);

    private async Task ArmGuideTickAsync()
    {
        if (_disposed || _epg is null)
        {
            return;
        }

        try
        {
            _hasGuide ??= await _epg.HasProgrammesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return;
        }

        if (_disposed || _hasGuide != true)
        {
            _guideTickCts?.Cancel();
            _guideTickCts = null;
            return;
        }

        if (IsGuideTicking)
        {
            return;
        }

        var cts = _guideTickCts = new CancellationTokenSource();
        Forget(GuideTickAsync(cts.Token));
    }

    /// <summary>On every minute boundary of the injected clock: progress, roll-over, detail.</summary>
    private async Task GuideTickAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var now = _time.GetUtcNow();
                await Task.Delay(TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(now.UtcTicks % TimeSpan.TicksPerMinute), _time, ct);
                if (_disposed)
                {
                    return;
                }

                if (Channels is { } list)
                {
                    await list.RefreshNowAsync();
                }

                if (Detail is { } detail)
                {
                    await LoadDetailGuideAsync(detail.Key);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // disposed, or the guide went away
        }
    }

    private async Task LoadDetailGuideAsync(string key)
    {
        var generation = ++_detailGuideGeneration;
        var now = _time.GetUtcNow();
        if (_epg is null)
        {
            ApplyDetailGuide(NowNext.None, [], now);
            return;
        }

        // The day's own offsets, not the offset of "now": a day with a clock change is 23 or 25 hours long.
        var zone = _time.LocalTimeZone;
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var dayStart = new DateTimeOffset(today, zone.GetUtcOffset(today));
        var dayEnd = new DateTimeOffset(today.AddDays(1), zone.GetUtcOffset(today.AddDays(1)));
        try
        {
            var nowNext = _epg.GetNowNextAsync(key, now, CancellationToken.None);
            var schedule = _epg.GetScheduleAsync(key, dayStart, dayEnd, CancellationToken.None);
            await Task.WhenAll(nowNext, schedule);
            if (!_disposed && generation == _detailGuideGeneration && Detail?.Key == key)
            {
                ApplyDetailGuide(nowNext.Result, schedule.Result, now);
            }
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            // the guide is being swapped: the next tick or swap retries
        }
    }

    private void ApplyDetailGuide(NowNext nowNext, IReadOnlyList<ProgrammeInfo> schedule, DateTimeOffset now)
    {
        var zone = _time.LocalTimeZone;
        if (nowNext.Now is { } on)
        {
            DetailNowTitle = on.Title;
            DetailNowTimes = $"{GuideText.Range(on, zone)} · {GuideText.Left(on, now)}";
            DetailNowDescription = on.Description;
            DetailNowProgress = on.Progress(now);
            HasDetailNow = true;
        }
        else
        {
            DetailNowTitle = NoProgrammeText;
            DetailNowTimes = nowNext.Next is null && schedule.Count == 0 ? NoGuideDataText : null;
            DetailNowDescription = null;
            DetailNowProgress = 0;
            HasDetailNow = false;
        }

        HasDetailNext = nowNext.Next is not null;
        DetailNextTitle = nowNext.Next?.Title ?? "";
        DetailNextTimes = nowNext.Next is { } next ? GuideText.Range(next, zone) : null;

        // Same programmes as shown: update the flags in place (no flicker, the scroll position stays).
        var same = Schedule.Count == schedule.Count && Schedule.Select(s => s.Programme.Start).SequenceEqual(schedule.Select(p => p.Start));
        if (!same)
        {
            Schedule.Clear();
            foreach (var p in schedule)
            {
                Schedule.Add(new ScheduleItem(p, zone));
            }
        }

        var nowIndex = -1;
        for (var i = 0; i < Schedule.Count; i++)
        {
            Schedule[i].Update(now);
            if (Schedule[i].IsNow)
            {
                nowIndex = i;
            }
        }

        HasSchedule = Schedule.Count > 0;
        if (!same && nowIndex >= 0)
        {
            ScheduleNowIndexChanged?.Invoke(nowIndex);
        }
    }

    /// <summary>Search's "Show all": the All channels category with the filter set to <paramref name="text"/> (no debounce).</summary>
    public async Task ShowAllWithFilterAsync(string text)
    {
        if (_disposed)
        {
            return;
        }

        _suppressCategoryReload = true;
        try
        {
            FilterText = text;
            SelectedCategory = Categories.FirstOrDefault(c => c.Key == CategoryItem.AllKey) ?? SelectedCategory;
        }
        finally
        {
            _suppressCategoryReload = false;
        }

        try
        {
            await ReloadListAsync(null, debounce: false);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            // the catalog is being swapped or closed
        }
    }

    /// <summary>
    /// Guide hand-off (spec §6.4): play <paramref name="channelKey"/> with <paramref name="categoryKey"/> (else All
    /// channels) as the zapping list, select its row, and go fullscreen when asked.
    /// </summary>
    /// <returns>False when the channel is no longer in the catalog (a sync removed it).</returns>
    public async Task<bool> PlayFromGuideAsync(string? categoryKey, string channelKey, bool fullscreen)
    {
        if (_disposed)
        {
            return true;
        }

        var generation = NewPlayIntent();
        try
        {
            var info = await _repo.GetChannelAsync(channelKey, CancellationToken.None);
            if (info is null)
            {
                return false;
            }

            if (!IsCurrent(generation))
            {
                return true;
            }

            var target = Categories.FirstOrDefault(c => c.Key == categoryKey) ?? Categories.FirstOrDefault(c => c.Key == CategoryItem.AllKey);
            if (target is not null && (SelectedCategory?.Key != target.Key || FilterText.Length > 0))
            {
                _suppressCategoryReload = true;
                try
                {
                    FilterText = "";
                    SelectedCategory = target;
                }
                finally
                {
                    _suppressCategoryReload = false;
                }

                await ReloadListAsync(null, debounce: false);
            }

            if (!IsCurrent(generation))
            {
                return true;
            }

            await StartWithCategoryLaunchAsync(info, generation);
            if (fullscreen && IsCurrent(generation))
            {
                Player.IsFullscreen = true;
            }
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            // the catalog is being swapped or closed
        }

        return true;
    }
}
