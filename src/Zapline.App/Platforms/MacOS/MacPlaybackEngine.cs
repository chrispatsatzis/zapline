using System.Diagnostics;
using System.Runtime.Versioning;
using Zapline.Player.Mpv;

namespace Zapline.App;

/// <summary>
/// macOS: Zapline.app carries no libmpv; it and a source build use Homebrew's (MpvLibrary lists where it looks). There is no
/// first-run download as on Windows (<see cref="PlaybackEngine"/>): when none loads, a native alert says so before Avalonia
/// starts, instead of a failure later inside the player.
/// </summary>
[SupportedOSPlatform("macos")]
internal static class MacPlaybackEngine
{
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
