using Zapline.Core.Models;

namespace Zapline.Core.Sources;

/// <summary>Receives a source's catalog item by item; the implementation batches (spec §3.3, §4.5).</summary>
public interface ISyncSink
{
    ValueTask AddCategoryAsync(CategoryRecord category, CancellationToken ct);

    ValueTask AddChannelAsync(ChannelRecord channel, CancellationToken ct);

    /// <summary>A category announced with <c>Loaded: false</c> has now received all of its channels.</summary>
    ValueTask MarkCategoryLoadedAsync(string key, CancellationToken ct) => ValueTask.CompletedTask;

    /// <summary>The source has listed every category it is going to (the clock for the first partial catalog starts here).</summary>
    ValueTask CategoriesCompleteAsync(CancellationToken ct) => ValueTask.CompletedTask;

    /// <summary>A movie (library phase, or an M3U playlist's /movie/ and /series/ entries).</summary>
    ValueTask AddMovieAsync(MovieRecord movie, CancellationToken ct) =>
        throw new NotSupportedException("This sink takes no movies.");

    /// <summary>A series (Xtream library phase).</summary>
    ValueTask AddSeriesAsync(SeriesRecord series, CancellationToken ct) =>
        throw new NotSupportedException("This sink takes no series.");
}
