using Zapline.Core.Models;

namespace Zapline.Core.Tests;

public sealed class ChannelNamesTests
{
    [Theory]
    [InlineData("## ENTERTAINMENT ᴴᴰ/ᴿᴬᵂ ⁶⁰ᶠᵖˢ ##")]
    [InlineData("##### 4K ᵁᴴᴰ ³⁸⁴⁰ᴾ #####")]
    [InlineData("####### MAGENTA FILME 4K #######")]
    [InlineData("#### DE PREMIUM PLAY PPV 4K ####")]
    [InlineData("## COSMOTE FILM 24/7 ᵛᴵᴾ ##")]
    [InlineData("  ## padded ##  ")]
    [InlineData("##x##")]
    [InlineData("====== SPORTS ======")]
    [InlineData("===== SPORTS =====")]
    [InlineData("--- NEWS ---")]
    [InlineData("*** KIDS ***")]
    [InlineData("★★★ PREMIUM ★★★")]
    [InlineData("─── MOVIES ───")]
    [InlineData("••• MUSIC •••")]
    [InlineData("=-=-= MIXED =-=-=")]
    [InlineData("-----")]
    public void Separators_AreDetected(string name) => Assert.True(ChannelNames.IsSeparator(name));

    [Theory]
    [InlineData("#1 Hits")]
    [InlineData("Channel #5")]
    [InlineData("## Only at the start")]
    [InlineData("Only at the end ##")]
    [InlineData("# One # ")]
    [InlineData("#Solo#")]
    [InlineData("== Two ==")]
    [InlineData("-- Two --")]
    [InlineData("==== Left only")]
    [InlineData("Right only ====")]
    [InlineData("Sky Sports - 1 ---")]
    [InlineData("24/7 - Movies")]
    [InlineData("BBC One")]
    [InlineData("HBO ##")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void RealChannels_AreNotSeparators(string? name) => Assert.False(ChannelNames.IsSeparator(name));
}
