using Zapline.Core.Models;

namespace Zapline.Core.Library;

/// <summary>What the pages need from <see cref="DetailService"/> (a seam for tests).</summary>
public interface IDetailFetcher
{
    bool HasDetailApi { get; }

    bool IsStale(MovieDetails details);

    bool IsStale(SeriesDetails details, SeriesInfo series);

    Task<MovieDetails> FetchMovieAsync(string key, CancellationToken ct);

    Task<SeriesDetails> FetchSeriesAsync(SeriesInfo series, CancellationToken ct);
}
