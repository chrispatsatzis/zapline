using System.Security.Cryptography;
using Zapline.Core.Models;
using Zapline.Core.Sources;
using Zapline.Core.Sources.Xtream;

namespace Zapline.Core.Library;

/// <summary>A detail request that could not be answered; <see cref="Exception.Message"/> is fixed, user-facing text.</summary>
public sealed class DetailUnavailableException(string message, Exception? inner = null) : Exception(message, inner)
{
    public const string TryLater = "Details couldn't be loaded right now. They'll be tried again shortly.";
}

/// <summary>
/// Spec §4.3/§4.5 lazy details for one profile: at most one request in flight (a newer request cancels the older one),
/// back-off after HTTP 429/5xx (5 s doubling to 5 min), results written to the caches outside the swap. Debouncing
/// (300 ms after the selection settles) is the view model's job.
/// </summary>
public sealed class DetailService(LibraryRepository repo, Profile profile, Func<ProfileSecrets> secrets, HttpClient http, TimeProvider time)
    : IDetailFetcher, IDisposable
{
    private static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _lock = new();
    private CancellationTokenSource? _current;
    private DateTimeOffset _blockedUntil = DateTimeOffset.MinValue;
    private TimeSpan _backoff = FirstBackoff;
    private volatile bool _disposed;

    public bool HasDetailApi => profile.Kind == SourceKind.Xtream;

    public bool IsStale(MovieDetails details) => time.GetUtcNow() - details.FetchedAt >= profile.RefreshInterval;

    public bool IsStale(SeriesDetails details, SeriesInfo series) =>
        time.GetUtcNow() - details.FetchedAt >= profile.RefreshInterval
        || (series.LastModified is { } modified && modified != details.LastModified);

    public Task<MovieDetails> FetchMovieAsync(string key, CancellationToken ct) => RunAsync(async (client, token) =>
    {
        var info = await client.GetVodInfoAsync(key, token).ConfigureAwait(false);
        var details = new MovieDetails(key, info.Plot, info.Cast, info.Director, info.Genre, info.DurationSeconds, info.Backdrop,
            info.ReleaseDate, time.GetUtcNow());
        await repo.SaveMovieDetailsAsync(details, CancellationToken.None).ConfigureAwait(false);
        return details;
    }, ct);

    public Task<SeriesDetails> FetchSeriesAsync(SeriesInfo series, CancellationToken ct) => RunAsync(async (client, token) =>
    {
        var info = await client.GetSeriesInfoAsync(series.Key, token).ConfigureAwait(false);
        var episodes = info.Episodes.Select((e, i) => new EpisodeInfo(e.Id, series.Key, e.Season, e.Episode, e.Title, e.ContainerExtension,
            e.DurationSeconds, e.Plot, e.Image, i)).ToList();
        var details = new SeriesDetails(series.Key, info.Plot, info.Cast, info.Director, info.Genre, info.Backdrop,
            series.LastModified ?? info.LastModified, time.GetUtcNow(), episodes); // the value IsStale compares against (review M5)
        await repo.SaveSeriesDetailsAsync(details, CancellationToken.None).ConfigureAwait(false);
        return details;
    }, ct);

    /// <summary>Cancels the request in flight; later fetches throw <see cref="ObjectDisposedException"/>.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _current?.Cancel();
        }
    }

    private async Task<T> RunAsync<T>(Func<XtreamClient, CancellationToken, Task<T>> fetch, CancellationToken ct)
    {
        if (!HasDetailApi)
        {
            throw new InvalidOperationException("This source has no detail API.");
        }

        CancellationTokenSource mine;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _current?.Cancel(); // superseded (spec §4.3)
            mine = _current = CancellationTokenSource.CreateLinkedTokenSource(ct);
        }

        try
        {
            await _gate.WaitAsync(mine.Token).ConfigureAwait(false);
            try
            {
                if (time.GetUtcNow() < _blockedUntil)
                {
                    throw new DetailUnavailableException(DetailUnavailableException.TryLater);
                }

                ProfileSecrets s;
                try
                {
                    // DPAPI off the caller's thread: when the gate is free, this method runs synchronously on the UI thread up to here.
                    s = await Task.Run(secrets, mine.Token).ConfigureAwait(false);
                }
                catch (CryptographicException ex)
                {
                    throw new DetailUnavailableException(SyncResult.Describe(SyncErrorKind.CredentialsNeeded), ex);
                }

                if (string.IsNullOrEmpty(s.XtreamUsername) || string.IsNullOrEmpty(s.XtreamPassword) || string.IsNullOrEmpty(profile.XtreamServer))
                {
                    // Like StreamUrls: no request with empty credentials or no server (review M6).
                    throw new DetailUnavailableException(SyncResult.Describe(SyncErrorKind.CredentialsNeeded));
                }

                var client = new XtreamClient(http, profile.XtreamServer, s.XtreamUsername, s.XtreamPassword, profile.UserAgent, time: time);
                try
                {
                    var result = await fetch(client, mine.Token).ConfigureAwait(false);
                    _backoff = FirstBackoff;
                    return result;
                }
                catch (SourceException ex) when (ex.HttpStatus is 429 or >= 500)
                {
                    _blockedUntil = time.GetUtcNow() + _backoff;
                    _backoff = TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, MaxBackoff.Ticks));
                    throw new DetailUnavailableException(DetailUnavailableException.TryLater, ex);
                }
                catch (SourceException ex)
                {
                    throw new DetailUnavailableException(ex.Kind == SyncErrorKind.AuthFailed
                        ? SyncResult.Describe(SyncErrorKind.AuthFailed)
                        : DetailUnavailableException.TryLater, ex);
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_current, mine))
                {
                    _current = null;
                }
            }

            mine.Dispose();
        }
    }
}
