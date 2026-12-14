namespace Zapline.Core.Engine;

/// <summary>
/// Where the playback engine (libmpv-2.dll, vulkan-1.dll and their stamps) lives (spec §3.4, §9). A Velopack package (an app
/// folder named <c>current</c> with <c>Update.exe</c> in its parent, the package root) keeps it in <c>{packageRoot}\engine</c>
/// (D1), outside <c>current\</c>, which every update replaces. Anything else (dev, CI, a plain <c>dotnet publish</c> folder) uses
/// the app folder, where the DLLs sit next to the exe and the runtime's default probing finds them, as before M5.
/// </summary>
public sealed record EngineLocation(string Directory, bool IsPackaged)
{
    public const string LibmpvFile = "libmpv-2.dll";
    public const string VulkanFile = "vulkan-1.dll";

    /// <summary>macOS's libmpv; the dylibs it links sit next to it.</summary>
    public const string MacLibmpvFile = "libmpv.2.dylib";

    /// <summary>D1.</summary>
    public const string FolderName = "engine";

    public static EngineLocation Resolve(string appDirectory)
    {
        var app = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDirectory));
        var packageRoot = System.IO.Directory.GetParent(app)?.FullName;
        var packaged = packageRoot is not null
            && string.Equals(Path.GetFileName(app), "current", StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(packageRoot, "Update.exe"));
        return packaged
            ? new EngineLocation(Path.Combine(packageRoot!, FolderName), IsPackaged: true)
            : new EngineLocation(app, IsPackaged: false);
    }

    /// <summary>
    /// macOS: Zapline.app (an app folder at <c>Zapline.app/Contents/MacOS</c>) keeps its engine in <c>{dataRoot}/engine</c>, outside
    /// the signed bundle. Anything else (dev, CI, a plain <c>dotnet publish</c> folder) isn't packaged and uses Homebrew's libmpv.
    /// </summary>
    public static EngineLocation ResolveMacOS(string appDirectory, string dataRoot)
    {
        var app = Path.TrimEndingDirectorySeparator(Path.GetFullPath(appDirectory));
        var contents = Path.GetDirectoryName(app);
        var bundle = contents is null ? null : Path.GetDirectoryName(contents);
        var packaged = Path.GetFileName(app) == "MacOS" && Path.GetFileName(contents) == "Contents"
            && bundle is not null && bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase);
        return packaged
            ? new EngineLocation(Path.Combine(dataRoot, FolderName), IsPackaged: true)
            : new EngineLocation(app, IsPackaged: false);
    }
}
