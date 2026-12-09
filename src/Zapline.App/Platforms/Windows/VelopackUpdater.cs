using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace Zapline.App.Services;

/// <summary>
/// Spec §9, user decision 4: Velopack 1.2.161's <see cref="UpdateManager"/> over the GitHub releases of the public repository
/// (prereleases included). Release builds read only GitHub's release list and the release assets (releases.win.json, the
/// .nupkg packages); hook builds (-local.N) read only <c>ZAPLINE_TEST_UPDATE_FEED</c>, a local folder, and never contact GitHub.
/// Supported only in a Velopack install (Setup.exe or the portable zip): dev builds, CI and tests get <see cref="UnsupportedUpdater"/>.
/// </summary>
internal sealed class VelopackUpdater : IAppUpdater
{
    public const string RepositoryUrl = "https://github.com/chrispatsatzis/zapline";

    private readonly UpdateManager _manager;
    private readonly IVelopackLocator _locator;

    private VelopackUpdater(UpdateManager manager, IVelopackLocator locator)
    {
        _manager = manager;
        _locator = locator;
    }

    public bool IsSupported => true;

    /// <summary>Runs on the thread pool (UpdatesViewModel). Never throws.</summary>
    public static IAppUpdater Create()
    {
        try
        {
            if (!OperatingSystem.IsWindows() || !VelopackLocator.IsCurrentSet || Source() is not { } source)
            {
                return UnsupportedUpdater.Instance;
            }

            var locator = VelopackLocator.Current;
            var manager = new UpdateManager(source, locator: locator);
            return manager.IsInstalled ? new VelopackUpdater(manager, locator) : UnsupportedUpdater.Instance;
        }
        catch (Exception ex)
        {
            ErrorLog.Write("Updater", ex);
            return UnsupportedUpdater.Instance;
        }
    }

    private static IUpdateSource? Source()
    {
#if ZAPLINE_TEST_HOOKS
        // scripts/test-local-update.ps1: a folder holding releases.win.json and the packages. No feed: no updates (never GitHub).
        return TestHooks.UpdateFeed is { } feed ? new SimpleFileSource(new DirectoryInfo(feed)) : null;
#else
        return new GithubSource(RepositoryUrl, accessToken: null, prerelease: true);
#endif
    }

    public async Task<AppUpdate?> CheckAsync(CancellationToken ct)
    {
        // CheckForUpdatesAsync takes no token: stop waiting on cancellation (the request itself ends with the process).
        var info = await Task.Run(() => _manager.CheckForUpdatesAsync(), ct).WaitAsync(ct).ConfigureAwait(false);
        return info is null || info.IsDowngrade ? null : new AppUpdate(info.TargetFullRelease.Version.ToFullString(), info);
    }

    public Task DownloadAsync(AppUpdate update, IProgress<int>? progress, CancellationToken ct) =>
        Task.Run(() => _manager.DownloadUpdatesAsync(Info(update), p => progress?.Report(p), ct), ct);

    public Task DiscardDownloadAsync(AppUpdate update) => Task.Run(() =>
    {
        var target = Info(update).TargetFullRelease;
        if (target.FileName != Path.GetFileName(target.FileName))
        {
            throw new InvalidDataException("Invalid update package name.");
        }

        try
        {
            if (_locator.PackagesDir is { } packages)
            {
                File.Delete(Path.Combine(packages, target.FileName));
            }
        }
        catch (DirectoryNotFoundException)
        {
            // Cancellation can arrive before Velopack creates the packages directory.
        }
    });

    /// <summary>D14: Restart shows Velopack's small progress window; applying on close is silent.</summary>
    public void ApplyOnExit(AppUpdate update, bool restart) =>
        _manager.WaitExitThenApplyUpdates(Info(update).TargetFullRelease, silent: !restart, restart: restart);

    private static UpdateInfo Info(AppUpdate update) =>
        update.Handle as UpdateInfo ?? throw new ArgumentException("Not a Velopack update.", nameof(update));
}
