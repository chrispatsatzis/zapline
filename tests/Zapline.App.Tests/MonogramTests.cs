using Avalonia.Media;
using Zapline.App.Controls;

namespace Zapline.App.Tests;

public sealed class MonogramTests
{
    [Theory]
    [InlineData("UK: BBC One HD", "BO")]
    [InlineData("UK| SKY SPORTS MAIN EVENT", "SS")]
    [InlineData("#### PRIME ᴿᴬᵂ ⁶⁰ᶠᵖˢ #####", "P")]
    [InlineData("5 USA", "5U")]
    [InlineData("[UK] BBC One", "BO")]
    [InlineData("(UK) BBC One", "BO")]
    [InlineData("", "?")]
    [InlineData("ñandu tv", "ÑT")]
    public void Initials(string name, string expected) => Assert.Equal(expected, Monogram.For(name).Initials);

    [Fact]
    public void Color_IsDeterministic() => Assert.Equal(Monogram.For("BBC One").Color, Monogram.For("BBC One").Color);

    [Fact]
    public void Color_IgnoresCountryPrefix()
    {
        var expected = Monogram.For("BBC One").Color;
        Assert.Equal(expected, Monogram.For("UK: BBC One").Color);
        Assert.Equal(expected, Monogram.For("US| BBC One").Color);
        Assert.Equal(expected, Monogram.For("[UK] BBC One").Color);
    }

    [Fact]
    public void CombiningMarks_StayInsideWords()
    {
        // "e" + combining acute (decomposed): one word, not split at the mark.
        Assert.Equal("CT", Monogram.For("Cafe\u0301 TV").Initials);
        Assert.Equal("\u0915", Monogram.For("\u0915\u093E").Initials); // Devanagari KA + vowel sign AA (spacing combining mark)
    }

    [Fact]
    public void AllPaletteColors_MeetAAWithWhiteText()
    {
        foreach (var c in Monogram.Palette)
        {
            Assert.True(Contrast(Colors.White, c) >= 4.5, $"{c} is {Contrast(Colors.White, c):F2}:1");
        }
    }

    private static double Contrast(Color a, Color b)
    {
        static double L(Color c)
        {
            static double Ch(byte v)
            {
                var s = v / 255.0;
                return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }

            return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
        }

        var (l1, l2) = (L(a), L(b));
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }
}
