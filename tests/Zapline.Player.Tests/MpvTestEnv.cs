using System.Runtime.InteropServices;
using Zapline.Player.Mpv;

namespace Zapline.Player.Tests;

internal static class MpvTestEnv
{
    public const string SkipReason = "libmpv-2.dll not available (Windows only; run scripts/fetch-libmpv.ps1)";

    /// <summary>Why libmpv-2.dll could not be loaded (null when it loaded, or when not on Windows).</summary>
    public static string? LoadError { get; } = TryLoad();

    public static bool Available { get; } = OperatingSystem.IsWindows() && LoadError is null;

    /// <summary>True when libmpv must be present (Windows + CI=true) but is not; tests should fail, not skip.</summary>
    public static bool RequiredButMissing { get; } =
        OperatingSystem.IsWindows() &&
        string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase) &&
        !Available;

    /// <summary>Failure message for the CI guard: the loader's own error plus which native files are present.</summary>
    public static string MissingMessage
    {
        get
        {
            var dir = AppContext.BaseDirectory;
            var present = string.Join(", ", new[] { "libmpv-2.dll", "vulkan-1.dll" }
                .Select(name => $"{name} {(File.Exists(Path.Combine(dir, name)) ? "present" : "MISSING")}"));
            return $"CI=true on Windows but libmpv-2.dll failed to load ({present} in {dir}); " +
                   $"run scripts/fetch-libmpv.ps1. Load error: {LoadError}";
        }
    }

    private static string? TryLoad()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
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
