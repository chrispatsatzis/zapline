using Zapline.Core.Models;

namespace Zapline.Core.Sources.Xtream;

/// <summary>What one run of the Xtream engine fetches (spec §4.3): live channels, movies or series.</summary>
/// <param name="ListText">"Receiving the {ListText}…" while the bulk list streams.</param>
/// <param name="ExportFallback">Whether the account's get.php export may stand in for a failed bulk list (live only).</param>
public sealed record XtreamKind(string Kind, string CategoriesAction, string ItemsAction, string IdField, string Noun, string ListText,
    bool ExportFallback)
{
    public static readonly XtreamKind Live = new(ItemKind.Live, "get_live_categories", "get_live_streams", "stream_id", "channels", "channel list", true);
    public static readonly XtreamKind Movies = new(ItemKind.Movie, "get_vod_categories", "get_vod_streams", "stream_id", "movies", "movie list", false);
    public static readonly XtreamKind Series = new(ItemKind.Series, "get_series_categories", "get_series", "series_id", "series", "series list", false);

    public string Step => "Getting " + Noun;

    public static XtreamKind For(string kind) => kind switch
    {
        ItemKind.Live => Live,
        ItemKind.Movie => Movies,
        ItemKind.Series => Series,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown item kind."),
    };
}
