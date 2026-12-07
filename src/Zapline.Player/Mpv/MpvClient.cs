using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Zapline.Player.Mpv;

/// <summary>
/// Owns one mpv handle and a dedicated event thread. All events are raised on that thread;
/// subscribers must not block it and must never call <see cref="Dispose"/> from a handler.
/// Never call <see cref="Dispose"/> while holding a lock that a handler may take: Dispose joins the event thread.
/// Free any <see cref="MpvRenderContext"/> created on this client before disposing it.
/// </summary>
public sealed class MpvClient : IDisposable
{
    private readonly Thread _eventThread;
    private readonly MpvHandle _handle;
    private volatile bool _disposing;
    private int _disposed;

    /// <summary>Raised when mpv starts loading a playlist entry; the argument is its playlist entry id.</summary>
    public event Action<long>? StartFile;
    public event Action? FileLoaded;
    public event Action? PlaybackRestart;
    public event Action<MpvEndFile>? EndFile;
    public event Action<string, object?>? PropertyChanged;
    public event Action<MpvLogMessage>? LogMessage;

    /// <summary>Raised when mpv shuts the core down on its own (not during <see cref="Dispose"/>).</summary>
    public event Action? Shutdown;

    public MpvClient(IReadOnlyDictionary<string, string> options, string logLevel = "warn")
    {
        var handle = MpvNative.mpv_create();
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new MpvException("create", MpvError.Generic);
        }

        _handle = handle;
        try
        {
            foreach (var (name, value) in options)
            {
                Check(MpvNative.mpv_set_option_string(_handle, name, value), $"set option {name}={value}");
            }

            Check(MpvNative.mpv_request_log_messages(_handle, logLevel), "request_log_messages");
            Check(MpvNative.mpv_initialize(_handle), "initialize");

            _eventThread = new Thread(EventLoop) { IsBackground = true, Name = "mpv-events" };
            _eventThread.Start();
        }
        catch
        {
            _handle.Dispose();
            throw;
        }
    }

    internal MpvHandle Handle => _handle;

    public void Command(params string[] args)
    {
        ValidateArgs(args);
        Check(TryCommand(args), $"command {args[0]}");
    }

    private static void ValidateArgs(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 0)
        {
            throw new ArgumentException("A command needs at least one argument.", nameof(args));
        }

        foreach (var arg in args)
        {
            ArgumentNullException.ThrowIfNull(arg, nameof(args));
        }
    }

    public unsafe int TryCommand(params string[] args)
    {
        ValidateArgs(args);
        var pointers = new IntPtr[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                pointers[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            }

            fixed (IntPtr* p = pointers)
            {
                return MpvNative.mpv_command(_handle, p);
            }
        }
        finally
        {
            foreach (var pointer in pointers)
            {
                if (pointer != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(pointer);
                }
            }
        }
    }

    public int TrySetProperty(string name, string value) => MpvNative.mpv_set_property_string(_handle, name, value);

    public string? GetString(string name)
    {
        var pointer = MpvNative.mpv_get_property_string(_handle, name);
        if (pointer == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(pointer);
        }
        finally
        {
            MpvNative.mpv_free(pointer);
        }
    }

    public double? GetDouble(string name) =>
        MpvNative.mpv_get_property_double(_handle, name, MpvFormat.Double, out var value) >= 0 ? value : null;

    public void Observe(string name, MpvFormat format) =>
        Check(MpvNative.mpv_observe_property(_handle, 0, name, format), $"observe {name}");

    public void Dispose()
    {
        if (Environment.CurrentManagedThreadId == _eventThread.ManagedThreadId)
        {
            throw new InvalidOperationException("MpvClient.Dispose must not be called from an mpv event handler.");
        }

        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _disposing = true;
        MpvNative.mpv_wakeup(_handle);
        _eventThread.Join();
        _handle.Dispose();
    }

    private static void Check(int result, string operation)
    {
        if (result < 0)
        {
            throw new MpvException(operation, result);
        }
    }

    private unsafe void EventLoop()
    {
        while (!_disposing)
        {
            var ev = (MpvEventNative*)MpvNative.mpv_wait_event(_handle, -1);
            if (_disposing)
            {
                break;
            }

            if (ev->EventId == MpvEventId.Shutdown)
            {
                try
                {
                    Shutdown?.Invoke();
                }
                catch (Exception ex)
                {
                    Trace.TraceError($"mpv shutdown handler failed: {ex}");
                }

                break;
            }

            try
            {
                Dispatch(ev);
            }
            catch (Exception ex)
            {
                // A throwing subscriber must not kill the event loop. Real logging arrives in M5.
                Trace.TraceError($"mpv event handler failed for {ev->EventId}: {ex}");
            }
        }
    }

    private unsafe void Dispatch(MpvEventNative* ev)
    {
        switch (ev->EventId)
        {
            case MpvEventId.StartFile:
                StartFile?.Invoke(((MpvEventStartFileNative*)ev->Data)->PlaylistEntryId);
                break;
            case MpvEventId.FileLoaded:
                FileLoaded?.Invoke();
                break;
            case MpvEventId.PlaybackRestart:
                PlaybackRestart?.Invoke();
                break;
            case MpvEventId.EndFile:
                var end = (MpvEventEndFileNative*)ev->Data;
                EndFile?.Invoke(new MpvEndFile(
                    (MpvEndFileReason)end->Reason, end->Error, end->PlaylistEntryId, end->PlaylistInsertId, end->PlaylistInsertNumEntries));
                break;
            case MpvEventId.PropertyChange:
                var property = (MpvEventPropertyNative*)ev->Data;
                PropertyChanged?.Invoke(Utf8(property->Name), ReadValue(property->Format, property->Data));
                break;
            case MpvEventId.LogMessage:
                var log = (MpvEventLogMessageNative*)ev->Data;
                LogMessage?.Invoke(new MpvLogMessage(Utf8(log->Prefix), Utf8(log->Level), Utf8(log->Text).TrimEnd('\n')));
                break;
        }
    }

    private static string Utf8(IntPtr pointer) => Marshal.PtrToStringUTF8(pointer) ?? string.Empty;

    private static unsafe object? ReadValue(MpvFormat format, IntPtr data)
    {
        if (data == IntPtr.Zero)
        {
            return null;
        }

        return format switch
        {
            MpvFormat.Double => *(double*)data,
            MpvFormat.Flag => *(int*)data != 0,
            MpvFormat.Int64 => *(long*)data,
            MpvFormat.String => Marshal.PtrToStringUTF8(*(IntPtr*)data),
            _ => null,
        };
    }
}
