using Zapline.Core.Models;
using Zapline.Core.Sources;

namespace Zapline.Core.Epg;

public enum EpgSourceKind
{
    /// <summary>The guide address the user added (spec §4.1 "XMLTV override").</summary>
    Address,
    Xtream,
    Playlist,
}

/// <param name="Location">A URL or local path. Can carry an account: never log or show it.</param>
public sealed record EpgSource(string Location, bool IsFile, EpgSourceKind Kind)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append($"Location = {Redact.Url(Location)}, IsFile = {IsFile}, Kind = {Kind}");
        return true;
    }
}

/// <summary>Which guide a profile uses: the user's address, else the Xtream account's, else the playlist's own.</summary>
public static class EpgSources
{
    /// <summary>What the guide address field accepts: an absolute http(s) URL, a file: URI, or a full local path.</summary>
    public static bool IsValidAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return false;
        }

        var text = address.Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            return uri.Scheme is "http" or "https" || uri.IsFile;
        }

        return Path.IsPathFullyQualified(text);
    }

    public static EpgSource? Resolve(Profile profile, ProfileSecrets secrets, string? storedPlaylistGuide)
    {
        if (!string.IsNullOrWhiteSpace(secrets.XmltvUrl))
        {
            return FromAddress(secrets.XmltvUrl.Trim(), EpgSourceKind.Address);
        }

        if (profile.Kind == SourceKind.Xtream && profile.XtreamServer is { } server
            && secrets.XtreamUsername is { } user && secrets.XtreamPassword is { } password)
        {
            return new EpgSource(
                $"{server.TrimEnd('/')}/xmltv.php?username={Uri.EscapeDataString(user)}&password={Uri.EscapeDataString(password)}",
                false, EpgSourceKind.Xtream);
        }

        if (!string.IsNullOrWhiteSpace(storedPlaylistGuide)
            && StreamCredentials.Fill(storedPlaylistGuide, secrets.StreamCredentials ?? []) is { } filled)
        {
            return FromAddress(filled, EpgSourceKind.Playlist);
        }

        return null;
    }

    private static EpgSource FromAddress(string address, EpgSourceKind kind)
    {
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.IsFile)
        {
            return new EpgSource(uri.LocalPath, true, kind);
        }

        return Path.IsPathFullyQualified(address) ? new EpgSource(address, true, kind) : new EpgSource(address, false, kind);
    }
}
