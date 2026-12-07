using Zapline.Core.Models;
using Zapline.Core.Sources;

namespace Zapline.Core.Tests.Fixtures;

internal sealed class ListSink : ISyncSink
{
    public List<CategoryRecord> Categories { get; } = [];

    public List<ChannelRecord> Channels { get; } = [];

    /// <summary>Categories the source marked as fully received.</summary>
    public List<string> Loaded { get; } = [];

    public List<MovieRecord> Movies { get; } = [];

    public List<SeriesRecord> Series { get; } = [];

    public ValueTask AddMovieAsync(MovieRecord movie, CancellationToken ct)
    {
        lock (Movies)
        {
            Movies.Add(movie);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask AddSeriesAsync(SeriesRecord series, CancellationToken ct)
    {
        lock (Series)
        {
            Series.Add(series);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask MarkCategoryLoadedAsync(string key, CancellationToken ct)
    {
        lock (Loaded)
        {
            Loaded.Add(key);
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask AddCategoryAsync(CategoryRecord category, CancellationToken ct)
    {
        Categories.Add(category);
        return ValueTask.CompletedTask;
    }

    public ValueTask AddChannelAsync(ChannelRecord channel, CancellationToken ct)
    {
        Channels.Add(channel);
        return ValueTask.CompletedTask;
    }
}

internal sealed class NullSink : ISyncSink
{
    public int Channels { get; private set; }

    public ValueTask AddCategoryAsync(CategoryRecord category, CancellationToken ct) => ValueTask.CompletedTask;

    public ValueTask AddChannelAsync(ChannelRecord channel, CancellationToken ct)
    {
        Channels++;
        return ValueTask.CompletedTask;
    }
}
