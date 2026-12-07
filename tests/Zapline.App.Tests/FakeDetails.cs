using Zapline.Core.Library;
using Zapline.Core.Models;

namespace Zapline.App.Tests;

internal sealed class FakeDetails(bool hasApi = true) : IDetailFetcher
{
    /// <summary>TestLibrary sets its TestClock here, so staleness and fetched times follow the test's clock.</summary>
    public TimeProvider Time { get; set; } = TimeProvider.System;

    public List<string> MovieRequests { get; } = [];

    public List<string> SeriesRequests { get; } = [];

    public Func<string, MovieDetails>? Movie { get; set; }

    public Func<SeriesInfo, SeriesDetails>? Series { get; set; }

    public Exception? Fail { get; set; }

    public bool HasDetailApi => hasApi;

    public bool IsStale(MovieDetails details) => Time.GetUtcNow() - details.FetchedAt > TimeSpan.FromHours(24);

    public bool IsStale(SeriesDetails details, SeriesInfo series) =>
        Time.GetUtcNow() - details.FetchedAt > TimeSpan.FromHours(24) || series.LastModified != details.LastModified;

    public async Task<MovieDetails> FetchMovieAsync(string key, CancellationToken ct)
    {
        MovieRequests.Add(key);
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        return Fail is { } ex ? throw ex
            : Movie?.Invoke(key) ?? new MovieDetails(key, "Plot of " + key, "Ann Actor, Bob Actor", "Dee Rector", "Drama", 6000,
                "http://img.test/b/" + key + ".jpg", "2001-02-03", Time.GetUtcNow());
    }

    public async Task<SeriesDetails> FetchSeriesAsync(SeriesInfo series, CancellationToken ct)
    {
        SeriesRequests.Add(series.Key);
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        return Fail is { } ex ? throw ex
            : Series?.Invoke(series) ?? new SeriesDetails(series.Key, "Plot", null, null, null, null, series.LastModified, Time.GetUtcNow(),
                Enumerable.Range(1, 3).Select(e => new EpisodeInfo($"{series.Key}-1-{e}", series.Key, 1, e, $"Episode {e}", "mp4", 2400, null, null, e))
                    .ToList());
    }
}
