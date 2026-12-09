using System.Diagnostics;

namespace Zapline.App.Services;

/// <summary>
/// Opens a folder in Explorer (Finder on macOS) or an https page in the default browser. Starting a process is not free, so the
/// normal calls run on the thread pool; <see cref="OpenFolderAndWait"/> is for the one place with no UI yet (the video-start
/// failure box, Task 5). Failures are logged, never thrown.
/// </summary>
internal static class Launcher
{
    public static void OpenFolder(string path) => _ = Task.Run(() => OpenFolderAndWait(path));

    public static void OpenFolderAndWait(string path) =>
        Start(OperatingSystem.IsMacOS()
            ? new ProcessStartInfo("/usr/bin/open") { ArgumentList = { path } } // Finder
            : new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true }, "a folder");

    /// <summary>Only absolute https URLs (D11's release page); anything else is ignored.</summary>
    public static void OpenUrl(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
        {
            _ = Task.Run(() => Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }, "a web page"));
        }
    }

    private static void Start(ProcessStartInfo start, string what)
    {
        try
        {
            using var _ = Process.Start(start);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            ErrorLog.Write("Opening " + what, ex);
        }
    }
}
