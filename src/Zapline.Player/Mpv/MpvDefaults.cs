namespace Zapline.Player.Mpv;

/// <summary>Global mpv options (spec §5.3). Per-stream options go through <see cref="LoadCommand"/>.</summary>
public static class MpvDefaults
{
    public static IReadOnlyDictionary<string, string> Options { get; } = new Dictionary<string, string>
    {
        ["config"] = "no",
        ["terminal"] = "no",
        ["idle"] = "yes",
        ["input-default-bindings"] = "no",
        ["input-vo-keyboard"] = "no",
        ["ytdl"] = "no",
        // No user/third-party Lua from %APPDATA%\mpv\scripts, and none of mpv's built-in UI scripts or hooks.
        ["load-scripts"] = "no",
        ["load-auto-profiles"] = "no",
        ["load-stats-overlay"] = "no",
        ["load-console"] = "no",
        ["osc"] = "no",
        ["load-select"] = "no",
        ["load-positioning"] = "no",
        ["load-commands"] = "no",
        ["vo"] = "libmpv",
        // The render API runs on the UI thread; never block it (mpv_render_context_render waits up to this long).
        ["video-timing-offset"] = "0",
        ["hwdec"] = "auto-safe",
        // Interlaced frames only (mpv's default is "no": 1080i would play woven at 25 fps). With d3d11va this is the GPU d3d11vpp
        // filter at field rate and stays zero-copy; bwdif on software frames. Film mode turns it off (PlayerService.ApplyFilm).
        ["deinterlace"] = "auto",
        ["cache"] = "yes",
        ["demuxer-max-bytes"] = "64MiB",
        // D4 live read-ahead. cache-secs must be set too: with cache=yes it overrides demuxer-readahead-secs (VOD raises both per load).
        ["cache-secs"] = "10",
        ["demuxer-readahead-secs"] = "10",
        ["cache-pause-wait"] = "2",
        ["network-timeout"] = "15",
        ["stream-lavf-o"] = "reconnect=1,reconnect_streamed=1,reconnect_on_network_error=1,reconnect_delay_max=5",
        ["keep-open"] = "no",
    };
}
