using System.Text;
using System.Xml;

namespace Zapline.Core.Epg;

public sealed record XmltvChannel(string Id, IReadOnlyList<string> DisplayNames);

/// <param name="Start">Unix seconds, source UTC (the profile offset is applied when read).</param>
public sealed record XmltvProgramme(string ChannelId, long Start, long End, string Title, string? Description);

/// <summary>The document's root element is not <c>&lt;tv&gt;</c>: not an XMLTV guide at all (as opposed to a damaged one).</summary>
public sealed class NotXmltvException() : FormatException("The document's root element is not <tv>.");

/// <summary>Counters of one parse; read after (or, for progress, during) the parse on the same flow.</summary>
public sealed class XmltvStats
{
    public int Channels { get; set; }

    public int Programmes { get; set; }

    /// <summary>Unparseable programmes (bad times, no title, no channel, stop before start): spec §4.4 "skipped and counted".</summary>
    public int Skipped { get; set; }

    public int OutsideWindow { get; set; }

    /// <summary>Programmes of guide channels that match no catalog channel (never stored).</summary>
    public int NotWanted { get; set; }
}

public interface IXmltvHandler
{
    ValueTask OnChannelAsync(XmltvChannel channel, CancellationToken ct);

    /// <summary>Called for every programme's channel id before its children are read; false skips it unread.</summary>
    bool Wants(string channelId);

    ValueTask OnProgrammeAsync(XmltvProgramme programme, CancellationToken ct);
}

/// <summary>
/// Spec §4.4: XMLTV read with <see cref="XmlReader"/>, never a DOM. Lenient (§7.2): what cannot be used is counted and
/// skipped. A document that breaks off throws (XmlException, or the stream's own error) after everything complete
/// before the break has been delivered; the caller decides whether that is enough to keep.
/// </summary>
public static class XmltvParser
{
    public const int MaxTitle = 300;
    public const int MaxDescription = 2000;

    private static readonly XmlReaderSettings Settings = new()
    {
        Async = true,
        DtdProcessing = DtdProcessing.Ignore, // real files carry <!DOCTYPE tv SYSTEM "xmltv.dtd">
        XmlResolver = null,
        CheckCharacters = false,
        IgnoreComments = true,
        IgnoreWhitespace = true,
        IgnoreProcessingInstructions = true,
        CloseInput = false,
    };

    static XmltvParser()
    {
        // Real guides are often declared ISO-8859-2 or windows-125x; .NET only knows UTF-8/16/32, ASCII and Latin-1 until the code pages are registered.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private sealed record Pending(string ChannelId, long Start, string Title, string? Description);

    public static async Task ParseAsync(Stream stream, IXmltvHandler handler, long windowStart, long windowEnd, XmltvStats stats,
        CancellationToken ct)
    {
        using var reader = XmlReader.Create(stream, Settings);
        var pending = new Dictionary<string, Pending>(StringComparer.Ordinal); // programmes without a stop, per channel
        var advance = true;
        while (!advance || await reader.ReadAsync().ConfigureAwait(false))
        {
            advance = true;
            ct.ThrowIfCancellationRequested();
            if (reader.NodeType == XmlNodeType.Element && reader.Depth == 0 && reader.LocalName != "tv")
            {
                throw new NotXmltvException(); // well-formed XML, but not a guide (an RSS feed, an HTML-ish error page...)
            }

            if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1)
            {
                continue;
            }

            if (reader.LocalName == "channel")
            {
                var id = reader.GetAttribute("id")?.Trim();
                var names = await ReadChildrenAsync(reader, "display-name", null).ConfigureAwait(false);
                advance = false; // ReadChildrenAsync left the reader on the node after </channel>
                if (!string.IsNullOrEmpty(id))
                {
                    stats.Channels++;
                    await handler.OnChannelAsync(new XmltvChannel(id, names.Names), ct).ConfigureAwait(false);
                }
            }
            else if (reader.LocalName == "programme")
            {
                var channel = reader.GetAttribute("channel")?.Trim() ?? "";
                if (channel.Length > 0 && !handler.Wants(channel))
                {
                    stats.NotWanted++;
                    await reader.SkipAsync().ConfigureAwait(false);
                    advance = false;
                    continue;
                }

                var startText = reader.GetAttribute("start");
                var stopText = reader.GetAttribute("stop");
                var texts = await ReadChildrenAsync(reader, "title", "desc").ConfigureAwait(false);
                advance = false;
                await OnProgrammeAsync(handler, stats, pending, windowStart, windowEnd, channel, startText, stopText,
                    texts.Names.FirstOrDefault(), texts.Description, ct).ConfigureAwait(false);
            }
            else
            {
                await reader.SkipAsync().ConfigureAwait(false);
                advance = false;
            }
        }

        stats.Skipped += pending.Count; // no stop and no successor: its end is unknown
    }

    private static async ValueTask OnProgrammeAsync(IXmltvHandler handler, XmltvStats stats, Dictionary<string, Pending> pending,
        long windowStart, long windowEnd, string channel, string? startText, string? stopText, string? title, string? description,
        CancellationToken ct)
    {
        if (channel.Length == 0 || string.IsNullOrWhiteSpace(title) || !XmltvTime.TryParse(startText, out var start))
        {
            stats.Skipped++;
            return;
        }

        if (pending.Remove(channel, out var open))
        {
            await EmitAsync(handler, stats, windowStart, windowEnd, open.ChannelId, open.Start, start, open.Title, open.Description, ct)
                .ConfigureAwait(false);
        }

        title = Cap(title.Trim(), MaxTitle);
        description = description is null ? null : Cap(description.Trim(), MaxDescription);
        if (string.IsNullOrWhiteSpace(stopText))
        {
            pending[channel] = new Pending(channel, start, title, description);
            return;
        }

        if (!XmltvTime.TryParse(stopText, out var end))
        {
            stats.Skipped++;
            return;
        }

        await EmitAsync(handler, stats, windowStart, windowEnd, channel, start, end, title, description, ct).ConfigureAwait(false);
    }

    private static async ValueTask EmitAsync(IXmltvHandler handler, XmltvStats stats, long windowStart, long windowEnd,
        string channel, long start, long end, string title, string? description, CancellationToken ct)
    {
        if (end <= start)
        {
            stats.Skipped++;
            return;
        }

        if (end <= windowStart || start >= windowEnd)
        {
            stats.OutsideWindow++;
            return;
        }

        stats.Programmes++;
        await handler.OnProgrammeAsync(new XmltvProgramme(channel, start, end, title, description), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the children of the element the reader is on, collecting the text of every <paramref name="nameElement"/>
    /// and of the first <paramref name="descElement"/>; skips everything else (nested credits, ratings…). Leaves the
    /// reader on the node after the element's end tag.
    /// </summary>
    private static async ValueTask<(List<string> Names, string? Description)> ReadChildrenAsync(XmlReader r, string nameElement, string? descElement)
    {
        var names = new List<string>();
        string? description = null;
        if (r.IsEmptyElement)
        {
            await r.ReadAsync().ConfigureAwait(false);
            return (names, description);
        }

        var depth = r.Depth;
        await r.ReadAsync().ConfigureAwait(false);
        while (!r.EOF && !(r.NodeType == XmlNodeType.EndElement && r.Depth == depth))
        {
            if (r.NodeType == XmlNodeType.Element && r.Depth == depth + 1 && (r.LocalName == nameElement || r.LocalName == descElement))
            {
                var isName = r.LocalName == nameElement;
                var text = await ReadTextCappedAsync(r, isName ? MaxTitle : MaxDescription).ConfigureAwait(false);
                if (text.Length > 0)
                {
                    if (isName)
                    {
                        names.Add(text);
                    }
                    else
                    {
                        description ??= text;
                    }
                }
            }
            else if (r.NodeType == XmlNodeType.Element)
            {
                await r.SkipAsync().ConfigureAwait(false);
            }
            else
            {
                await r.ReadAsync().ConfigureAwait(false);
            }
        }

        await r.ReadAsync().ConfigureAwait(false); // past the end tag
        return (names, description);
    }

    /// <summary>
    /// The trimmed text of the element the reader is on, at most <paramref name="cap"/> characters, read in chunks so a
    /// hostile or broken multi-megabyte element is never held in memory. Child elements are skipped. Leaves the reader
    /// on the node after the end tag (like ReadElementContentAsString).
    /// </summary>
    [ThreadStatic] private static System.Text.StringBuilder? t_text;

    private static async ValueTask<string> ReadTextCappedAsync(XmlReader r, int cap)
    {
        if (r.IsEmptyElement)
        {
            await r.ReadAsync().ConfigureAwait(false);
            return "";
        }

        var depth = r.Depth;
        await r.ReadAsync().ConfigureAwait(false);
        var sb = t_text ?? new System.Text.StringBuilder(256);
        t_text = null;
        sb.Clear();
        var buffer = System.Buffers.ArrayPool<char>.Shared.Rent(1024);
        try
        {
            while (!r.EOF && !(r.NodeType == XmlNodeType.EndElement && r.Depth == depth))
            {
                if (r.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
                {
                    int n;
                    while ((n = await r.ReadValueChunkAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                    {
                        var chunk = new ReadOnlySpan<char>(buffer, 0, n);
                        if (sb.Length == 0)
                        {
                            chunk = chunk.TrimStart(); // leading whitespace is trimmed as it goes, so it never uses up the cap
                        }

                        var take = Math.Min(chunk.Length, cap - sb.Length);
                        if (take > 0)
                        {
                            sb.Append(chunk[..take]);
                        }
                    }

                    await r.ReadAsync().ConfigureAwait(false);
                }
                else if (r.NodeType == XmlNodeType.Element)
                {
                    await r.SkipAsync().ConfigureAwait(false);
                }
                else
                {
                    await r.ReadAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            System.Buffers.ArrayPool<char>.Shared.Return(buffer);
        }

        await r.ReadAsync().ConfigureAwait(false); // past the end tag
        var len = sb.Length;
        if (len < cap)
        {
            while (len > 0 && char.IsWhiteSpace(sb[len - 1]))
            {
                len--;
            }
        }

        var result = len == 0 ? "" : sb.ToString(0, len);
        if (sb.Capacity <= 8192)
        {
            t_text = sb;
        }

        return result;
    }

    private static string Cap(string s, int max) => s.Length <= max ? s : s[..max];
}
