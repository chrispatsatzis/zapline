namespace Zapline.App.Services;

/// <summary>One available update: the version shown to the user, and the updater's own object for it.</summary>
public sealed record AppUpdate(string Version, object? Handle);

/// <summary>
/// User decision 4: what the update UI needs from an updater. <see cref="VelopackUpdater"/> in installed builds,
/// <see cref="UnsupportedUpdater"/> everywhere else, a fake in tests. Nothing is downloaded without <see cref="DownloadAsync"/>.
/// </summary>
public interface IAppUpdater
{
    /// <summary>False in dev builds, CI, tests and plain publish folders: only a Velopack install (Setup.exe or the portable zip) updates itself.</summary>
    bool IsSupported { get; }

    /// <summary>Asks the feed which versions exist (nothing is downloaded). Null: this is the newest.</summary>
    Task<AppUpdate?> CheckAsync(CancellationToken ct);

    /// <summary>Downloads the update's package (a delta when the feed has one). Progress is 0–100.</summary>
    Task DownloadAsync(AppUpdate update, IProgress<int>? progress, CancellationToken ct);

    /// <summary>Removes the full package for a cancelled download so it cannot be applied on startup.</summary>
    Task DiscardDownloadAsync(AppUpdate update);

    /// <summary>
    /// Starts Velopack's updater, which waits for this process to exit, applies the downloaded update and, with
    /// <paramref name="restart"/>, starts the new version (D14). Returns at once; the caller then shuts down normally.
    /// </summary>
    void ApplyOnExit(AppUpdate update, bool restart);
}

/// <summary>Dev builds, CI, tests and plain publish folders: Settings → About says updates come with installed builds.</summary>
public sealed class UnsupportedUpdater : IAppUpdater
{
    public static readonly UnsupportedUpdater Instance = new();

    private UnsupportedUpdater()
    {
    }

    public bool IsSupported => false;

    public Task<AppUpdate?> CheckAsync(CancellationToken ct) => Task.FromResult<AppUpdate?>(null);

    public Task DownloadAsync(AppUpdate update, IProgress<int>? progress, CancellationToken ct) => Task.CompletedTask;

    public Task DiscardDownloadAsync(AppUpdate update) => Task.CompletedTask;

    public void ApplyOnExit(AppUpdate update, bool restart)
    {
    }
}
