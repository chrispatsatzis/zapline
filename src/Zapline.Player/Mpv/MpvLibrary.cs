using System.Reflection;
using System.Runtime.InteropServices;

namespace Zapline.Player.Mpv;

/// <summary>
/// Where <c>libmpv-2.dll</c> is loaded from (spec §9). Without <see cref="UseDirectory"/> (dev, CI, tests) the runtime's default
/// probing finds it next to the app, as before M5. Packaged builds call <see cref="UseDirectory"/> with the engine folder, once,
/// before the first mpv call; the resolver then loads it by full path with <c>LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR</c>, so libmpv's own
/// import of <c>vulkan-1.dll</c> resolves from the same folder before System32, and <c>LOAD_LIBRARY_SEARCH_DEFAULT_DIRS</c> keeps
/// the exe folder and System32 for everything else. <c>libEGL.dll</c> (the ANGLE forwarder) is loaded by mpv by name at run time,
/// with the normal search order, which starts at the exe folder where it lives. On macOS the file is called libmpv.2.dylib, so
/// the resolver is always installed there and looks where Platforms/MacOS/MpvLibrary.MacOS.cs lists: only the engine folder
/// once Zapline.app has bound one.
/// </summary>
public static partial class MpvLibrary
{
    /// <summary>The name in <see cref="MpvNative"/>'s <c>[LibraryImport]</c>.</summary>
    public const string ImportName = "libmpv-2";
    public const string FileName = "libmpv-2.dll";

    private static readonly Lock ResolverGate = new();
    private static bool _resolverInstalled;
    private static string? _directory;

    public static string? EngineDirectory => Volatile.Read(ref _directory);

    /// <summary>Binds libmpv to <paramref name="directory"/>. Once per process; the same folder again is a no-op.</summary>
    public static void UseDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        var previous = Interlocked.CompareExchange(ref _directory, directory, null);
        if (previous is null)
        {
            InstallResolver();
        }
        else if (!string.Equals(previous, directory, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("libmpv is already bound to " + previous);
        }
    }

    /// <summary>
    /// <see cref="MpvNative"/>'s static constructor calls this before its first import. On macOS it installs the resolver, since the
    /// default probing can't find libmpv there; elsewhere it does nothing, and only <see cref="UseDirectory"/> installs one.
    /// </summary>
    internal static void Register()
    {
        if (OperatingSystem.IsMacOS())
        {
            InstallResolver();
        }
    }

    /// <summary>An assembly takes one resolver (a second <c>SetDllImportResolver</c> throws), so both paths share it.</summary>
    private static void InstallResolver()
    {
        lock (ResolverGate)
        {
            if (!_resolverInstalled)
            {
                NativeLibrary.SetDllImportResolver(typeof(MpvLibrary).Assembly, Resolve);
                _resolverInstalled = true;
            }
        }
    }

    /// <summary>The file the resolver loads for <paramref name="libraryName"/>, or null for the default probing.</summary>
    public static string? PathFor(string libraryName, string? directory) =>
        directory is not null && (libraryName == ImportName || libraryName == FileName) ? Path.Combine(directory, FileName) : null;

    /// <summary>libmpv's client API version: the first real call into the DLL (used by the engine check).</summary>
    public static ulong ApiVersion() => MpvNative.mpv_client_api_version();

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!OperatingSystem.IsMacOS() && PathFor(libraryName, EngineDirectory) is { } path)
        {
            return Load(path);
        }

        return OperatingSystem.IsMacOS() ? ResolveMacOS(libraryName) : IntPtr.Zero;
    }

    private static IntPtr Load(string path) =>
        OperatingSystem.IsWindows() ? LoadWindowsLibrary(path) : NativeLibrary.Load(path);
}
