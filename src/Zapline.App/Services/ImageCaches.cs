using Zapline.Core;

namespace Zapline.App.Services;

/// <summary>Spec §4.8 for the library: three sizes of the logo cache, each with its own folder and limits. Set once at start-up.</summary>
public static class ImageCaches
{
    public static LogoCache? Thumbs { get; set; }

    public static LogoCache? Posters { get; set; }

    public static LogoCache? Backdrops { get; set; }

    public static void Create(HttpClient http, AppPaths paths)
    {
        Thumbs = new LogoCache(http, paths.ThumbCache, decodeWidth: 96, maxConcurrency: 6, diskCapBytes: 300L * 1024 * 1024, memoryEntries: 800);
        Posters = new LogoCache(http, paths.PosterCache, decodeWidth: 360, maxConcurrency: 2, diskCapBytes: 150L * 1024 * 1024, memoryEntries: 24,
            maxBytes: 4 * 1024 * 1024);
        Backdrops = new LogoCache(http, paths.BackdropCache, decodeWidth: 1280, maxConcurrency: 2, diskCapBytes: 200L * 1024 * 1024, memoryEntries: 6,
            maxBytes: 6 * 1024 * 1024);
    }

    public static IEnumerable<LogoCache> All => new[] { Thumbs, Posters, Backdrops }.OfType<LogoCache>();
}
