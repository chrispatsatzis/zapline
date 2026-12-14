using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Zapline.Core;
using Zapline.Core.Engine;
using Zapline.Player.Mpv;

namespace Zapline.App;

/// <summary>
/// macOS, spec §9: Zapline.app on Apple silicon downloads its playback engine on first start, like Windows: the zip that
/// .github/workflows/macos-libmpv.yml builds and lib/libmpv.lock.json pins under <c>macosArm64</c>, installed into
/// <c>{dataRoot}/engine</c> by the first-run window, and the only libmpv the app loads. Without that pin, on an Intel Mac, and
/// in a source build, Zapline uses Homebrew's libmpv (MpvLibrary lists where it looks); when none loads, a native alert says so
/// before Avalonia starts, instead of a failure later inside the player.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacPlaybackEngine
{
    /// <summary>Program asks before Avalonia starts and App prepares afterwards: one parse of the lock serves both.</summary>
    private static readonly Lazy<EngineLock> Lock = new(PlaybackEngine.LoadLock);

    /// <summary>True when this process installs and loads its own engine; false when it uses Homebrew's libmpv.</summary>
    public static bool UsesEngineFolder() => Managed(AppContext.BaseDirectory, AppPaths.ForCurrentProcess().DataRoot,
        Lock.Value, RuntimeInformation.ProcessArchitecture) is not null;

    /// <summary>Binds libmpv's loader to the engine folder and checks its stamp; null when Homebrew's libmpv is used.</summary>
    public static PlaybackEngine? Prepare() => Prepare(AppContext.BaseDirectory, AppPaths.ForCurrentProcess().DataRoot,
        Lock.Value, RuntimeInformation.ProcessArchitecture, MpvLibrary.UseDirectory);

    internal static PlaybackEngine? Prepare(string appDirectory, string dataRoot, EngineLock pins, Architecture architecture,
        Action<string> useDirectory)
    {
        if (Managed(appDirectory, dataRoot, pins, architecture) is not var (location, pin))
        {
            return null;
        }

        useDirectory(location.Directory);
        return new PlaybackEngine(location, pins, EngineState.IsInstalled(location.Directory, pin)) { Pins = [pin] };
    }

    private static (EngineLocation Location, EnginePin Pin)? Managed(string appDirectory, string dataRoot, EngineLock pins,
        Architecture architecture)
    {
        var location = EngineLocation.ResolveMacOS(appDirectory, dataRoot);
        return location.IsPackaged && architecture == Architecture.Arm64 && pins.MacArm64 is { } pin ? (location, pin) : null;
    }

    public static bool EnsureLoadable()
    {
        if (MpvLibrary.TryLoad() is not { } error)
        {
            return true;
        }

        Trace.TraceError($"libmpv could not be loaded: {error}");
        var startInfo = new ProcessStartInfo("/usr/bin/osascript");
        foreach (var argument in new[]
        {
            // The text goes in as arguments, never into the script, so nothing in it needs escaping.
            "-e", "on run argv", "-e", "display alert (item 1 of argv) message (item 2 of argv) as critical", "-e", "end run",
            "Zapline can't start playback",
            "Zapline plays video with libmpv, which couldn't be loaded. Install or update it with Homebrew "
            + "(brew install mpv), then open Zapline again.\n\n" + error,
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(startInfo);
            process?.WaitForExit();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Debug.WriteLine(ex);
        }

        return false;
    }
}
