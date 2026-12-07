using Zapline.Core.Library;

namespace Zapline.Core.Tests;

public sealed class ResumeRulesTests
{
    [Theory]
    [InlineData(30, 1000.0, false)]
    [InlineData(31, 1000.0, true)]
    [InlineData(899, 1000.0, true)]
    [InlineData(900, 1000.0, false)]
    [InlineData(500, null, true)]
    public void OffersResume_OnlyBetween30sAnd90Percent(double position, double? duration, bool expected) =>
        Assert.Equal(expected, ResumeRules.OffersResume(position, duration));

    [Theory]
    [InlineData(900, 1000.0, true)]
    [InlineData(899.9, 1000.0, false)]
    [InlineData(5000, null, false)]
    [InlineData(10, 0.0, false)]
    public void IsWatched_At90Percent(double position, double? duration, bool expected) =>
        Assert.Equal(expected, ResumeRules.IsWatched(position, duration));

    [Theory]
    [InlineData(3725, "1:02:05")]
    [InlineData(65, "1:05")]
    [InlineData(0, "0:00")]
    public void Clock_FormatsLikeAPlayer(double seconds, string expected) => Assert.Equal(expected, ResumeRules.Clock(seconds));
}
