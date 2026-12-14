using Zapline.Core.Engine;
using Zapline.Player.Mpv;

namespace Zapline.App;

/// <summary>
/// Spec §9: the playback engine of this process: where it lives, its pins, and whether it is ready. Prepared once, on the
/// <see cref="App.BeginPlayerCreation"/> pool thread, before any mpv call. Packaged builds bind libmpv's loader to the engine
/// folder, move a preview.3 engine out of current\ (D13) and check the stamps. Dev, CI and plain publish folders are always
/// ready: the DLLs are next to the exe, as before M5. Zapline.app prepares its own (<see cref="MacPlaybackEngine.Prepare()"/>).
/// </summary>
internal sealed record PlaybackEngine(EngineLocation Location, EngineLock Lock, bool IsReady)
{
    public const string LockResource = "Zapline.libmpv.lock.json";

    /// <summary>What the first-run window installs: Windows' pins, or macOS's zip.</summary>
    public IReadOnlyList<EnginePin> Pins { get; init; } = Lock.Pins;

    public static PlaybackEngine Prepare(string appDirectory) => Prepare(appDirectory, LoadLock(), MpvLibrary.UseDirectory);

    internal static PlaybackEngine Prepare(string appDirectory, EngineLock pins, Action<string> useDirectory)
    {
        var location = EngineLocation.Resolve(appDirectory);
        if (!location.IsPackaged)
        {
            return new PlaybackEngine(location, pins, IsReady: true);
        }

        useDirectory(location.Directory);
        EngineMigration.MoveFromAppFolder(appDirectory, location, pins);
        return new PlaybackEngine(location, pins, EngineState.IsInstalled(location.Directory, pins));
    }

    public static EngineLock LoadLock()
    {
#if ZAPLINE_TEST_HOOKS
        if (TestHooks.EngineLockPath is { } path)
        {
            return EngineLock.Parse(File.ReadAllText(path));
        }
#endif
        using var stream = typeof(PlaybackEngine).Assembly.GetManifestResourceStream(LockResource)
            ?? throw new InvalidOperationException(LockResource + " is not embedded in Zapline.");
        using var reader = new StreamReader(stream);
        return EngineLock.Parse(reader.ReadToEnd());
    }
}
