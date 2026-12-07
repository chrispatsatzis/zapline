using Microsoft.Win32.SafeHandles;

namespace Zapline.Player.Mpv;

/// <summary>
/// Owns an mpv_handle. P/Invoke stubs ref-count it, so destroy runs exactly once, after in-flight calls finish,
/// and calls after disposal throw <see cref="ObjectDisposedException"/> instead of crashing natively.
/// </summary>
internal sealed class MpvHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
{
    protected override bool ReleaseHandle()
    {
        MpvNative.mpv_terminate_destroy(handle);
        return true;
    }
}
