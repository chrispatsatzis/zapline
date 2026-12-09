using System.Diagnostics;

namespace Zapline.App.Services;

/// <summary>
/// Opens a folder in Explorer or an https page in the default browser. Starting a process is not free, so the normal calls run on
/// the thread pool; <see cref="OpenFolderAndWait"/> is for the one place with no UI yet (the video-start failure box, Task 5).
/// Failures are logged, never thrown.
/// </summary>
internal static class Launcher
{
    public static void OpenFolder(string path) => _ = Task.Run(() => OpenFolderAndWait(path));

    public static void OpenFolderAndWait(string path) => Start("explorer.exe", $"\"{path}\"");

    /// <summary>Only absolute https URLs (D11's release page); anything else is ignored.</summary>
    public static void OpenUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
        {
            _ = Task.Run(() => Start(uri.AbsoluteUri, null));
        }
    }

    private static void Start(string file, string? arguments)
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(file, arguments ?? "") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            ErrorLog.Write("Opening " + (arguments is null ? "a web page" : "a folder"), ex);
        }
    }
}
