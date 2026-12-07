using Zapline.Player.Mpv;

namespace Zapline.Player.Errors;

public enum PlaybackErrorKind
{
    ProviderRefused,
    NotFound,
    ServerNotResponding,
    UnsupportedStream,
    StreamEnded,

    /// <summary>A live channel whose provider serves a short finished placeholder clip instead of a broadcast.</summary>
    OffAir,
    Unknown,
}

public static class PlaybackErrorClassifier
{
    public static PlaybackErrorKind Classify(NetworkError? network, MpvEndFile? end)
    {
        switch (network?.HttpStatus)
        {
            case 401 or 403:
                return PlaybackErrorKind.ProviderRefused;
            case 404 or 410:
                return PlaybackErrorKind.NotFound;
            case >= 500:
                return PlaybackErrorKind.ServerNotResponding;
            case >= 400:
                return PlaybackErrorKind.ProviderRefused;
        }

        if (network is { TimedOut: true })
        {
            return PlaybackErrorKind.ServerNotResponding;
        }

        return end switch
        {
            { Error: MpvError.UnknownFormat or MpvError.NothingToPlay } => PlaybackErrorKind.UnsupportedStream,
            { Reason: MpvEndFileReason.Eof } => PlaybackErrorKind.StreamEnded,
            { Error: MpvError.LoadingFailed } => PlaybackErrorKind.ServerNotResponding,
            _ => PlaybackErrorKind.Unknown,
        };
    }

    public static string Message(PlaybackErrorKind kind) => kind switch
    {
        PlaybackErrorKind.ProviderRefused => "Provider refused the stream (account or connection limit)",
        PlaybackErrorKind.NotFound => "Stream not found",
        PlaybackErrorKind.ServerNotResponding => "Server not responding",
        PlaybackErrorKind.UnsupportedStream => "Unsupported or corrupt stream",
        PlaybackErrorKind.StreamEnded => "The stream stopped unexpectedly",
        PlaybackErrorKind.OffAir => "This channel isn't broadcasting right now \u2014 your provider is sending a placeholder.",
        _ => "Couldn't play this stream",
    };
}
