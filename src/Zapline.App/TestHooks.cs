#if ZAPLINE_TEST_HOOKS
namespace Zapline.App;

/// <summary>
/// Test-only switches (M5 deviation 4), compiled in only with -p:ZaplineTestHooks=true: scripts/package-windows.ps1 -TestHooks,
/// which it allows only for x.y.z-local.N versions and verifies by scanning Zapline.dll for "ZAPLINE_TEST_". Used by
/// scripts/test-local-update.ps1 and the M5 captures. A release build contains none of this.
/// </summary>
internal static class TestHooks
{
    private static string? Value(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    /// <summary>A lock file in lib/libmpv.lock.json's format whose URLs point at a loopback server.</summary>
    public static string? EngineLockPath => Value("ZAPLINE_TEST_ENGINE_LOCK");

    /// <summary>Task 5: Program throws Avalonia's own "no rendering mode" error before the window opens.</summary>
    public static bool FailAngle => Value("ZAPLINE_TEST_FAIL_ANGLE") == "1";

    /// <summary>Task 5: MpvVideoView's render-context creation throws, as a failing ANGLE GL context would.</summary>
    public static bool FailRenderContext => Value("ZAPLINE_TEST_FAIL_RENDER_CONTEXT") == "1";

    /// <summary>Task 7: a folder with releases.win.json and the packages (SimpleFileSource). Without it a hook build has no updates.</summary>
    public static string? UpdateFeed => Value("ZAPLINE_TEST_UPDATE_FEED");

    /// <summary>Task 7: D7's quiet-check delay, in milliseconds.</summary>
    public static TimeSpan? UpdateDelay =>
        int.TryParse(Value("ZAPLINE_TEST_UPDATE_DELAY_MS"), out var ms) && ms >= 0 ? TimeSpan.FromMilliseconds(ms) : null;
}
#endif
