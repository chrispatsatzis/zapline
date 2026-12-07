using Zapline.Core.Models;
using Zapline.Core.Storage;

namespace Zapline.Core.Sources;

/// <summary>One playlist, two destinations: live categories and channels to the catalog sink, movies to the library writer.</summary>
internal sealed class LibrarySplitSink(ISyncSink live, LibraryWriter movies) : ISyncSink
{
    public ValueTask AddCategoryAsync(CategoryRecord category, CancellationToken ct) =>
        category.Kind == ItemKind.Live ? live.AddCategoryAsync(category, ct) : movies.AddCategoryAsync(category, ct);

    public ValueTask AddChannelAsync(ChannelRecord channel, CancellationToken ct) => live.AddChannelAsync(channel, ct);

    public ValueTask AddMovieAsync(MovieRecord movie, CancellationToken ct) => movies.AddMovieAsync(movie, ct);

    public ValueTask MarkCategoryLoadedAsync(string key, CancellationToken ct) => live.MarkCategoryLoadedAsync(key, ct);

    public ValueTask CategoriesCompleteAsync(CancellationToken ct) => live.CategoriesCompleteAsync(ct);
}
