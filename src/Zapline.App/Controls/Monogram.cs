using System.Globalization;
using System.Text;
using Avalonia.Media;

namespace Zapline.App.Controls;

/// <summary>
/// Spec §4.8 fallback tile: up to two initials on a color derived from the name hash. Country prefixes
/// ("UK:", "US|"), decoration ("####") and super/subscript "RAW 60fps" marks are ignored.
/// </summary>
public static class Monogram
{
    /// <summary>Muted, distinct hues; each gives white text ≥ 4.5:1.</summary>
    public static readonly Color[] Palette =
    [
        Color.Parse("#3B5BA9"), Color.Parse("#6B4FA0"), Color.Parse("#8A3F7A"), Color.Parse("#A33D4F"),
        Color.Parse("#985020"), Color.Parse("#6E6020"), Color.Parse("#4A6E2F"), Color.Parse("#2E6E54"),
        Color.Parse("#296A78"), Color.Parse("#3D5F8F"), Color.Parse("#5B5F97"), Color.Parse("#7B4E8E"),
    ];

    public static (string Initials, Color Color) For(string? name)
    {
        var words = Words(name ?? "");
        var initials = words.Count switch
        {
            0 => "?",
            1 => First(words[0]),
            _ => First(words[0]) + First(words[1]),
        };

        // Hash the display words, not the raw name, so "UK: BBC One" and "US: BBC One" share a colour.
        uint hash = 2166136261;
        foreach (var ch in string.Join(' ', words))
        {
            hash = (hash ^ ch) * 16777619;
        }

        return (initials, Palette[hash % (uint)Palette.Length]);
    }

    private static List<string> Words(string name)
    {
        var text = name.TrimStart();
        if (text.Length > 0 && text[0] is '[' or '(')
        {
            var close = text.IndexOf(text[0] == '[' ? ']' : ')');
            if (close is > 1 and <= 6)
            {
                text = text[(close + 1)..]; // "[UK] ", "(UK) "
            }
        }

        var sep = text.IndexOfAny([':', '|']);
        if (sep is > 0 and <= 4)
        {
            text = text[(sep + 1)..]; // "UK: ", "US| "
        }

        var words = new List<string>();
        var current = new StringBuilder();
        foreach (var ch in text.Normalize(NormalizationForm.FormC))
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            var isWordChar = (char.IsLetterOrDigit(ch) || cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark) && cat is not UnicodeCategory.ModifierLetter && ch is not (>= '\u1D00' and <= '\u1DBF');
            if (isWordChar)
            {
                current.Append(ch);
            }
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            words.Add(current.ToString());
        }

        return words;
    }

    private static string First(string word) => char.ToUpperInvariant(word[0]).ToString();
}
