using Zapline.Core.Epg;

namespace Zapline.Core.Tests;

public sealed class EpgNamesTests
{
    [Theory]
    [InlineData("BBC One HD", "bbc one")]
    [InlineData("BBC One FHD", "bbc one")]
    [InlineData("BBC ONE UHD 4K", "bbc one")]
    [InlineData("UK: BBC One ᵁᴴᴰ ³⁸⁴⁰ᴾ", "uk bbc one")]
    [InlineData("UK| BBC ONE ᴿᴬᵂ ⁶⁰ᶠᵖˢ", "uk bbc one")]
    [InlineData("BBC One +1", "bbc one +1")]
    [InlineData("Ελληνική Τηλεόραση", "ελληνικη τηλεοραση")]
    [InlineData("TF1 (HEVC)", "tf1")]
    [InlineData("Travel & Living", "travel living")]
    [InlineData("  Das   Erste  ", "das erste")]
    [InlineData("DE| Das Erste ᴴᴰ", "de das erste")]
    [InlineData("BBC One H.264", "bbc one")]
    [InlineData("BBC One H.265", "bbc one")]
    [InlineData("BBC One x264", "bbc one")]
    [InlineData("BBC One HD+", "bbc one")]
    [InlineData("BBC One FHD+", "bbc one")]
    [InlineData("BBC One 60 FPS", "bbc one")]
    [InlineData("BBC One 1080p50", "bbc one")]
    [InlineData("Eurosport 1", "eurosport 1")]
    [InlineData("Sport 60", "sport 60")]
    [InlineData("", "")]
    public void Normalize(string name, string expected) => Assert.Equal(expected, EpgNames.Normalize(name));

    [Theory]
    [InlineData("UK: BBC One HD", "uk bbc one|bbc one")]
    [InlineData("|UK| BBC One", "uk bbc one|bbc one")]
    [InlineData("[DE] Das Erste", "de das erste|das erste")]
    [InlineData("(FR) TF1", "fr tf1|tf1")]
    [InlineData("US | CNN", "us cnn|cnn")]
    [InlineData("BBC One", "bbc one")]
    [InlineData("UK:", "uk")]
    [InlineData("┃UK┃ BBC One", "uk bbc one|bbc one")]
    [InlineData("UK - BBC One", "uk bbc one|bbc one")]
    [InlineData("UK – BBC One", "uk bbc one|bbc one")]
    [InlineData("UK ➜ BBC One", "uk bbc one|bbc one")]
    [InlineData("UK • BBC One", "uk bbc one|bbc one")]
    [InlineData("DE| Das Erste ᴴᴰ", "de das erste|das erste")]
    [InlineData("BBC-1", "bbc 1")]
    public void Keys_FullFirst_ThenWithoutTheCountryPrefix(string name, string expected) =>
        Assert.Equal(expected, string.Join('|', EpgNames.Keys(name)));
}
