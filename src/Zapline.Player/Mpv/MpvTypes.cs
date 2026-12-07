using System.Runtime.InteropServices;

namespace Zapline.Player.Mpv;

public enum MpvFormat
{
    None = 0,
    String = 1,
    OsdString = 2,
    Flag = 3,
    Int64 = 4,
    Double = 5,
    Node = 6,
}

public enum MpvEventId
{
    None = 0,
    Shutdown = 1,
    LogMessage = 2,
    GetPropertyReply = 3,
    SetPropertyReply = 4,
    CommandReply = 5,
    StartFile = 6,
    EndFile = 7,
    FileLoaded = 8,
    Idle = 11,
    Tick = 14,
    ClientMessage = 16,
    VideoReconfig = 17,
    AudioReconfig = 18,
    Seek = 20,
    PlaybackRestart = 21,
    PropertyChange = 22,
    QueueOverflow = 24,
    Hook = 25,
}

public enum MpvEndFileReason
{
    Eof = 0,
    Stop = 2,
    Quit = 3,
    Error = 4,
    Redirect = 5,
}

/// <summary>mpv_error codes used by Zapline (client.h).</summary>
public static class MpvError
{
    public const int Success = 0;
    public const int LoadingFailed = -13;
    public const int NothingToPlay = -16;
    public const int UnknownFormat = -17;
    public const int Generic = -20;
}

/// <param name="PlaylistEntryId">mpv's id for the playlist entry that ended; matches the id of its START_FILE.</param>
/// <param name="PlaylistInsertId">For <see cref="MpvEndFileReason.Redirect"/>: id of the first entry mpv inserted in its place.</param>
/// <param name="PlaylistInsertNumEntries">For <see cref="MpvEndFileReason.Redirect"/>: how many entries were inserted.</param>
public readonly record struct MpvEndFile(
    MpvEndFileReason Reason,
    int Error,
    long PlaylistEntryId = 0,
    long PlaylistInsertId = 0,
    int PlaylistInsertNumEntries = 0);

public readonly record struct MpvLogMessage(string Prefix, string Level, string Text);

public sealed class MpvException(string operation, int code)
    : Exception($"mpv {operation} failed: {MpvNative.ErrorString(code)} ({code})")
{
    public int Code { get; } = code;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventNative
{
    public MpvEventId EventId;
    public int Error;
    public ulong ReplyUserdata;
    public IntPtr Data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventStartFileNative
{
    public long PlaylistEntryId;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventEndFileNative
{
    public int Reason;
    public int Error;
    public long PlaylistEntryId;
    public long PlaylistInsertId;
    public int PlaylistInsertNumEntries;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventPropertyNative
{
    public IntPtr Name;
    public MpvFormat Format;
    public IntPtr Data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventLogMessageNative
{
    public IntPtr Prefix;
    public IntPtr Level;
    public IntPtr Text;
    public int LogLevel;
}

internal enum MpvRenderParamType
{
    Invalid = 0,
    ApiType = 1,
    OpenGlInitParams = 2,
    OpenGlFbo = 3,
    FlipY = 4,
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvRenderParam(MpvRenderParamType type, IntPtr data)
{
    public MpvRenderParamType Type = type;
    public IntPtr Data = data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvOpenGlInitParams
{
    public IntPtr GetProcAddress;
    public IntPtr GetProcAddressCtx;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvOpenGlFbo
{
    public int Fbo;
    public int W;
    public int H;
    public int InternalFormat;
}
