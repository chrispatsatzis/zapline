using System.Globalization;
using System.Text.RegularExpressions;

namespace Zapline.Player.Errors;

/// <summary>Network failure details recovered from FFmpeg log output (libmpv events carry no HTTP status).</summary>
public sealed record NetworkError(int? HttpStatus, bool TimedOut);

public static partial class NetworkErrorParser
{
    [GeneratedRegex(@"HTTP error (\d{3})")]
    private static partial Regex HttpErrorLine();

    [GeneratedRegex(@"Server returned (\d)(\d\d|XX)")]
    private static partial Regex ServerReturnedLine();

    [GeneratedRegex(@"(?<![\w-])(?:timed out|timeout)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TimeoutLine();

    public static NetworkError? TryParse(string line)
    {
        if (line.Contains("Will reconnect at", StringComparison.Ordinal))
        {
            return null;
        }

        var match = HttpErrorLine().Match(line);
        if (match.Success)
        {
            return new NetworkError(int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), false);
        }

        match = ServerReturnedLine().Match(line);
        if (match.Success)
        {
            var tail = match.Groups[2].Value == "XX" ? "00" : match.Groups[2].Value;
            return new NetworkError(int.Parse(match.Groups[1].Value + tail, CultureInfo.InvariantCulture), false);
        }

        return TimeoutLine().IsMatch(line) ? new NetworkError(null, true) : null;
    }
}
