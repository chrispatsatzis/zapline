namespace Zapline.Core;

/// <summary>
/// Spec §3.4: every user-data path, resolved once at startup. Nothing else in the app builds data paths.
/// Installed: %APPDATA%\Zapline. Portable: {packageRoot}\data, where packageRoot is the parent of the app folder
/// (Velopack's current\) and contains .portable or the portable.txt marker used by demo builds.
/// </summary>
public sealed record AppPaths(string DataRoot, bool IsPortable)
{
    public string SettingsFile => Path.Combine(DataRoot, "settings.json");

    public string ImageCache => Path.Combine(DataRoot, "cache", "images");

    public string ThumbCache => Path.Combine(DataRoot, "cache", "thumbs");

    public string PosterCache => Path.Combine(DataRoot, "cache", "posters");

    public string BackdropCache => Path.Combine(DataRoot, "cache", "backdrops");

    /// <summary>mpv's compiled-shader cache (<c>gpu-shader-cache-dir</c>): spares the first frames of each video format a compile on the render thread.</summary>
    public string ShaderCache => Path.Combine(DataRoot, "cache", "shaders");

    public string Logs => Path.Combine(DataRoot, "logs");

    public string ProfileDatabase(string profileId) => Path.Combine(DataRoot, "profiles", profileId + ".db");

    public static AppPaths Resolve(string appDirectory, string appDataDirectory)
    {
        var packageRoot = Directory.GetParent(Path.TrimEndingDirectorySeparator(appDirectory))?.FullName;
        if (packageRoot is not null &&
            (File.Exists(Path.Combine(packageRoot, ".portable")) || File.Exists(Path.Combine(packageRoot, "portable.txt"))))
        {
            return new AppPaths(Path.Combine(packageRoot, "data"), IsPortable: true);
        }

        return new AppPaths(Path.Combine(appDataDirectory, "Zapline"), IsPortable: false);
    }

    public static AppPaths ForCurrentProcess() =>
        Resolve(AppContext.BaseDirectory, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    public void EnsureCreated()
    {
        Directory.CreateDirectory(Path.Combine(DataRoot, "profiles"));
        Directory.CreateDirectory(ImageCache);
        Directory.CreateDirectory(ThumbCache);
        Directory.CreateDirectory(PosterCache);
        Directory.CreateDirectory(BackdropCache);
        Directory.CreateDirectory(ShaderCache);
        Directory.CreateDirectory(Logs);
    }
}
