using System.Globalization;
using Zapline.Player.Mpv;

namespace Zapline.Player;

public static class LoadCommand
{
    public static string[] Build(PlayRequest request, double? startSeconds)
    {
        var options = new List<KeyValuePair<string, string>>
        {
            new("keep-open", request.Kind == StreamKind.Vod ? "yes" : "no"),
        };

        if (request.Kind == StreamKind.Vod)
        {
            // D4: movies read 30 s ahead; live keeps the global 10 s (MpvDefaults) so zapping stays quick. With cache=yes mpv's
            // cache-secs (default: very high) overrides demuxer-readahead-secs, so both are set. The one global cap on
            // memory is demuxer-max-bytes (Settings -> Buffer size), for live and VOD alike.
            options.Add(new("cache-secs", "30"));
            options.Add(new("demuxer-readahead-secs", "30"));
        }

        if (!string.IsNullOrEmpty(request.UserAgent))
        {
            options.Add(new("user-agent", request.UserAgent));
        }

        if (!string.IsNullOrEmpty(request.Referrer))
        {
            options.Add(new("referrer", request.Referrer));
        }

        if (startSeconds is > 0)
        {
            options.Add(new("start", startSeconds.Value.ToString("0.###", CultureInfo.InvariantCulture)));
        }

        return ["loadfile", request.Url, "replace", "-1", MpvOptionList.Build(options)];
    }
}
