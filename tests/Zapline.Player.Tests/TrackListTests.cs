namespace Zapline.Player.Tests;

public sealed class TrackListTests
{
    private const string Json = """
        [{"id":1,"type":"video","src-id":0,"image":false,"albumart":false,"default":true,"forced":false,"external":false,"selected":true,"codec":"h264"},
         {"id":1,"type":"audio","src-id":1,"lang":"eng","title":"Surround","default":true,"external":false,"selected":true,"codec":"ac3","demux-channel-count":6},
         {"id":2,"type":"audio","src-id":2,"lang":"ger","default":false,"external":false,"selected":false,"codec":"aac","demux-channel-count":2},
         {"id":1,"type":"sub","src-id":3,"lang":"fre","default":false,"forced":false,"external":false,"selected":false,"codec":"subrip"},
         {"id":2,"type":"sub","src-id":4,"title":"Signs","default":false,"external":true,"selected":true,"codec":"ass"}]
        """;

    [Fact]
    public void Parses_audio_and_subtitles_only()
    {
        var tracks = TrackList.Parse(Json);
        Assert.Equal(["Audio:1:True", "Audio:2:False", "Subtitle:1:False", "Subtitle:2:True"], tracks.Select(t => $"{t.Kind}:{t.Id}:{t.IsSelected}"));
        Assert.Equal("English · Surround · AC3 5.1", tracks[0].Label);
        Assert.Equal("German · AAC stereo", tracks[1].Label);
        Assert.Equal("French · SUBRIP", tracks[2].Label);
        Assert.Equal("Signs · ASS", tracks[3].Label);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"id\":1}")]
    public void Garbage_is_an_empty_list(string? json) => Assert.Empty(TrackList.Parse(json));

    [Fact]
    public void Unknown_language_falls_back_to_the_code_then_the_number()
    {
        var tracks = TrackList.Parse("""[{"id":3,"type":"audio","lang":"xyz"},{"id":4,"type":"audio"}]""");
        Assert.Equal(["xyz", "Track 4"], tracks.Select(t => t.Label));
    }
}
