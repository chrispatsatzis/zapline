#if ZAPLINE_TEST_HOOKS
using System.Runtime.InteropServices;
using System.Text.Json;
using Zapline.Player.Mpv;

namespace Zapline.App;

/// <summary>
/// <c>Zapline.exe --check-engine &lt;report.json&gt;</c> (test hooks only): prepares the engine exactly like a normal start, makes
/// the first libmpv call through the resolver, and writes which files Windows actually loaded. Exit 0 loaded, 2 not installed,
/// 3 load failed.
/// </summary>
internal static class EngineCheck
{
    public static int Run(string reportPath)
    {
        var engine = PlaybackEngine.Prepare(AppContext.BaseDirectory);
        var report = new Dictionary<string, object?>
        {
            ["packaged"] = engine.Location.IsPackaged,
            ["directory"] = engine.Location.Directory,
            ["ready"] = engine.IsReady,
        };
        var code = 2;
        if (engine.IsReady)
        {
            try
            {
                report["apiVersion"] = MpvLibrary.ApiVersion();
                report["libmpv"] = ModulePath(MpvLibrary.FileName);
                report["vulkan"] = ModulePath("vulkan-1.dll");
                code = 0;
            }
            catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
            {
                report["error"] = ex.Message;
                code = 3;
            }
        }

        File.WriteAllText(reportPath, JsonSerializer.Serialize(report));
        return code;
    }

    private static string? ModulePath(string name)
    {
        var module = GetModuleHandleW(name);
        if (module == IntPtr.Zero)
        {
            return null;
        }

        var buffer = new char[1024];
        var length = GetModuleFileNameW(module, buffer, buffer.Length);
        return new string(buffer, 0, length);
    }

    // Classic DllImport, as the old first-run MessageBox had: [LibraryImport] needs AllowUnsafeBlocks, which Zapline.App doesn't set.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string name);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetModuleFileNameW(IntPtr module, [Out] char[] buffer, int size);
}
#endif
