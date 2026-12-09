using System.Runtime.InteropServices;
using Avalonia.OpenGL;
using Zapline.App.Services;
using Zapline.Core;

namespace Zapline.App;

/// <summary>
/// User decision 7, D10: Zapline draws with Direct3D 11 through ANGLE only (spec §5.2). When that can't start, the app can't open a
/// window at all, so this is a plain Windows message box with the likely causes and a way to the logs. There is no second rendering path.
/// </summary>
internal static class StartupErrors
{
    public const string Title = "Zapline can't show video";

    public const string Text =
        "Zapline draws its window and video with Direct3D 11, and Windows couldn't start it on this PC.\n\n"
        + "This usually means an old graphics driver, a Remote Desktop session, or a virtual machine without 3D acceleration. "
        + "Updating the graphics driver usually fixes it.\n\n"
        + "Open the logs folder now?";

    private const uint MbYesNo = 0x4;
    private const uint MbIconError = 0x10;
    private const uint MbSetForeground = 0x10000;
    private const int IdYes = 6;

    /// <summary>Avalonia's "no rendering mode could start" error, or an OpenGL (ANGLE) failure, at any depth.</summary>
    public static bool IsVideoStartFailure(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is OpenGlException
                || (e.Message.Contains("RenderingMode", StringComparison.Ordinal)
                    && e.Message.Contains("no options were applied", StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Logs the failure and shows the message box. Runs before (instead of) the app's own error handling.</summary>
    public static void Report(Exception ex, AppPaths paths)
    {
        try
        {
            paths.EnsureCreated();
        }
        catch (Exception io) when (io is IOException or UnauthorizedAccessException)
        {
            // The log just stays Trace-only.
        }

        ErrorLog.Initialize(paths.Logs);
        ErrorLog.Write("Video output couldn't start (ANGLE / Direct3D 11)", ex);
        if (OperatingSystem.IsWindows() && MessageBoxW(IntPtr.Zero, Text, Title, MbYesNo | MbIconError | MbSetForeground) == IdYes)
        {
            Launcher.OpenFolderAndWait(paths.Logs); // no UI thread exists: start Explorer before the process ends
        }
    }

    // Classic DllImport, as PlaybackEngineSetup had: [LibraryImport] needs AllowUnsafeBlocks, which Zapline.App doesn't set.
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int MessageBoxW(IntPtr hwnd, string text, string caption, uint type);
}
