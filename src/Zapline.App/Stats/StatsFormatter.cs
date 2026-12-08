using System.Globalization;
using System.Text;
using Zapline.Core.Sources;
using Zapline.Player;

namespace Zapline.App.Stats;

public sealed record StatRow(string Section, string Label, string Value);

/// <summary>
/// Turns a <see cref="PlaybackStats"/> (+ app-side samples) into display rows and a plain-text snapshot. Every URL is
/// masked with <see cref="Redact"/>; missing values read "n/a".
/// </summary>
public static class StatsFormatter
{
    public const string NotAvailable = "n/a";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static IReadOnlyList<StatRow> Rows(PlaybackStats s, string? channel, RenderSample? render, double? cpuPercent, long workingSet, IReadOnlyList<string>? secrets = null,
        double? estimatedVideoBitrate = null, AspectMode aspect = AspectMode.Auto, bool filmMode = false, string channelLabel = "Channel",
        StallSample? stalls = null)
    {
        var rows = new List<StatRow>
        {
            new("Stream", channelLabel, channel ?? NotAvailable),
            new("Stream", "URL", s.Path is null ? NotAvailable : Redact.Text(s.Path, (secrets ?? []).ToArray())),
            new("Stream", "Format", s.FileFormat ?? NotAvailable),
            new("Stream", "Video", Join(s.VideoCodec, s.VideoProfile)),
            new("Stream", "Resolution", Resolution(s, aspect)),
            new("Stream", "Frame rate", Fps(s.ContainerFps, s.EstimatedVfFps, s.IsInterlaced)),
            new("Stream", "Scan", Scan(s, filmMode)),
            new("Stream", "Colour", Colour(s)),
            new("Stream", "Audio", Audio(s)),
            new("Stream", "Bitrate", $"video {VideoBitrate(s.VideoBitrate, estimatedVideoBitrate)} · audio {Bits(s.AudioBitrate)}"),
            new("Decoding", "Hardware decoding", Hwdec(s.HwdecCurrent)),
            new("Decoding", "Film mode", Film(s, filmMode)),
            new("Decoding", "Decoder drops", Num(s.DecoderFrameDrops)),
            new("Rendering", "VO drops / delayed", $"{Num(s.VoFrameDrops)} / {Num(s.VoDelayedFrames)}"),
            new("Rendering", "A/V sync", s.AvSync is { } av ? (av * 1000).ToString("+0.0;-0.0;0.0", Inv) + " ms" : NotAvailable),
            new("Rendering", "Display fps", s.DisplayFps is { } df ? df.ToString("0.00", Inv) : NotAvailable),
            new("Rendering", "Mistimed frames", Num(s.MistimedFrames)),
            new("Rendering", "Vsync jitter", Jitter(s.VsyncJitter)),
            new("Rendering", "App render", render is null ? NotAvailable
                : string.Create(Inv, $"{render.Fps:0.0} fps · p50 {render.P50Ms:0.0} ms · p99 {render.P99Ms:0.0} ms · max {render.MaxMs:0.0} ms")),
            new("Rendering", "Frame pacing", Pacing(render, s.EvenTimingActive == true)),
            new("Rendering", "Render call", stalls?.RenderCallMaxMs is { } rc ? rc.ToString("0.0", Inv) + " ms max (5 s)" : NotAvailable),
            new("Rendering", "UI stalls", stalls is null ? NotAvailable : UiStalls(stalls)),
            new("Rendering", "GC pauses", stalls is null ? NotAvailable
                : string.Create(Inv, $"{stalls.GcPauseMs:0.#} ms in the last minute · {stalls.Gen2Collections} gen 2")),
            new("Network", "Buffer health", s.CacheDurationSeconds is { } c ? c.ToString("0.0", Inv) + " s" : NotAvailable),
            new("Network", "Connection speed", ConnectionSpeed(s)),
            new("Network", "Cache size", Bytes(s.CacheTotalBytes)),
            new("Network", "Buffering", s.PausedForCache == true ? $"yes ({s.CacheBufferingPercent ?? 0}%)" : s.PausedForCache == false ? "no" : NotAvailable),
            new("Network", "Player state", State(s.Status)),
            new("Process", "CPU", cpuPercent is { } cpu ? cpu.ToString("0.0", Inv) + " % (all cores)" : NotAvailable),
            new("Process", "Memory", Bytes(workingSet) + " working set"),
        };
        return rows;
    }

    /// <summary>
    /// "on · decimate 5→4 · hwdec d3d11va-copy" while film mode is on. When it is off, a 30 fps stream gets a hint: 24p
    /// padded to 30p (every 5th frame repeated) can't be told from real 30p without decoded frames, so Zapline offers the
    /// switch instead of testing every channel.
    /// </summary>
    private static string Film(PlaybackStats s, bool on)
    {
        if (on)
        {
            return FilmMode.Describe(s.HwdecCurrent);
        }

        var thirty = s.ContainerFps is >= 29.9 and <= 30.1 && s.EstimatedVfFps is >= 29.5 and <= 30.5;
        return thirty ? "off · 30 fps stream: if motion judders, try R (film mode)" : "off";
    }

    /// <summary>
    /// Whether an uneven App render comes from the stream's own timestamps or from the app (cadence24 diagnosis, 2026-12-08).
    /// While the re-spacing is active the stream is read after it, so the suffix says so.
    /// </summary>
    public static string Pacing(RenderSample? r, bool evenTiming = false)
    {
        if (r?.SourceP50Ms is not { } p50 || r.SourceP99Ms is not { } p99 || r.AddedP99Ms is not { } added)
        {
            return NotAvailable;
        }

        var stream = p99 > p50 * 1.25 ? string.Create(Inv, $"stream uneven ({p50:0.0} / {p99:0.0} ms)") : "stream even";
        var retimed = evenTiming ? " · " + EvenTiming.Describe : "";
        return string.Create(Inv, $"{stream}{retimed} · app adds ±{added:0.0} ms");
    }

    private static string UiStalls(StallSample s) => s.UiStalls == 0
        ? "none over 50 ms (last minute)"
        : string.Create(Inv, $"{s.UiStalls} over 50 ms · longest {s.UiStallLongestMs:0} ms (last minute)");

    /// <summary>
    /// Interlacing and what is done about it. The frame flag alone misses bwdif (it clears it), so a running deinterlacer counts
    /// as interlaced too; the fps is mpv's measured output rate (50 for field-rate output).
    /// </summary>
    public static string Scan(PlaybackStats s, bool filmMode)
    {
        if (s.Interlaced is null && s.DeinterlaceActive is null)
        {
            return NotAvailable;
        }

        if (!s.IsInterlaced)
        {
            return "progressive";
        }

        var order = s.TopFieldFirst switch { true => " (TFF)", false => " (BFF)", null => "" };
        var head = "interlaced" + order;
        if (s.DeinterlaceActive != true)
        {
            return head + (filmMode ? " · not deinterlaced (film mode)" : " · not deinterlaced (off)");
        }

        var gpu = s.HwdecCurrent is { Length: > 0 } hw && hw != "no" && !hw.EndsWith("-copy", StringComparison.Ordinal);
        var how = gpu ? "deinterlacing on GPU" : "deinterlacing (bwdif, CPU)";
        var rate = s.EstimatedVfFps is > 0 ? string.Create(Inv, $" · {s.EstimatedVfFps.Value:0.#} fps out") : "";
        return $"{head} · {how}{rate}";
    }

    private static string Resolution(PlaybackStats s, AspectMode aspect)
    {
        if (s.Width is not { } w || s.Height is not { } h)
        {
            return NotAvailable;
        }

        // The display size is shown when it differs from the coded size, or whenever an aspect override is active.
        var parts = new List<string>();
        if (s.DisplayWidth is { } dw && s.DisplayHeight is { } dh && (dw != w || dh != h || aspect != AspectMode.Auto))
        {
            parts.Add($"display {dw}×{dh}");
        }

        if (aspect != AspectMode.Auto)
        {
            parts.Add("aspect: " + AspectModes.Label(aspect));
        }

        return parts.Count == 0 ? $"{w}×{h}" : $"{w}×{h} ({string.Join(" · ", parts)})";
    }

    public static string CopyText(IReadOnlyList<StatRow> rows, DateTimeOffset at, IReadOnlyList<string>? secrets = null)
    {
        var literals = (secrets ?? []).ToArray();
        var sb = new StringBuilder();
        sb.Append(Inv, $"Zapline stats {at:yyyy-MM-dd HH:mm:ss zzz}\n");
        string? section = null;
        foreach (var r in rows)
        {
            if (r.Section != section)
            {
                section = r.Section;
                sb.Append('\n').Append('[').Append(section).Append("]\n");
            }

            sb.Append(r.Label.PadRight(20)).Append(Redact.Text(r.Value, literals)).Append('\n');
        }

        return sb.ToString();
    }

    public static string Hwdec(string? current) => current switch
    {
        null => NotAvailable,
        "" or "no" => "software",
        var v when v.EndsWith("-copy", StringComparison.Ordinal) => v + " (copy-back)",
        var v => v + " (zero-copy)",
    };

    public static string Bits(double? bitsPerSecond) => bitsPerSecond switch
    {
        null => NotAvailable,
        >= 1_000_000 => (bitsPerSecond.Value / 1_000_000).ToString("0.00", Inv) + " Mbps",
        _ => (bitsPerSecond.Value / 1000).ToString("0", Inv) + " kbps",
    };

    public static string Speed(double? bytesPerSecond) => bytesPerSecond is { } b ? Bits(b * 8) : NotAvailable;

    /// <summary>The demuxer's read-ahead limit (MpvDefaults demuxer-readahead-secs = 10): a buffer this full stops downloading.</summary>
    private const double ReadAheadSeconds = 10;

    /// <summary>
    /// "idle (buffer full)" instead of a bare "0 kbps" when nothing is being downloaded because nothing needs to be: the
    /// cache is at the read-ahead limit, or it holds more than 5 s and the player isn't waiting on it.
    /// </summary>
    public static string ConnectionSpeed(PlaybackStats s)
    {
        if (s.CacheSpeedBytesPerSecond is { } speed && speed < 1 && s.CacheDurationSeconds is { } cached
            && (cached >= ReadAheadSeconds - 0.5 || (s.PausedForCache != true && cached > 5)))
        {
            return "idle (buffer full)";
        }

        return Speed(s.CacheSpeedBytesPerSecond);
    }

    private static string VideoBitrate(double? reported, double? estimate) => reported is > 0
        ? Bits(reported)
        : estimate is > 0 ? "≈ " + Bits(estimate) + " (estimated)" : "n/a (not reported by stream)";

    /// <summary>
    /// For streams (HLS) that don't report a bitrate: the average cache input rate over the window, less the audio.
    /// Null until there are ten samples and some data has flowed.
    /// </summary>
    public static double? EstimateVideoBitrate(IReadOnlyList<double> cacheBytesPerSecond, double? audioBitsPerSecond)
    {
        if (cacheBytesPerSecond.Count < 10)
        {
            return null;
        }

        var bitsPerSecond = cacheBytesPerSecond.Average() * 8;
        if (bitsPerSecond <= 0)
        {
            return null;
        }

        var video = bitsPerSecond - (audioBitsPerSecond ?? 0);
        return video > 0 ? video : bitsPerSecond;
    }

    public static string Bytes(long? bytes) => bytes switch
    {
        null => NotAvailable,
        >= 1024 * 1024 => (bytes.Value / 1024.0 / 1024).ToString("0.0", Inv) + " MB",
        _ => (bytes.Value / 1024.0).ToString("0", Inv) + " KB",
    };

    /// <summary>mpv's vsync-jitter is a unitless deviation measure (0 is perfectly regular).</summary>
    private static string Jitter(double? jitter) => jitter is { } j ? j.ToString("0.0000", Inv) : NotAvailable;

    private static string Num(long? n) => n?.ToString(Inv) ?? NotAvailable;

    private static string Join(string? a, string? b) => (a, b) switch
    {
        (null, null) => NotAvailable,
        (not null, null) => a,
        (null, not null) => b,
        _ => $"{a} · {b}",
    };

    private static string Fps(double? container, double? estimated, bool interlaced = false) => (container, estimated) switch
    {
        (null, null) => NotAvailable,
        // Many files (MKV especially) state no frame rate in their header: lead with the measured one.
        (null, { } e) => $"{e.ToString("0.00", Inv)} (measured; the stream states none)",
        // Interlaced and not deinterlaced: the container counts fields (50) while whole frames play (25).
        ({ } c, { } e) when interlaced && e > 0 && Math.Abs(c - 2 * e) / c <= 0.10 => $"{e.ToString("0.00", Inv)} (stream says {c.ToString("0.###", Inv)}: field rate)",
        // The stream's own claim and what actually plays disagree (more than 10%): lead with what is real.
        ({ } c, { } e) when c > 0 && Math.Abs(e - c) / c > 0.10 => $"{e.ToString("0.00", Inv)} (stream says {c.ToString("0.###", Inv)})",
        _ => $"{(container is { } c ? c.ToString("0.###", Inv) : NotAvailable)} (measured {(estimated is { } e ? e.ToString("0.00", Inv) : NotAvailable)})",
    };

    private static string Colour(PlaybackStats s)
    {
        if (s.PixelFormat is null && s.ColorMatrix is null && s.Primaries is null && s.Gamma is null)
        {
            return NotAvailable;
        }

        var hdr = s.IsHdr ? " · HDR" : " · SDR";
        return $"{s.PixelFormat ?? NotAvailable} · {s.ColorMatrix ?? NotAvailable} · {s.Primaries ?? NotAvailable} · {s.Gamma ?? NotAvailable}{hdr}";
    }

    private static string Audio(PlaybackStats s) =>
        s.AudioCodec is null && s.SampleRate is null && s.AudioChannels is null
            ? NotAvailable
            : $"{s.AudioCodec ?? NotAvailable} · {(s.SampleRate is { } r ? (r / 1000.0).ToString("0.#", Inv) + " kHz" : NotAvailable)} · {s.AudioChannels ?? NotAvailable}";

    private static string State(PlayerStatus status) => status.State switch
    {
        PlayerState.Reconnecting => $"Reconnecting (attempt {status.Attempt}/{status.MaxAttempts})",
        PlayerState.Error => $"Error ({status.Error})",
        var s => s.ToString(),
    };
}
