using System.Runtime.InteropServices;

namespace Zapline.Player.Mpv;

public static partial class MpvLibrary
{
    private const uint FailCriticalErrors = 0x0001;
    private const uint LoadLibrarySearchDllLoadDir = 0x00000100;
    private const uint LoadLibrarySearchDefaultDirs = 0x00001000;

    private static IntPtr LoadWindowsLibrary(string path)
    {
        // Let the setup window handle an invalid DLL instead of blocking on a Windows loader dialog.
        var changedMode = SetThreadErrorMode(GetThreadErrorMode() | FailCriticalErrors, out var previousMode) != 0;
        try
        {
            var handle = LoadLibraryExW(path, IntPtr.Zero, LoadLibrarySearchDllLoadDir | LoadLibrarySearchDefaultDirs);
            if (handle == IntPtr.Zero)
            {
                var error = Marshal.GetLastPInvokeError();
                throw new DllNotFoundException($"Unable to load {path} (Windows error {error}: {Marshal.GetPInvokeErrorMessage(error)})");
            }

            return handle;
        }
        finally
        {
            if (changedMode)
            {
                SetThreadErrorMode(previousMode, out _);
            }
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetThreadErrorMode();

    [LibraryImport("kernel32.dll")]
    private static partial int SetThreadErrorMode(uint mode, out uint previousMode);

    [LibraryImport("kernel32.dll", EntryPoint = "LoadLibraryExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr LoadLibraryExW(string fileName, IntPtr reserved, uint flags);
}
