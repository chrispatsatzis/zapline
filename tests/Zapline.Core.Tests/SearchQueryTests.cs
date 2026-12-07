using Zapline.Core.Search;

namespace Zapline.Core.Tests;

public sealed class SearchQueryTests
{
    [Fact]
    public void Tokens_FoldAndSplitOnNonWordCharacters() =>
        Assert.Equal(["bbc", "one", "hd"], SearchQuery.Tokens("  BBC   One | HD "));

    [Fact]
    public void Tokens_AreCappedAndDistinct() =>
        Assert.Equal(8, SearchQuery.Tokens("a b c d e f g h i j a b").Count);

    [Fact]
    public void Match_QuotesEveryTokenWithAPrefixWildcard() =>
        Assert.Equal("\"foo\"* \"ba\"\"r\"*", SearchQuery.Match(["foo", "ba\"r"]));

    [Theory]
    [InlineData("a", false)]
    [InlineData("ab", true)]
    [InlineData("  ", false)]
    [InlineData("\"\"", false)]
    [InlineData("é", false)]
    [InlineData("tv", true)]
    [InlineData("a b", false)]
    [InlineData("a bc", true)]
    public void IsSearchable_NeedsTwoCharactersAndAToken(string input, bool expected) =>
        Assert.Equal(expected, SearchQuery.IsSearchable(input));
}
