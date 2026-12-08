using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Zapline.Player.Mpv;

/// <summary>
/// Finds libmpv for <see cref="MpvNative"/>. Windows keeps the default probing (libmpv-2.dll beside the app). On macOS the
/// library has another file name (libmpv.2.dylib), so the import name is resolved here: the app folder first, then the
/// bundle's Frameworks folder, then the usual package-manager locations.
/// </summary>
public static class MpvLibrary
{
    /// <summary>The name <see cref="MpvNative"/> imports.</summary>
    internal const string ImportName = "libmpv-2";

    private static readonly Lock Gate = new();
    private static bool _registered;

    /// <summary>Installs the resolver for this assembly (once). <see cref="MpvNative"/> calls it before its first import.</summary>
    internal static void Register()
    {
        lock (Gate)
        {
            if (_registered)
            {
                return;
            }

            _registered = true;
            if (OperatingSystem.IsMacOS())
            {
                NativeLibrary.SetDllImportResolver(typeof(MpvLibrary).Assembly, Resolve);
            }
        }
    }

    /// <summary>
    /// Loads libmpv the way the player will, without creating a core. Returns null on success, or why it can't be loaded:
    /// the loader's reason for each copy that failed (an Intel-only build, a missing dependency), or where none was found.
    /// Windows checks for its DLLs instead (PlaybackEngineSetup.EnsureInstalled).
    /// </summary>
    [SupportedOSPlatform("macos")]
    public static string? TryLoad()
    {
        Register();
        return TryLoad(Candidates(AppContext.BaseDirectory));
    }

    internal static string? TryLoad(IReadOnlyList<string> candidates)
    {
        List<string> errors = [];
        foreach (var candidate in candidates)
        {
            try
            {
                NativeLibrary.Load(candidate); // also tries DYLD_LIBRARY_PATH, as the resolver's loads do
                return null;
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
            {
                if (File.Exists(candidate))
                {
                    errors.Add(ex.Message); // a copy that is there but won't load: the loader says why
                }
            }
        }

        return errors.Count > 0
            ? string.Join(Environment.NewLine, errors)
            : $"There is no libmpv in {string.Join(", ", candidates)}.";
    }

    /// <summary>
    /// Where libmpv is looked for on macOS, in order; empty elsewhere (default probing). Absolute paths only: dyld looks for a
    /// bare file name in the current directory too, so another folder's dylib could be loaded.
    /// </summary>
    internal static IReadOnlyList<string> Candidates(string appDirectory)
    {
        if (OperatingSystem.IsMacOS())
        {
            const string file = "libmpv.2.dylib";
            return
            [
                Path.Combine(appDirectory, file),
                // Zapline.app/Contents/MacOS/ → Zapline.app/Contents/Frameworks/
                Path.GetFullPath(Path.Combine(appDirectory, "..", "Frameworks", file)),
                "/opt/homebrew/lib/" + file, // Homebrew, Apple silicon
                "/usr/local/lib/" + file,    // Homebrew, Intel
                "/opt/local/lib/" + file,    // MacPorts
            ];
        }

        return [];
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName != ImportName)
        {
            return IntPtr.Zero;
        }

        foreach (var candidate in Candidates(AppContext.BaseDirectory))
        {
            if (NativeLibrary.TryLoad(candidate, out var handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero; // the runtime's own probing runs next and reports DllNotFoundException
    }
}
