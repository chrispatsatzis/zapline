using Zapline.Player.Mpv;

namespace Zapline.Player.Tests.Mpv;

public sealed class MpvOptionListTests
{
    [Theory]
    [InlineData("no", "%2%no")]
    [InlineData("Zapline/1.0 (Windows, test)", "%27%Zapline/1.0 (Windows, test)")]
    [InlineData("Ζάπ", "%6%Ζάπ")]
    [InlineData("", "%0%")]
    public void Escape_prefixes_utf8_byte_length(string value, string expected) =>
        Assert.Equal(expected, MpvOptionList.Escape(value));

    [Fact]
    public void Build_joins_escaped_pairs_with_commas()
    {
        KeyValuePair<string, string>[] options = [new("a", "1"), new("b", "x,y")];

        Assert.Equal("a=%1%1,b=%3%x,y", MpvOptionList.Build(options));
    }
}
