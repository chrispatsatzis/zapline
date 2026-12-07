namespace Zapline.Core.Search;

/// <summary>
/// Deviation 1: every swap of a kind writes a new generation; the FTS index of that kind records the generation it was
/// built from. Search trusts the index only when the two match.
/// </summary>
public static class SearchKeys
{
    public static string Generation(string kind) => "search_gen_" + kind;

    public static string Built(string kind) => "search_built_" + kind;

    public static string NewGeneration() => Guid.NewGuid().ToString("N");
}
