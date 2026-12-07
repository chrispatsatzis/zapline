using Zapline.Player.Errors;
using Zapline.Player.Mpv;

namespace Zapline.Player.Tests.Errors;

public sealed class PlaybackErrorClassifierTests
{
    private static readonly MpvEndFile LoadFailed = new(MpvEndFileReason.Error, MpvError.LoadingFailed);

    [Theory]
    [InlineData(401, PlaybackErrorKind.ProviderRefused)]
    [InlineData(403, PlaybackErrorKind.ProviderRefused)]
    [InlineData(429, PlaybackErrorKind.ProviderRefused)]
    [InlineData(404, PlaybackErrorKind.NotFound)]
    [InlineData(410, PlaybackErrorKind.NotFound)]
    [InlineData(500, PlaybackErrorKind.ServerNotResponding)]
    [InlineData(503, PlaybackErrorKind.ServerNotResponding)]
    public void Http_status_wins(int status, PlaybackErrorKind expected) =>
        Assert.Equal(expected, PlaybackErrorClassifier.Classify(new NetworkError(status, false), LoadFailed));

    [Fact]
    public void Timeout_is_server_not_responding() =>
        Assert.Equal(PlaybackErrorKind.ServerNotResponding, PlaybackErrorClassifier.Classify(new NetworkError(null, true), null));

    [Fact]
    public void Unknown_format_is_unsupported_stream() =>
        Assert.Equal(PlaybackErrorKind.UnsupportedStream,
            PlaybackErrorClassifier.Classify(null, new MpvEndFile(MpvEndFileReason.Error, MpvError.UnknownFormat)));

    [Fact]
    public void Nothing_to_play_is_unsupported_stream() =>
        Assert.Equal(PlaybackErrorKind.UnsupportedStream,
            PlaybackErrorClassifier.Classify(null, new MpvEndFile(MpvEndFileReason.Error, MpvError.NothingToPlay)));

    [Fact]
    public void Eof_without_network_info_is_stream_ended() =>
        Assert.Equal(PlaybackErrorKind.StreamEnded,
            PlaybackErrorClassifier.Classify(null, new MpvEndFile(MpvEndFileReason.Eof, 0)));

    [Fact]
    public void Loading_failed_without_network_info_is_server_not_responding() =>
        Assert.Equal(PlaybackErrorKind.ServerNotResponding, PlaybackErrorClassifier.Classify(null, LoadFailed));

    [Fact]
    public void Nothing_known_is_unknown() =>
        Assert.Equal(PlaybackErrorKind.Unknown,
            PlaybackErrorClassifier.Classify(null, new MpvEndFile(MpvEndFileReason.Error, MpvError.Generic)));

    [Fact]
    public void Every_kind_has_a_message()
    {
        foreach (var kind in Enum.GetValues<PlaybackErrorKind>())
        {
            Assert.False(string.IsNullOrWhiteSpace(PlaybackErrorClassifier.Message(kind)));
        }

        Assert.Equal("Provider refused the stream (account or connection limit)",
            PlaybackErrorClassifier.Message(PlaybackErrorKind.ProviderRefused));
        Assert.Equal("This channel isn't broadcasting right now \u2014 your provider is sending a placeholder.",
            PlaybackErrorClassifier.Message(PlaybackErrorKind.OffAir));
    }
}
