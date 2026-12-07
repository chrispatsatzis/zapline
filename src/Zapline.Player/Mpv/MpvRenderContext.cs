using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Zapline.Player.Mpv;

/// <summary>
/// mpv OpenGL render API wrapper. Create, render and dispose only while the target GL context is current.
/// The update callback fires on an mpv thread; it must only schedule a redraw.
/// <para>
/// Holds a reference on the client's mpv handle for its whole lifetime, so the core cannot be destroyed
/// (mpv_terminate_destroy) while this render context exists, as render.h requires.
/// </para>
/// </summary>
public sealed unsafe class MpvRenderContext : IDisposable
{
    private readonly Func<string, IntPtr> _getProcAddress;
    private readonly Action _onUpdate;
    private readonly MpvHandle _handle;
    private GCHandle _self;
    private IntPtr _ctx;

    public MpvRenderContext(MpvClient client, Func<string, IntPtr> getProcAddress, Action onUpdate)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(getProcAddress);
        ArgumentNullException.ThrowIfNull(onUpdate);
        _getProcAddress = getProcAddress;
        _onUpdate = onUpdate;
        _handle = client.Handle;

        // Throws ObjectDisposedException if the client is already disposed.
        var added = false;
        _handle.DangerousAddRef(ref added);

        _self = GCHandle.Alloc(this);
        var apiType = Marshal.StringToCoTaskMemUTF8("opengl");
        try
        {
            var init = new MpvOpenGlInitParams
            {
                GetProcAddress = (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr>)&GetProcAddressThunk,
                GetProcAddressCtx = GCHandle.ToIntPtr(_self),
            };
            var parameters = stackalloc MpvRenderParam[3];
            parameters[0] = new MpvRenderParam(MpvRenderParamType.ApiType, apiType);
            parameters[1] = new MpvRenderParam(MpvRenderParamType.OpenGlInitParams, (IntPtr)(&init));
            parameters[2] = default;

            IntPtr ctx = IntPtr.Zero;
            var result = MpvNative.mpv_render_context_create(&ctx, _handle, parameters);
            if (result < 0)
            {
                throw new MpvException("render_context_create", result);
            }

            _ctx = ctx;
        }
        catch
        {
            _self.Free();
            if (added)
            {
                _handle.DangerousRelease();
            }

            throw;
        }
        finally
        {
            Marshal.FreeCoTaskMem(apiType);
        }

        MpvNative.mpv_render_context_set_update_callback(
            _ctx, (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, void>)&UpdateThunk, GCHandle.ToIntPtr(_self));
    }

    public void Render(int framebuffer, int width, int height, bool flipY)
    {
        if (_ctx == IntPtr.Zero || width <= 0 || height <= 0)
        {
            return;
        }

        MpvNative.mpv_render_context_update(_ctx);
        var fbo = new MpvOpenGlFbo { Fbo = framebuffer, W = width, H = height, InternalFormat = 0 };
        var flip = flipY ? 1 : 0;
        var parameters = stackalloc MpvRenderParam[3];
        parameters[0] = new MpvRenderParam(MpvRenderParamType.OpenGlFbo, (IntPtr)(&fbo));
        parameters[1] = new MpvRenderParam(MpvRenderParamType.FlipY, (IntPtr)(&flip));
        parameters[2] = default;
        MpvNative.mpv_render_context_render(_ctx, parameters);
    }

    /// <summary>
    /// Tells mpv a rendered frame was handed to the display (mpv_render_context_report_swap): its display-sync timing
    /// (vsync interval, jitter, mistimed frames) is estimated from these. Call right after <see cref="Render"/>, on the same thread.
    /// </summary>
    public void ReportSwap()
    {
        if (_ctx != IntPtr.Zero)
        {
            MpvNative.mpv_render_context_report_swap(_ctx);
        }
    }

    public void Dispose()
    {
        if (_ctx == IntPtr.Zero)
        {
            return;
        }

        MpvNative.mpv_render_context_set_update_callback(_ctx, IntPtr.Zero, IntPtr.Zero);
        MpvNative.mpv_render_context_free(_ctx);
        _ctx = IntPtr.Zero;
        _self.Free();

        // Last: only now may the core be destroyed.
        _handle.DangerousRelease();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static IntPtr GetProcAddressThunk(IntPtr ctx, IntPtr name)
    {
        try
        {
            var self = (MpvRenderContext)GCHandle.FromIntPtr(ctx).Target!;
            return self._getProcAddress(Marshal.PtrToStringUTF8(name)!);
        }
        catch
        {
            return IntPtr.Zero; // Exceptions must not cross into native code.
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void UpdateThunk(IntPtr ctx)
    {
        try
        {
            ((MpvRenderContext)GCHandle.FromIntPtr(ctx).Target!)._onUpdate();
        }
        catch
        {
            // Exceptions must not cross into native code.
        }
    }
}
