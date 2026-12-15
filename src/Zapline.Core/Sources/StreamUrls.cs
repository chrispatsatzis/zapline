using Zapline.Core.Models;

namespace Zapline.Core.Sources;

/// <summary>A resolved, playable URL with its headers. The App maps it to Zapline.Player's PlayRequest.</summary>
public sealed record StreamTarget(string Url, string? UserAgent, string? Referrer, string? CastUrl = null)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Url = ").Append(Redact.Url(Url));
        return true;
    }
}

/// <summary>
/// Builds every playable URL in the app (never through mpv's playlist handling: mpv drops the per-file user-agent on
/// redirect-inserted entries, M1 finding). Spec §4.3 Xtream paths; M3U entries fill their tokenized URL.
/// </summary>
public static class StreamUrls
{
    /// <exception cref="SourceException">CredentialsNeeded when a stored URL refers to an account pair that isn't in
    /// the (DPAPI) secrets, e.g. after a portable folder moved to another PC.</exception>
    public static StreamTarget ForChannel(Profile profile, ProfileSecrets secrets, ChannelPlayInfo channel)
    {
        var ua = channel.UserAgent ?? profile.UserAgent;
        if (profile.Kind != SourceKind.Xtream)
        {
            return Fill(secrets, channel.Stream, ua, channel.Referrer);
        }

        var ext = profile.LiveFormat == LiveFormat.M3u8 ? "m3u8" : "ts";
        return new StreamTarget(Xtream(profile, secrets, "live", channel.Stream, ext), ua, channel.Referrer,
            ext == "ts" ? Xtream(profile, secrets, "live", channel.Stream, "m3u8") : null);
    }

    public static StreamTarget ForMovie(Profile profile, ProfileSecrets secrets, MoviePlayInfo movie)
    {
        var ua = movie.UserAgent ?? profile.UserAgent;
        return profile.Kind != SourceKind.Xtream
            ? Fill(secrets, movie.Stream, ua, movie.Referrer)
            : new StreamTarget(Xtream(profile, secrets, "movie", movie.Stream, Extension(movie.ContainerExt)), ua, movie.Referrer);
    }

    /// <summary>Episodes exist only for Xtream series (M3U series entries are movies, spec §4.2).</summary>
    public static StreamTarget ForEpisode(Profile profile, ProfileSecrets secrets, EpisodeInfo episode) =>
        new(Xtream(profile, secrets, "series", episode.Key, Extension(episode.ContainerExt)), profile.UserAgent, null);

    private static StreamTarget Fill(ProfileSecrets secrets, string stream, string ua, string? referrer)
    {
        var url = StreamCredentials.Fill(stream, secrets.StreamCredentials ?? [])
                  ?? throw new SourceException(SyncErrorKind.CredentialsNeeded, SyncResult.Describe(SyncErrorKind.CredentialsNeeded));
        var filledReferrer = referrer is null ? null : StreamCredentials.Fill(referrer, secrets.StreamCredentials ?? []) ?? referrer;
        return new StreamTarget(url, ua, filledReferrer);
    }

    private static string Xtream(Profile profile, ProfileSecrets secrets, string kind, string id, string ext)
    {
        if (string.IsNullOrEmpty(secrets.XtreamUsername) || string.IsNullOrEmpty(secrets.XtreamPassword)
            || string.IsNullOrEmpty(profile.XtreamServer))
        {
            throw new SourceException(SyncErrorKind.CredentialsNeeded, SyncResult.Describe(SyncErrorKind.CredentialsNeeded));
        }

        // Every user/provider-supplied path segment is percent-encoded (a stray space would otherwise reach mpv raw).
        return $"{profile.XtreamServer}/{kind}/{Uri.EscapeDataString(secrets.XtreamUsername)}/"
               + $"{Uri.EscapeDataString(secrets.XtreamPassword)}/{Uri.EscapeDataString(id)}.{ext}";
    }

    private static string Extension(string? ext)
    {
        var trimmed = ext?.Trim().TrimStart('.');
        return string.IsNullOrEmpty(trimmed) ? "mp4" : Uri.EscapeDataString(trimmed);
    }
}
