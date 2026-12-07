namespace Zapline.Core.Epg;

/// <summary>
/// Spec §4.4 matching: exact guide id (tvg-id / Xtream epg_channel_id), then the normalized name (deviation 2: the
/// full key first, then the key without a country prefix). For a key shared by several guide channels the one with
/// the most programmes wins, then the ordinally smallest id, so the result never depends on read order.
/// </summary>
public sealed class EpgMatcher
{
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _idsIgnoreCase = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Id, int Count)> _names = new(StringComparer.Ordinal);

    private readonly Dictionary<string, List<string>> _keysById = new(StringComparer.Ordinal);

    public bool IsEmpty => _ids.Count == 0;

    public void AddChannel(string id)
    {
        _ids.Add(id);
        if (!_idsIgnoreCase.TryGetValue(id, out var existing) || string.CompareOrdinal(id, existing) < 0)
        {
            _idsIgnoreCase[id] = id;
        }
    }

    public void AddName(string key, string id, int programmes)
    {
        if (!_keysById.TryGetValue(id, out var keys))
        {
            _keysById[id] = keys = [];
        }

        keys.Add(key);
        if (!_names.TryGetValue(key, out var best) || programmes > best.Count
            || (programmes == best.Count && string.CompareOrdinal(id, best.Id) < 0))
        {
            _names[key] = (id, programmes);
        }
    }

    public string? Match(string? epgId, string name)
    {
        if (!string.IsNullOrWhiteSpace(epgId))
        {
            var id = epgId.Trim();
            if (_ids.Contains(id))
            {
                return id;
            }

            if (_idsIgnoreCase.TryGetValue(id, out var folded))
            {
                return folded;
            }
        }

        var first = true;
        foreach (var key in EpgNames.Keys(name))
        {
            if (_names.TryGetValue(key, out var hit) && (first || !CrossesCountries(name, key, hit.Id)))
            {
                return hit.Id;
            }

            first = false; // only the full key is exempt; the rest are prefix-stripped keys
        }

        return null;
    }

    /// <summary>
    /// A prefix-stripped key hit a guide channel whose own name carries a different explicit prefix ("FR: BBC One" must not
    /// take "UK: BBC One"'s guide). The guide side's prefix is read off its keys: a longer key that is "&lt;prefix&gt; " + the hit key.
    /// </summary>
    private bool CrossesCountries(string catalogName, string strippedKey, string guideId)
    {
        var catalogPrefix = EpgNames.Prefix(catalogName);
        if (catalogPrefix is null || !_keysById.TryGetValue(guideId, out var keys))
        {
            return false;
        }

        var suffix = " " + strippedKey;
        var guidePrefixes = keys.Where(k => k.Length > suffix.Length && k.EndsWith(suffix, StringComparison.Ordinal))
            .Select(k => k[..^suffix.Length]).ToList();
        return guidePrefixes.Count > 0 && !guidePrefixes.Contains(catalogPrefix);
    }
}

/// <summary>The catalog side of matching, used while parsing: only programmes of channels that can match are stored.</summary>
public sealed class EpgAcceptSet(HashSet<string> epgIds, HashSet<string> nameKeys)
{
    private readonly HashSet<string> _accepted = new(StringComparer.Ordinal);

    public int CatalogChannels { get; init; }

    public bool Accepts(XmltvChannel channel)
    {
        if (epgIds.Contains(channel.Id) || channel.DisplayNames.SelectMany(EpgNames.Keys).Any(nameKeys.Contains))
        {
            _accepted.Add(channel.Id);
            return true;
        }

        return false;
    }

    /// <summary>A programme's channel: accepted by its &lt;channel&gt; element, or (undeclared) by id alone.</summary>
    public bool WantsId(string channelId) => _accepted.Contains(channelId) || epgIds.Contains(channelId);
}
