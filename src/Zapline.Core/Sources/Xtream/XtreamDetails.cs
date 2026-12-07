using System.Globalization;
using System.Text.Json;

namespace Zapline.Core.Sources.Xtream;

public sealed record XtreamVodInfo(string? Plot, string? Cast, string? Director, string? Genre, int? DurationSeconds, string? Backdrop,
    string? ReleaseDate, string? ContainerExtension);

public sealed record XtreamEpisode(string Id, int Season, int Episode, string Title, string? ContainerExtension, int? DurationSeconds,
    string? Plot, string? Image);

public sealed record XtreamSeriesInfo(string? Plot, string? Cast, string? Director, string? Genre, string? Backdrop, long? LastModified,
    IReadOnlyList<XtreamEpisode> Episodes);

/// <summary>Spec §4.3 tolerant detail parsing: any field may be missing, null, "", false or [] where an object belongs.</summary>
public static class XtreamDetails
{
    public static XtreamVodInfo ParseVod(JsonElement root)
    {
        var info = Obj(root, "info");
        var data = Obj(root, "movie_data");
        return new XtreamVodInfo(
            XtreamJson.Str(info, "plot") ?? XtreamJson.Str(info, "description"),
            XtreamJson.Str(info, "cast") ?? XtreamJson.Str(info, "actors"),
            XtreamJson.Str(info, "director"),
            XtreamJson.Str(info, "genre"),
            Duration(info),
            Backdrop(info),
            XtreamJson.Str(info, "releasedate") ?? XtreamJson.Str(info, "release_date") ?? XtreamJson.Str(info, "releaseDate"),
            XtreamJson.Str(data, "container_extension"));
    }

    public static XtreamSeriesInfo ParseSeries(JsonElement root)
    {
        var info = Obj(root, "info");
        var episodes = new List<XtreamEpisode>();
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("episodes", out var all))
        {
            switch (all.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var group in all.EnumerateObject())
                    {
                        var season = int.TryParse(group.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 0;
                        AddEpisodes(group.Value, season, episodes);
                    }

                    break;
                case JsonValueKind.Array:
                    var index = 0;
                    foreach (var element in all.EnumerateArray())
                    {
                        index++;
                        if (element.ValueKind == JsonValueKind.Array)
                        {
                            AddEpisodes(element, index, episodes);
                        }
                        else
                        {
                            AddEpisode(element, 0, episodes);
                        }
                    }

                    break;
            }
        }

        return new XtreamSeriesInfo(
            XtreamJson.Str(info, "plot") ?? XtreamJson.Str(info, "description"),
            XtreamJson.Str(info, "cast") ?? XtreamJson.Str(info, "actors"),
            XtreamJson.Str(info, "director"),
            XtreamJson.Str(info, "genre"),
            Backdrop(info),
            XtreamJson.Long(info, "last_modified"),
            episodes.OrderBy(e => e.Season).ThenBy(e => e.Episode).ToList());
    }

    private static void AddEpisodes(JsonElement array, int season, List<XtreamEpisode> into)
    {
        if (array.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var e in array.EnumerateArray())
        {
            AddEpisode(e, season, into);
        }
    }

    private static void AddEpisode(JsonElement e, int groupSeason, List<XtreamEpisode> into)
    {
        if (e.ValueKind != JsonValueKind.Object || XtreamJson.Str(e, "id") is not { } id)
        {
            return; // skipped and not fatal (spec §4.3)
        }

        if (into.Exists(x => string.Equals(x.Id, id, StringComparison.Ordinal)))
        {
            return; // a repeated id keeps its first copy: the cache is keyed by id, so the list must be too (review M7)
        }

        var season = XtreamJson.Int(e, "season") ?? groupSeason;
        var number = XtreamJson.Int(e, "episode_num") ?? into.Count(x => x.Season == season) + 1; // counted within its season
        var info = Obj(e, "info");
        into.Add(new XtreamEpisode(id, season, number,
            XtreamJson.Str(e, "title") ?? $"Episode {number}", XtreamJson.Str(e, "container_extension"), Duration(info),
            XtreamJson.Str(info, "plot"), XtreamJson.Str(info, "movie_image") ?? XtreamJson.Str(info, "cover_big")));
    }

    private static JsonElement Obj(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : default;

    private static int? Duration(JsonElement info)
    {
        if (XtreamJson.Int(info, "duration_secs") is > 0 and var secs)
        {
            return secs;
        }

        var text = XtreamJson.Str(info, "duration");
        if (text is null)
        {
            return null;
        }

        var parts = text.Split(':');
        if (parts.Length is < 2 or > 3 || !parts.All(p => int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
        {
            return null;
        }

        // In long: "999999:00:00" overflows int (review M7). Out of range (or negative) is no duration.
        var n = parts.Select(p => (long)int.Parse(p, CultureInfo.InvariantCulture)).ToArray();
        var total = n.Length == 3 ? n[0] * 3600 + n[1] * 60 + n[2] : n[0] * 60 + n[1];
        return total is >= 0 and <= int.MaxValue ? (int)total : null;
    }

    private static string? Backdrop(JsonElement info)
    {
        if (info.ValueKind != JsonValueKind.Object || !info.TryGetProperty("backdrop_path", out var b))
        {
            return null;
        }

        return b.ValueKind switch
        {
            JsonValueKind.Array => XtreamJson.StrArray(info, "backdrop_path").FirstOrDefault(),
            JsonValueKind.String => string.IsNullOrWhiteSpace(b.GetString()) ? null : b.GetString()!.Trim(),
            _ => null,
        };
    }
}
