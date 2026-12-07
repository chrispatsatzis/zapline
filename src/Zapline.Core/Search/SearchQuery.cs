using System.Text;
using Zapline.Core.Storage;

namespace Zapline.Core.Search;

/// <summary>
/// Spec §6.8 query building. Input is folded like <c>search_name</c>, split into word tokens, and each token is
/// double-quoted (embedded quotes doubled) with a prefix wildcard, so FTS5 syntax in user input (NEAR, AND, -, *, ^, quotes,
/// parentheses) is matched literally and can never break the query.
/// </summary>
public static class SearchQuery
{
    public const int MinLength = 2;
    public const int MaxTokens = 8;

    public static IReadOnlyList<string> Tokens(string? input)
    {
        var folded = TextFold.Fold(input ?? "");
        var tokens = new List<string>();
        var current = new StringBuilder();
        foreach (var c in folded)
        {
            if (char.IsLetterOrDigit(c))
            {
                current.Append(c);
                continue;
            }

            Flush();
        }

        Flush();
        return tokens;

        void Flush()
        {
            if (current.Length > 0 && tokens.Count < MaxTokens)
            {
                var token = current.ToString();
                if (!tokens.Contains(token, StringComparer.Ordinal))
                {
                    tokens.Add(token);
                }
            }

            current.Clear();
        }
    }

    /// <summary>
    /// D14: at least one token of two or more characters. One-letter tokens alone ("a b") sit below the index's 2-character
    /// prefixes and match most of the library (review M1).
    /// </summary>
    public static bool IsSearchable(string? input) => Tokens(input) is { Count: > 0 } tokens && tokens.Max(t => t.Length) >= MinLength;

    public static string Match(IReadOnlyList<string> tokens) =>
        string.Join(' ', tokens.Select(t => "\"" + t.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"*"));
}
