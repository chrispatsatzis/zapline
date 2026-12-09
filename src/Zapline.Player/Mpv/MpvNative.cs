using System.Runtime.InteropServices;

namespace Zapline.Player.Mpv;

internal static unsafe partial class MpvNative
{
    private const string Lib = MpvLibrary.ImportName;

    // Before the first import: off Windows the file isn't called libmpv-2, so MpvLibrary resolves it.
    static MpvNative() => MpvLibrary.Register();

    [LibraryImport(Lib)] public static partial MpvHandle mpv_create();
    [LibraryImport(Lib)] public static partial ulong mpv_client_api_version();
    [LibraryImport(Lib)] public static partial int mpv_initialize(MpvHandle ctx);
    [LibraryImport(Lib)] public static partial void mpv_terminate_destroy(IntPtr ctx);
    [LibraryImport(Lib)] public static partial void mpv_wakeup(MpvHandle ctx);
    [LibraryImport(Lib)] public static partial IntPtr mpv_wait_event(MpvHandle ctx, double timeout);
    [LibraryImport(Lib)] public static partial void mpv_free(IntPtr data);
    [LibraryImport(Lib)] public static partial IntPtr mpv_error_string(int error);
    [LibraryImport(Lib)] public static partial int mpv_command(MpvHandle ctx, IntPtr* args);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mpv_set_option_string(MpvHandle ctx, string name, string data);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mpv_set_property_string(MpvHandle ctx, string name, string data);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial IntPtr mpv_get_property_string(MpvHandle ctx, string name);

    [LibraryImport(Lib, EntryPoint = "mpv_get_property", StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mpv_get_property_double(MpvHandle ctx, string name, MpvFormat format, out double data);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mpv_observe_property(MpvHandle ctx, ulong replyUserdata, string name, MpvFormat format);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int mpv_request_log_messages(MpvHandle ctx, string minLevel);

    [LibraryImport(Lib)] public static partial int mpv_render_context_create(IntPtr* res, MpvHandle mpv, MpvRenderParam* parameters);
    [LibraryImport(Lib)] public static partial void mpv_render_context_set_update_callback(IntPtr ctx, IntPtr callback, IntPtr callbackCtx);
    [LibraryImport(Lib)] public static partial ulong mpv_render_context_update(IntPtr ctx);
    [LibraryImport(Lib)] public static partial int mpv_render_context_render(IntPtr ctx, MpvRenderParam* parameters);
    [LibraryImport(Lib)] public static partial void mpv_render_context_report_swap(IntPtr ctx);
    [LibraryImport(Lib)] public static partial void mpv_render_context_free(IntPtr ctx);

    public static string ErrorString(int code)
    {
        try
        {
            return Marshal.PtrToStringUTF8(mpv_error_string(code)) ?? "unknown error";
        }
        catch (DllNotFoundException)
        {
            return "libmpv not loaded";
        }
    }
}
