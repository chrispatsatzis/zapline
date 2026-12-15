using System.Diagnostics;

namespace Zapline.App.Services;

internal static partial class Launcher
{
    /// <summary>macOS: <c>open</c> shows the folder in Finder. The path is one argument, so it needs no quoting.</summary>
    private static ProcessStartInfo FinderStartInfo(string path) => new("/usr/bin/open") { ArgumentList = { path } };
}
