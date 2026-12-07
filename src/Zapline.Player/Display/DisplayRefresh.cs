using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Zapline.Player.Display;

/// <summary>
/// The refresh rate of the monitor a window is on. The render API has no display of its own to ask, so Zapline asks Windows
/// (MonitorFromWindow, GetMonitorInfo, EnumDisplaySettings) and tells mpv with <c>display-fps-override</c>.
/// </summary>
public static partial class DisplayRefresh
{
    private const uint MonitorDefaultToNearest = 2;
    private const int EnumCurrentSettings = -1;
    private const int MonitorInfoExSize = 104; // MONITORINFOEXW
    private const int MonitorInfoDeviceOffset = 40; // szDevice (32 WCHAR)
    private const int DevModeSize = 220; // DEVMODEW
    private const int DevModeSizeOffset = 68; // dmSize
    private const int DevModeFrequencyOffset = 184; // dmDisplayFrequency

    /// <summary>
    /// Windows reports 0 or 1 for "the hardware default" and nothing for a disconnected mode; neither is a rate. Anything
    /// outside a sane range is ignored as well.
    /// </summary>
    public static double? Normalize(int hz) => hz is > 1 and <= 1000 ? hz : null;

    /// <summary>The refresh rate of the monitor <paramref name="hwnd"/> is mostly on, or null when it can't be told (not Windows, no window).</summary>
    public static double? Query(IntPtr hwnd)
    {
        if (!OperatingSystem.IsWindows() || hwnd == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitor == IntPtr.Zero)
            {
                return null;
            }

            Span<byte> info = stackalloc byte[MonitorInfoExSize];
            BinaryPrimitives.WriteInt32LittleEndian(info, MonitorInfoExSize);
            if (!GetMonitorInfo(monitor, info))
            {
                return null;
            }

            var device = MemoryMarshal.Cast<byte, char>(info.Slice(MonitorInfoDeviceOffset, 64));
            var end = device.IndexOf('\0');
            var name = new string(end < 0 ? device : device[..end]);

            Span<byte> mode = stackalloc byte[DevModeSize];
            BinaryPrimitives.WriteInt16LittleEndian(mode[DevModeSizeOffset..], DevModeSize);
            if (!EnumDisplaySettings(name, EnumCurrentSettings, mode))
            {
                return null;
            }

            return Normalize(BinaryPrimitives.ReadInt32LittleEndian(mode[DevModeFrequencyOffset..]));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [LibraryImport("user32.dll")]
    private static partial IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfo(IntPtr monitor, Span<byte> info);

    [LibraryImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumDisplaySettings(string deviceName, int mode, Span<byte> devMode);
}

/// <summary>
/// Remembers the last refresh rate seen for a window and reports only changes (the window moved to another monitor, or
/// the display mode changed). Call <see cref="Update"/> from the UI thread on open, on move, and on WM_DISPLAYCHANGE.
/// </summary>
public sealed class DisplayRefreshTracker(Func<IntPtr, double?> query, Action<double?> changed)
{
    private double? _last;
    private bool _reported;

    public double? Current => _last;

    /// <summary>Forget what was reported: the next <see cref="Update"/> reports again (a new listener).</summary>
    public void Invalidate() => _reported = false;

    public void Update(IntPtr hwnd)
    {
        var now = query(hwnd);
        if (_reported && now == _last)
        {
            return;
        }

        _reported = true;
        _last = now;
        changed(now);
    }
}
