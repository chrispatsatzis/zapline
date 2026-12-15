using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Zapline.Player.Mpv;

/// <summary>
/// macOS: the library has another file name (libmpv.2.dylib), so the import name is resolved here. Zapline.app binds its engine
/// folder (<see cref="UseDirectory"/>) and loads only the copy there, like Windows; otherwise the app folder comes first, then the
/// bundle's Frameworks folder, then the usual package-manager locations.
/// </summary>
public static partial class MpvLibrary
{
    /// <summary>The copy <see cref="TryLoad()"/> validated; <see cref="ResolveMacOS"/> hands it to the player instead of searching again.</summary>
    private static IntPtr _validated;

    /// <summary>
    /// Loads libmpv the way the player will, without creating a core. Returns null on success, or why it can't be loaded:
    /// the loader's reason for each copy that failed (an Intel-only build, a missing dependency), or where none was found.
    /// The loaded copy is kept for the player; a failure isn't, so a later call searches again.
    /// Windows checks its engine folder instead (PlaybackEngine in Zapline.App).
    /// </summary>
    [SupportedOSPlatform("macos")]
    public static string? TryLoad()
    {
        Register();
        var error = TryLoad(Candidates(AppContext.BaseDirectory, EngineDirectory), out var handle);
        if (error is null && Interlocked.CompareExchange(ref _validated, handle, IntPtr.Zero) != IntPtr.Zero)
        {
            NativeLibrary.Free(handle); // an earlier check's copy is the one the player gets: drop this reference
        }

        return error;
    }

    /// <summary>Checks <paramref name="candidates"/> and releases what it loaded (tests).</summary>
    internal static string? TryLoad(IReadOnlyList<string> candidates)
    {
        var error = TryLoad(candidates, out var handle);
        if (error is null)
        {
            NativeLibrary.Free(handle);
        }

        return error;
    }

    private static string? TryLoad(IReadOnlyList<string> candidates, out IntPtr handle)
    {
        List<string> errors = [];
        foreach (var candidate in candidates)
        {
            try
            {
                handle = NativeLibrary.Load(candidate); // also tries DYLD_LIBRARY_PATH, as the resolver's loads do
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

        handle = IntPtr.Zero;
        return errors.Count > 0
            ? string.Join(Environment.NewLine, errors)
            : $"There is no libmpv in {string.Join(", ", candidates)}.";
    }

    /// <summary>
    /// Where libmpv is looked for on macOS, in order; empty elsewhere (default probing). Absolute paths only: dyld looks for a
    /// bare file name in the current directory too, so another folder's dylib could be loaded. A bound engine folder is the only
    /// candidate: Zapline.app never falls back to Homebrew's libmpv. dyld still honours DYLD_LIBRARY_PATH for it (the app isn't
    /// hardened-runtime), which only someone who already controls the process's environment can set.
    /// </summary>
    internal static IReadOnlyList<string> Candidates(string appDirectory, string? engineDirectory = null)
    {
        if (OperatingSystem.IsMacOS())
        {
            const string file = "libmpv.2.dylib";
            if (engineDirectory is not null)
            {
                return [Path.Combine(engineDirectory, file)];
            }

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

    private static IntPtr ResolveMacOS(string libraryName)
    {
        if (libraryName != ImportName)
        {
            return IntPtr.Zero;
        }

        if (Volatile.Read(ref _validated) is var validated && validated != IntPtr.Zero)
        {
            return validated;
        }

        foreach (var candidate in Candidates(AppContext.BaseDirectory, EngineDirectory))
        {
            if (NativeLibrary.TryLoad(candidate, out var handle))
            {
                return handle;
            }
        }

        return IntPtr.Zero; // the runtime's own probing runs next and reports DllNotFoundException
    }
}
