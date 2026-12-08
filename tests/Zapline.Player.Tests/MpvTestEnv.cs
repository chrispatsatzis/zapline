using System.Runtime.InteropServices;
using Zapline.Player.Mpv;

namespace Zapline.Player.Tests;

internal static class MpvTestEnv
{
    public static string SkipReason => OperatingSystem.IsWindows()
        ? "libmpv-2.dll not available (run scripts/fetch-libmpv.ps1)"
        : $"libmpv not available (macOS: brew install mpv). {LoadError}";

    /// <summary>Why libmpv could not be loaded (null when it loaded).</summary>
    public static string? LoadError { get; } = TryLoad();

    public static bool Available { get; } = LoadError is null;

    /// <summary>True when libmpv must be present (Windows or macOS + CI=true) but is not; tests should fail, not skip.</summary>
    public static bool RequiredButMissing { get; } =
        (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) &&
        string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase) &&
        !Available;

    /// <summary>Failure message for the CI guard: the loader's own error plus which native files are present.</summary>
    public static string MissingMessage
    {
        get
        {
            if (OperatingSystem.IsMacOS())
            {
                return $"CI=true on macOS but libmpv failed to load; run brew install mpv. Load error: {LoadError}";
            }

            var dir = AppContext.BaseDirectory;
            var present = string.Join(", ", new[] { "libmpv-2.dll", "vulkan-1.dll" }
                .Select(name => $"{name} {(File.Exists(Path.Combine(dir, name)) ? "present" : "MISSING")}"));
            return $"CI=true on Windows but libmpv-2.dll failed to load ({present} in {dir}); " +
                   $"run scripts/fetch-libmpv.ps1. Load error: {LoadError}";
        }
    }

    private static string? TryLoad()
    {
        if (OperatingSystem.IsMacOS())
        {
            return MpvLibrary.TryLoad(); // libmpv.2.dylib, found the way the player finds it
        }

        if (!OperatingSystem.IsWindows())
        {
            return "the libmpv tests run on Windows and macOS only";
        }

        try
        {
            NativeLibrary.Load("libmpv-2.dll", typeof(MpvClient).Assembly, DllImportSearchPath.AssemblyDirectory);
            return null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
        {
            // "or one of its dependencies" in the message usually means vulkan-1.dll (see fetch-libmpv.ps1).
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    /// <summary>No window, no audio device, no GPU: safe for CI.</summary>
    public static IReadOnlyDictionary<string, string> Headless { get; } = new Dictionary<string, string>
    {
        ["vo"] = "null",
        ["ao"] = "null",
        ["hwdec"] = "no",
        ["config"] = "no",
        ["terminal"] = "no",
        ["idle"] = "yes",
    };

    public const string TestSource = "av://lavfi:testsrc=size=320x240:rate=25";
}
