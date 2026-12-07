using System.Globalization;

namespace Zapline.App.Spike;

/// <summary>Command line for the render spike: Zapline.exe --spike &lt;url&gt; [--seconds N] [--out file] [--hwdec x] [--gl angle|wgl] [--windowed] [--toggle-test].</summary>
public sealed record SpikeOptions(string Url, int Seconds, string OutPath, string Hwdec, string Gl, bool Fullscreen, bool ToggleTest, IReadOnlyDictionary<string, string>? ExtraMpvOptions = null, bool TickProbe = false)
{
    public static SpikeOptions? Parse(string[] args)
    {
        var index = Array.IndexOf(args, "--spike");
        if (index < 0 || index + 1 >= args.Length)
        {
            return null;
        }

        string Value(string name, string fallback)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }

        return new SpikeOptions(
            Url: args[index + 1],
            Seconds: int.Parse(Value("--seconds", "60"), CultureInfo.InvariantCulture),
            OutPath: Value("--out", "spike-result.json"),
            Hwdec: Value("--hwdec", "auto-safe"),
            Gl: Value("--gl", "angle"),
            Fullscreen: !args.Contains("--windowed"),
            ToggleTest: args.Contains("--toggle-test"),
            ExtraMpvOptions: ExtraOptions(args),
            TickProbe: args.Contains("--tick-probe"));
    }

    /// <summary>Every <c>--mpv-opt key=value</c> (repeatable), e.g. log-file=... and msg-level=all=v for diagnostics.</summary>
    private static Dictionary<string, string> ExtraOptions(string[] args)
    {
        var extra = new Dictionary<string, string>();
        for (var i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == "--mpv-opt" && args[i + 1].IndexOf('=') is var eq and > 0)
            {
                extra[args[i + 1][..eq]] = args[i + 1][(eq + 1)..];
            }
        }

        return extra;
    }

    public IReadOnlyDictionary<string, string> MpvOverrides()
    {
        var options = new Dictionary<string, string>
        {
            ["hwdec"] = Hwdec,
            ["loop-file"] = "inf",
        };
        foreach (var (name, value) in ExtraMpvOptions ?? new Dictionary<string, string>())
        {
            options[name] = value;
        }

        return options;
    }
}
