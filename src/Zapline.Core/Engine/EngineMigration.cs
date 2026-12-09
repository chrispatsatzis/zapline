namespace Zapline.Core.Engine;

/// <summary>
/// D13: 0.1.0-preview.3 downloaded the engine into the app folder (Velopack's current\). On the first start of a packaged
/// build, each DLL whose stamp matches the lock moves into the engine folder, then its stamp (last, so a crash in between leaves
/// "not installed"); a copy is made when a move fails. Anything that doesn't match stays and is downloaded fresh.
/// </summary>
public static class EngineMigration
{
    /// <returns>How many DLLs moved. Never throws for file errors.</returns>
    public static int MoveFromAppFolder(string appDirectory, EngineLocation location, EngineLock pins)
    {
        if (!location.IsPackaged)
        {
            return 0;
        }

        var moved = 0;
        foreach (var pin in pins.Pins)
        {
            var dll = Path.Combine(appDirectory, pin.DllName);
            var stamp = Path.Combine(appDirectory, pin.StampName);
            if (EngineState.IsInstalled(location.Directory, pin) || !File.Exists(dll) || !EngineState.StampMatches(stamp, pin))
            {
                continue;
            }

            try
            {
                Directory.CreateDirectory(location.Directory);
                File.Delete(Path.Combine(location.Directory, pin.StampName)); // a stale stamp must not vouch for the DLL while it changes
                MoveOrCopy(dll, Path.Combine(location.Directory, pin.DllName));
                MoveOrCopy(stamp, Path.Combine(location.Directory, pin.StampName));
                moved++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Left where it is: the first-run window downloads the engine instead.
            }
        }

        return moved;
    }

    private static void MoveOrCopy(string from, string to)
    {
        try
        {
            File.Move(from, to, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            File.Copy(from, to, overwrite: true);
        }
    }
}
