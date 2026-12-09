using System.Reflection;
using System.Runtime.InteropServices;

namespace Zapline.Player.Mpv;

/// <summary>
/// Where <c>libmpv-2.dll</c> is loaded from (spec §9). Without <see cref="UseDirectory"/> (dev, CI, tests) the runtime's default
/// probing finds it next to the app, as before M5. Packaged builds call <see cref="UseDirectory"/> with the engine folder, once,
/// before the first mpv call; the resolver then loads it by full path with <c>LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR</c>, so libmpv's own
/// import of <c>vulkan-1.dll</c> resolves from the same folder before System32, and <c>LOAD_LIBRARY_SEARCH_DEFAULT_DIRS</c> keeps
/// the exe folder and System32 for everything else. <c>libEGL.dll</c> (the ANGLE forwarder) is loaded by mpv by name at run time,
/// with the normal search order, which starts at the exe folder where it lives.
/// </summary>
public static partial class MpvLibrary
{
    /// <summary>The name in <see cref="MpvNative"/>'s <c>[LibraryImport]</c>.</summary>
    public const string ImportName = "libmpv-2";
    public const string FileName = "libmpv-2.dll";

    private static string? _directory;

    public static string? EngineDirectory => Volatile.Read(ref _directory);

    /// <summary>Binds libmpv to <paramref name="directory"/>. Once per process; the same folder again is a no-op.</summary>
    public static void UseDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        var previous = Interlocked.CompareExchange(ref _directory, directory, null);
        if (previous is null)
        {
            NativeLibrary.SetDllImportResolver(typeof(MpvLibrary).Assembly, Resolve);
        }
        else if (!string.Equals(previous, directory, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("libmpv is already bound to " + previous);
        }
    }

    /// <summary>The file the resolver loads for <paramref name="libraryName"/>, or null for the default probing.</summary>
    public static string? PathFor(string libraryName, string? directory) =>
        directory is not null && (libraryName == ImportName || libraryName == FileName) ? Path.Combine(directory, FileName) : null;

    /// <summary>libmpv's client API version: the first real call into the DLL (used by the engine check).</summary>
    public static ulong ApiVersion() => MpvNative.mpv_client_api_version();

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath) =>
        PathFor(libraryName, EngineDirectory) is { } path ? Load(path) : IntPtr.Zero;

    private static IntPtr Load(string path) =>
        OperatingSystem.IsWindows() ? LoadWindowsLibrary(path) : NativeLibrary.Load(path);
}
