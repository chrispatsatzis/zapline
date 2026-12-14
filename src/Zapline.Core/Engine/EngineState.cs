namespace Zapline.Core.Engine;

/// <summary>
/// "Installed" means the DLL exists and its stamp holds the pinned archive's SHA-256, the semantics of scripts/fetch-libmpv.ps1:
/// the stamp is written last, so an interrupted install never looks complete, and a release that pins a new archive makes the
/// old stamp stale.
/// </summary>
public static class EngineState
{
    public static bool IsInstalled(string engineDirectory, EngineLock pins) => IsInstalled(engineDirectory, pins.Pins);

    public static bool IsInstalled(string engineDirectory, IReadOnlyList<EnginePin> pins) => pins.All(p => IsInstalled(engineDirectory, p));

    public static bool IsInstalled(string engineDirectory, EnginePin pin) =>
        File.Exists(Path.Combine(engineDirectory, pin.DllName)) && StampMatches(Path.Combine(engineDirectory, pin.StampName), pin);

    internal static bool StampMatches(string stampPath, EnginePin pin)
    {
        try
        {
            return File.Exists(stampPath) && string.Equals(File.ReadAllText(stampPath).Trim(), pin.Sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// D4: the engine is there but Windows can't load it. Forgetting the stamps makes the next install replace every DLL.
    /// Never throws for file errors (a missing folder included).
    /// </summary>
    public static void Reset(string engineDirectory, EngineLock pins) => Reset(engineDirectory, pins.Pins);

    /// <inheritdoc cref="Reset(string, EngineLock)"/>
    public static void Reset(string engineDirectory, IReadOnlyList<EnginePin> pins)
    {
        foreach (var pin in pins)
        {
            try
            {
                File.Delete(Path.Combine(engineDirectory, pin.StampName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The install that follows replaces the DLL anyway, or reports the disk error itself.
            }
        }
    }
}
