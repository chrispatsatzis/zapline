using System.Reflection;
using System.Runtime.InteropServices;

namespace Zapline.Player.Mpv;

/// <summary>
/// Finds libmpv for <see cref="MpvNative"/>. Windows keeps the default probing (libmpv-2.dll beside the app). Elsewhere the
/// library has another file name (libmpv.2.dylib, libmpv.so.2), so the import name is resolved here: the app folder first,
/// then a macOS bundle's Frameworks folder, then the usual package-manager locations, then the loader's own search.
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
            if (!OperatingSystem.IsWindows())
            {
                NativeLibrary.SetDllImportResolver(typeof(MpvLibrary).Assembly, Resolve);
            }
        }
    }

    /// <summary>
    /// Loads libmpv the way the player will, without creating a core. Returns null on success, or the loader's error
    /// (with every path that was tried) when it can't be loaded.
    /// </summary>
    public static string? TryLoad()
    {
        Register();
        if (LoadCandidate() != IntPtr.Zero)
        {
            return null;
        }

        try
        {
            NativeLibrary.Load(ImportName, typeof(MpvLibrary).Assembly, null); // Windows: libmpv-2.dll beside the app
            return null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
        {
            var tried = string.Join(", ", Candidates(AppContext.BaseDirectory));
            return tried.Length == 0 ? $"{ex.GetType().Name}: {ex.Message}" : $"{ex.GetType().Name}: {ex.Message} (tried {tried})";
        }
    }

    /// <summary>Where libmpv is looked for, in order. Empty on Windows (default probing).</summary>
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
                file,                        // DYLD_LIBRARY_PATH and the loader's defaults
            ];
        }

        if (OperatingSystem.IsLinux())
        {
            return [Path.Combine(appDirectory, "libmpv.so.2"), "libmpv.so.2", "libmpv.so"];
        }

        return [];
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath) =>
        libraryName == ImportName ? LoadCandidate() : IntPtr.Zero;

    private static IntPtr LoadCandidate()
    {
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
