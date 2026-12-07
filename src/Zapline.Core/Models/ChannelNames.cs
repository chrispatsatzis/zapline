namespace Zapline.Core.Models;

/// <summary>Pure name rules shared by import and the one-time backfill of existing catalogs.</summary>
public static class ChannelNames
{
    private const string RunChars = "=-*★─•"; // = - * ★ ─ •

    /// <summary>
    /// Providers insert fake "channels" as visual separators ("## ENTERTAINMENT ##", "===== SPORTS ====="). After a trim, a
    /// name is a separator when it starts and ends with at least two '#', or starts and ends with a run of at least three
    /// of <c>= - * ★ ─ •</c> (a name made only of such characters, three or more, counts too). "#1 Hits" and
    /// "Channel #5" are real channels.
    /// </summary>
    public static bool IsSeparator(string? name)
    {
        var text = name?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (HashRun(text, fromStart: true) >= 2 && HashRun(text, fromStart: false) >= 2)
        {
            return true;
        }

        var lead = SymbolRun(text, fromStart: true);
        return lead == text.Length
            ? lead >= 3
            : lead >= 3 && SymbolRun(text, fromStart: false) >= 3;
    }

    private static int HashRun(string text, bool fromStart) => Run(text, fromStart, c => c == '#');

    private static int SymbolRun(string text, bool fromStart) => Run(text, fromStart, c => RunChars.Contains(c, StringComparison.Ordinal));

    private static int Run(string text, bool fromStart, Func<char, bool> isRun)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (!isRun(text[fromStart ? i : text.Length - 1 - i]))
            {
                break;
            }

            count++;
        }

        return count;
    }
}
