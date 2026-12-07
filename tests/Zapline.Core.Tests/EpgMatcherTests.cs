using Zapline.Core.Epg;

namespace Zapline.Core.Tests;

public sealed class EpgMatcherTests
{
    /// <summary>A matcher fed the way <c>EpgMap.Compute</c> feeds it: every name key of every guide channel.</summary>
    private static EpgMatcher Guide(params (string Id, string Name)[] channels)
    {
        var matcher = new EpgMatcher();
        foreach (var (id, name) in channels)
        {
            matcher.AddChannel(id);
            foreach (var key in EpgNames.Keys(name))
            {
                matcher.AddName(key, id, 5);
            }
        }

        return matcher;
    }

    [Theory]
    [InlineData("UK: BBC One HD", "uk.bbc1", true)]   // same prefix: the full key hits
    [InlineData("BBC One", "uk.bbc1", true)]          // the catalog side has no explicit prefix
    [InlineData("FR: BBC One", null, false)]          // a different explicit prefix: the stripped key must not match across countries
    [InlineData("DE| BBC One FHD", null, false)]
    public void StrippedPrefixFallback_NeverCrossesCountries(string catalogName, string? expected, bool matches)
    {
        var matcher = Guide(("uk.bbc1", "UK: BBC One"));

        Assert.Equal(matches ? expected : null, matcher.Match(null, catalogName));
    }

    [Fact]
    public void UnprefixedGuideName_MatchesAnyPrefixedCatalogName()
    {
        var matcher = Guide(("bbc1", "BBC One"));

        Assert.Equal("bbc1", matcher.Match(null, "UK: BBC One"));
        Assert.Equal("bbc1", matcher.Match(null, "FR: BBC One"));
    }

    [Fact]
    public void IdMatch_IsNotAffectedByPrefixes() =>
        Assert.Equal("uk.bbc1", Guide(("uk.bbc1", "UK: BBC One")).Match("uk.bbc1", "FR: Whatever"));
}
