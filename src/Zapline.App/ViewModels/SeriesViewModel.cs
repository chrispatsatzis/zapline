using CommunityToolkit.Mvvm.ComponentModel;
using Zapline.Core.Library;
using Zapline.Core.Models;
using Zapline.Core.Sources;

namespace Zapline.App.ViewModels;

/// <summary>Spec §6.6 Series page.</summary>
public sealed partial class SeriesViewModel(LibraryRepository repo, IDetailFetcher? details, Func<string, string, double?, Task> playEpisode,
    TimeProvider time) : LibraryPageViewModel(ItemKind.Series, repo, time)
{
    public const string EpisodesTryLater = "Episodes couldn't be loaded right now. They'll be tried again shortly.";

    protected override string AllName => "All series";

    protected override string Noun => "series";

    [ObservableProperty]
    public partial SeriesDetailViewModel? Detail { get; private set; }

    protected override async Task LoadDetailAsync(LibraryItem? item, CancellationToken ct)
    {
        if (item is not { IsLoaded: true })
        {
            if (!ct.IsCancellationRequested)
            {
                Detail = null;
            }

            return;
        }

        var info = await Repo.GetSeriesAsync(item.Key, ct);
        if (ct.IsCancellationRequested)
        {
            return; // same rule as Movies (review I7)
        }

        if (info is null)
        {
            Detail = null;
            return;
        }

        var detail = new SeriesDetailViewModel(info, this) { IsFavorite = item.IsFavorite };
        Detail = detail;
        await LoadEpisodesAsync(detail, force: false, ct);
    }

    /// <summary>Re-reads the shown series' progress (after the player closes) or refetches it (<paramref name="force"/>).</summary>
    public async Task RefreshDetailAsync(bool force = false)
    {
        if (Detail is { } detail)
        {
            await LoadEpisodesAsync(detail, force, CancellationToken.None);
        }
    }

    private async Task LoadEpisodesAsync(SeriesDetailViewModel detail, bool force, CancellationToken ct)
    {
        var cached = await Repo.GetSeriesDetailsAsync(detail.Key, ct);
        var progress = await Repo.GetEpisodeProgressAsync(detail.Key, ct);
        if (ct.IsCancellationRequested || Detail != detail)
        {
            return;
        }

        if (cached is not null)
        {
            detail.Apply(cached, progress);
        }

        if (details is not { HasDetailApi: true } || (!force && cached is not null && !details.IsStale(cached, detail.Info)))
        {
            return;
        }

        if (!force)
        {
            await SettleAsync(ct);
        }

        detail.IsLoadingEpisodes = true;
        try
        {
            var fresh = await details.FetchSeriesAsync(detail.Info, ct);
            progress = await Repo.GetEpisodeProgressAsync(detail.Key, ct);
            if (!ct.IsCancellationRequested && Detail == detail)
            {
                detail.Apply(fresh, progress);
                detail.Error = null;
            }
        }
        catch (DetailUnavailableException ex)
        {
            // Stale episodes are still worth showing; without any, the generic "try later" text names episodes.
            detail.Error = cached is null ? ex.Message == DetailUnavailableException.TryLater ? EpisodesTryLater : ex.Message : null;
        }
        catch (SourceException ex)
        {
            detail.Error = cached is null ? ex.Message : null;
        }
        finally
        {
            detail.IsLoadingEpisodes = false;
        }
    }

    internal Task PlayEpisodeAsync(SeriesDetailViewModel detail, EpisodeItem episode, double? start) =>
        playEpisode(detail.Key, episode.Key, start is > 0 ? start : null);

    internal async Task ToggleFavoriteAsync(SeriesDetailViewModel detail)
    {
        var on = !detail.IsFavorite;
        await Repo.SetFavoriteAsync(ItemKind.Series, detail.Key, on, CancellationToken.None);
        detail.IsFavorite = on;
        if (LoadedRow(detail.Key) is { } row)
        {
            row.IsFavorite = on;
        }
    }

    internal async Task ToggleEpisodeWatchedAsync(SeriesDetailViewModel detail, EpisodeItem episode)
    {
        await Repo.MarkWatchedAsync(ItemKind.Episode, episode.Key, detail.Key, !episode.IsWatched, CancellationToken.None);
        detail.ApplyProgress(await Repo.GetEpisodeProgressAsync(detail.Key, CancellationToken.None), detail.SelectedSeason?.Number);
    }

    internal async Task ToggleSeasonWatchedAsync(SeriesDetailViewModel detail)
    {
        if (detail.SelectedSeason is not { } season)
        {
            return;
        }

        var on = !season.Episodes.All(e => e.IsWatched);
        await Repo.MarkWatchedManyAsync(ItemKind.Episode, season.Episodes.Select(e => e.Key).ToList(), detail.Key, on, CancellationToken.None);
        detail.ApplyProgress(await Repo.GetEpisodeProgressAsync(detail.Key, CancellationToken.None), null);
    }
}
