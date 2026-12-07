using System.Diagnostics;
using System.Runtime.InteropServices;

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

    private static bool HasPlaybackEngine(string appDirectory) =>
        File.Exists(Path.Combine(appDirectory, "libmpv-2.dll")) &&
        File.Exists(Path.Combine(appDirectory, "vulkan-1.dll"));

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBox(IntPtr hwnd, string text, string caption, uint type);
}
