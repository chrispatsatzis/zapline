using CommunityToolkit.Mvvm.ComponentModel;
using Zapline.Core.Library;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Sources;

namespace Zapline.App.ViewModels;

/// <summary>Spec §6.5 Movies page.</summary>
public sealed partial class MoviesViewModel(LibraryRepository repo, IDetailFetcher? details, Profile profile, Func<ProfileSecrets> secrets,
    Func<VodItem, Task> play, Action<string> showMessage, TimeProvider time) : LibraryPageViewModel(ItemKind.Movie, repo, time)
{
    protected override string AllName => "All movies";

    protected override string Noun => "movies";

    [ObservableProperty]
    public partial MovieDetailViewModel? Detail { get; private set; }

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

        var info = await Repo.GetMovieAsync(item.Key, ct);
        if (ct.IsCancellationRequested)
        {
            return; // a newer selection owns the pane: a cancelled (older) load never clears it (review I7)
        }

        if (info is null)
        {
            Detail = null;
            return;
        }

        var detail = new MovieDetailViewModel(info, this)
        {
            IsFavorite = item.IsFavorite,
            IsWatched = item.IsWatched,
            Resume = await Repo.GetResumeAsync(ItemKind.Movie, info.Key, ct),
            Details = await Repo.GetMovieDetailsAsync(info.Key, ct),
        };
        if (ct.IsCancellationRequested)
        {
            return;
        }

        Detail = detail;
        if (details is not { HasDetailApi: true } || (detail.Details is { } cached && !details.IsStale(cached)))
        {
            return;
        }

        await SettleAsync(ct); // 300 ms after the selection settles; a newer selection cancels this one
        detail.IsLoadingDetails = true;
        try
        {
            var fresh = await details.FetchMovieAsync(info.Key, ct);
            if (!ct.IsCancellationRequested)
            {
                detail.Details = fresh;
                detail.Error = null;
            }
        }
        catch (DetailUnavailableException ex)
        {
            detail.Error = detail.Details is null ? ex.Message : null; // stale details are still worth showing
        }
        catch (SourceException ex)
        {
            detail.Error = ex.Message;
        }
        finally
        {
            detail.IsLoadingDetails = false;
        }
    }

    internal async Task PlayAsync(MovieDetailViewModel detail, double? start)
    {
        StreamTarget target;
        try
        {
            var s = await Task.Run(secrets); // DPAPI off the UI thread (review I6)
            target = StreamUrls.ForMovie(profile, s, detail.Info);
        }
        catch (SourceException ex)
        {
            showMessage(ex.Message);
            return;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            showMessage(SyncResult.Describe(SyncErrorKind.CredentialsNeeded));
            return;
        }

        await play(new VodItem(ItemKind.Movie, detail.Key, null, detail.Title, LibraryItem.SubtitleFor(detail.Info.Year, detail.Info.Rating),
            detail.Poster, target, start is > 0 ? start : null));
    }

    internal async Task ToggleFavoriteAsync(MovieDetailViewModel detail)
    {
        var on = !detail.IsFavorite;
        await Repo.SetFavoriteAsync(ItemKind.Movie, detail.Key, on, CancellationToken.None);
        detail.IsFavorite = on;
        if (LoadedRow(detail.Key) is { } row)
        {
            row.IsFavorite = on;
        }
    }

    internal async Task ToggleWatchedAsync(MovieDetailViewModel detail)
    {
        var on = !detail.IsWatched;
        await Repo.MarkWatchedAsync(ItemKind.Movie, detail.Key, null, on, CancellationToken.None);
        detail.IsWatched = on;
        detail.Resume = on ? null : detail.Resume;
        if (LoadedRow(detail.Key) is { } row)
        {
            row.IsWatched = on;
            row.Progress = on ? null : row.Progress;
        }
    }
}
