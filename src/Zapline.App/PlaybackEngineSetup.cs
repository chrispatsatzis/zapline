using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Zapline.Player.Mpv;

namespace Zapline.App;

internal static class PlaybackEngineSetup
{
    private const uint OkCancelInformation = 0x41;
    private const uint OkError = 0x10;
    private const int Ok = 1;

    public static bool EnsureInstalled(string appDirectory)
    {
        var script = Path.Combine(appDirectory, "Install-PlaybackEngine.ps1");
        if (!File.Exists(script) || HasPlaybackEngine(appDirectory))
        {
            return true;
        }

        var choice = MessageBox(
            IntPtr.Zero,
            "Zapline needs libmpv to play video. Select OK to download the pinned playback engine and Vulkan loader "
            + "from their upstream publishers. Zapline verifies both downloads before installing them.",
            "Set up playback in Zapline",
            OkCancelInformation);
        if (choice != Ok)
        {
            return false;
        }

        var powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var startInfo = new ProcessStartInfo(powershell) { WorkingDirectory = appDirectory };
        foreach (var argument in new[]
        {
            "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script,
            "-LockFile", Path.Combine(appDirectory, "libmpv.lock.json"), "-DestinationDirectory", appDirectory,
        })
        {
            startInfo.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(startInfo);
            if (process is not null)
            {
                process.WaitForExit();
                if (process.ExitCode == 0 && HasPlaybackEngine(appDirectory))
                {
                    return true;
                }
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Debug.WriteLine(ex);
        }

        MessageBox(
            IntPtr.Zero,
            "The playback download or extraction failed. Check your internet connection and confirm that the Zapline "
            + "folder is writable, then open Zapline again to retry.",
            "Zapline playback setup failed",
            OkError);
        return false;
    }

    /// <summary>
    /// macOS: like the Windows packages, Zapline.app carries no libmpv; it and a source build use Homebrew's (MpvLibrary
    /// lists where it looks). When none loads, say so in a native alert instead of failing later inside the player.
    /// </summary>
    [SupportedOSPlatform("macos")]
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

    private static bool HasPlaybackEngine(string appDirectory) =>
        File.Exists(Path.Combine(appDirectory, "libmpv-2.dll")) &&
        File.Exists(Path.Combine(appDirectory, "vulkan-1.dll"));

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBox(IntPtr hwnd, string text, string caption, uint type);
}
