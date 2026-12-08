# Agent-only loopback "Xtream" server for the M4 demo library (captures and timings only), 127.0.0.1 only:
#   /player_api.php?username=demo&password=demo            login (auth 1, Active, one year ahead); other credentials -> {"user_info":{"auth":0}}
#   ...&action=get_live_categories|get_vod_categories|get_series_categories|get_live_streams|get_vod_streams|get_series
#                                                        the pre-generated <Root>\library\<action>.json, streamed from disk
#   ...&action=get_vod_info&vod_id=N / get_series_info&series_id=N   generated from N (every 13th id answers 500: error state)
#   /movie/demo/demo/<id>.<ext>, /series/demo/demo/<id>.<ext>        <Root>\media\clip.mkv with Range support (206 + Content-Range)
#   /poster/<n>.png (2:3), ?w=1280 (16:9 backdrop)       generated; every 50th is 404 (placeholder state)
#   /live/demo/demo/<id>.ts                              404 (live demo channels use the playlist profile)
# One thread per connection (mpv opens several requests at once), Connection: close. Stop it with Stop-Process.
# Build the library files first: make-demo-root.ps1 -Library.
param([int]$Port = 8798, [Parameter(Mandatory = $true)][string]$Root)
$ErrorActionPreference = 'Stop'
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

public static class DemoXtream
{
    static string root;
    static readonly string[] Plots = {
        "A quiet town wakes to find every clock stopped at the same minute, and one night-shift clerk sets out to learn why.",
        "Two rival chefs are snowed in together at a mountain inn and must cook for forty stranded travellers with almost nothing in the pantry. Over three days they trade recipes, grudges and, finally, a restaurant.",
        "When a retired pilot is asked to fly one last cargo run, the manifest turns out to be anything but cargo.",
        "A documentary-style drama following a year in the life of a harbour pilot, shot entirely on location.",
        "Un detective cansado regresa a su ciudad natal para resolver un caso que nadie quiere reabrir.",
        "\u0388\u03bd\u03b1\u03c2 \u03b3\u03ad\u03c1\u03bf\u03c2 \u03c6\u03b1\u03c1\u03bf\u03c6\u03cd\u03bb\u03b1\u03ba\u03b1\u03c2 \u03ba\u03c1\u03b1\u03c4\u03ac \u03ad\u03bd\u03b1 \u03bc\u03c5\u03c3\u03c4\u03b9\u03ba\u03cc \u03c0\u03bf\u03c5 \u03b1\u03bb\u03bb\u03ac\u03b6\u03b5\u03b9 \u03c4\u03b7 \u03b6\u03c9\u03ae \u03b5\u03bd\u03cc\u03c2 \u03bf\u03bb\u03cc\u03ba\u03bb\u03b7\u03c1\u03bf\u03c5 \u03bd\u03b7\u03c3\u03b9\u03bf\u03cd.",
        "\u0413\u0440\u0443\u043f\u043f\u0430 \u0441\u0442\u0443\u0434\u0435\u043d\u0442\u043e\u0432 \u043d\u0430\u0445\u043e\u0434\u0438\u0442 \u0432 \u0441\u0442\u0430\u0440\u043e\u043c \u0430\u0440\u0445\u0438\u0432\u0435 \u043f\u0438\u0441\u044c\u043c\u043e, \u043a\u043e\u0442\u043e\u0440\u043e\u0435 \u043c\u0435\u043d\u044f\u0435\u0442 \u0432\u0441\u0451, \u0447\u0442\u043e \u043e\u043d\u0438 \u0437\u043d\u0430\u043b\u0438 \u043e \u0441\u0432\u043e\u0451\u043c \u0433\u043e\u0440\u043e\u0434\u0435."
    };
    static readonly string[] Names = { "Ana Torres", "Lukas Wei\u00df", "Eleni Papadaki", "Mikhail Orlov", "Chlo\u00e9 Martin", "Kemal Ayd\u0131n", "Sofia Rossi", "James Whitfield", "Aiko Tanaka", "Priya Nair" };
    static readonly string[] Genres = { "Drama", "Comedy", "Thriller", "Documentary", "Action", "Family", "Sci-Fi", "Romance" };

    public static void Run(int port, string demoRoot)
    {
        root = demoRoot;
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start(128);
        Console.WriteLine("demo xtream server on http://127.0.0.1:" + port + "/");
        while (true)
        {
            var client = listener.AcceptTcpClient();
            ThreadPool.QueueUserWorkItem(delegate { Handle(client); });
        }
    }

    static void Handle(TcpClient client)
    {
        try
        {
            client.NoDelay = true;
            using (client)
            using (var stream = client.GetStream())
            {
                var reader = new StreamReader(stream, Encoding.ASCII, false, 4096, true);
                var request = reader.ReadLine();
                if (string.IsNullOrEmpty(request)) return;
                string range = null;
                string line;
                while (!string.IsNullOrEmpty(line = reader.ReadLine()))
                {
                    if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) range = line.Substring(6).Trim();
                }
                var parts = request.Split(' ');
                Route(stream, parts[0], parts.Length > 1 ? parts[1] : "/", range);
            }
        }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { Console.WriteLine("request failed: " + ex.GetType().Name); }
    }

    static Dictionary<string, string> Query(string q)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in q.Split(new[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = pair.Split(new[] { '=' }, 2);
            d[Uri.UnescapeDataString(kv[0])] = kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "";
        }
        return d;
    }

    static void Send(Stream s, string status, string type, byte[] body, string extra, bool head)
    {
        var h = "HTTP/1.1 " + status + "\r\nContent-Type: " + type + "\r\nContent-Length: " + body.Length + "\r\n" + extra + "Connection: close\r\n\r\n";
        var bytes = Encoding.ASCII.GetBytes(h);
        s.Write(bytes, 0, bytes.Length);
        if (!head && body.Length > 0) s.Write(body, 0, body.Length);
        s.Flush();
    }

    static void Json(Stream s, string json, bool head) { Send(s, "200 OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), "", head); }

    static void Route(Stream s, string method, string target, string range)
    {
        var head = method == "HEAD";
        var qi = target.IndexOf('?');
        var path = qi < 0 ? target : target.Substring(0, qi);
        var q = Query(qi < 0 ? "" : target.Substring(qi + 1));
        string v;
        if (path == "/player_api.php")
        {
            string u, p;
            q.TryGetValue("username", out u); q.TryGetValue("password", out p);
            if (u != "demo" || p != "demo") { Json(s, "{\"user_info\":{\"auth\":0}}", head); return; }
            q.TryGetValue("action", out v);
            if (string.IsNullOrEmpty(v))
            {
                var exp = DateTimeOffset.UtcNow.AddYears(1).ToUnixTimeSeconds();
                Json(s, "{\"user_info\":{\"username\":\"demo\",\"auth\":1,\"status\":\"Active\",\"exp_date\":\"" + exp + "\",\"is_trial\":\"0\",\"active_cons\":\"0\",\"max_connections\":\"2\",\"allowed_output_formats\":[\"m3u8\",\"ts\"]},\"server_info\":{\"url\":\"127.0.0.1\"}}", head);
                return;
            }
            if (v == "get_live_categories" || v == "get_vod_categories" || v == "get_series_categories" || v == "get_live_streams" || v == "get_vod_streams" || v == "get_series")
            {
                var file = Path.Combine(root, "library", v + ".json");
                if (!File.Exists(file)) { Send(s, "404 Not Found", "text/plain", new byte[0], "", head); return; }
                using (var f = File.OpenRead(file))
                {
                    var h = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " + f.Length + "\r\nConnection: close\r\n\r\n");
                    s.Write(h, 0, h.Length);
                    if (!head) f.CopyTo(s, 1 << 20);
                }
                return;
            }
            int id;
            if (v == "get_vod_info" && q.TryGetValue("vod_id", out v) && int.TryParse(v, out id)) { if (id % 13 == 0) Send(s, "500 Internal Server Error", "text/plain", new byte[0], "", head); else Json(s, VodInfo(id), head); return; }
            if (q.TryGetValue("action", out v) && v == "get_series_info" && q.TryGetValue("series_id", out v) && int.TryParse(v, out id)) { if (id % 13 == 0) Send(s, "500 Internal Server Error", "text/plain", new byte[0], "", head); else Json(s, SeriesInfo(id), head); return; }
            Json(s, "[]", head);
            return;
        }
        if (path.StartsWith("/movie/demo/demo/") || path.StartsWith("/series/demo/demo/")) { Media(s, range, head); return; }
        if (path.StartsWith("/poster/") && path.EndsWith(".png"))
        {
            int n;
            if (!int.TryParse(path.Substring(8, path.Length - 12), out n) || n % 50 == 0) { Send(s, "404 Not Found", "text/plain", new byte[0], "", head); return; }
            string w; q.TryGetValue("w", out w);
            Send(s, "200 OK", "image/png", Poster(n, w == "1280"), "", head);
            return;
        }
        Send(s, "404 Not Found", "text/plain", new byte[0], "", head);
    }

    static void Media(Stream s, string range, bool head)
    {
        var file = Path.Combine(root, "media", "clip.mkv");
        if (!File.Exists(file)) { Send(s, "404 Not Found", "text/plain", new byte[0], "", head); return; }
        using (var f = File.OpenRead(file))
        {
            long len = f.Length, a = 0, b = len - 1;
            var partial = false;
            if (range != null && range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                var r = range.Substring(6).Split(',')[0].Split('-');
                if (r[0].Length > 0)
                {
                    a = long.Parse(r[0], CultureInfo.InvariantCulture);
                    if (r.Length > 1 && r[1].Length > 0) b = Math.Min(len - 1, long.Parse(r[1], CultureInfo.InvariantCulture));
                }
                else if (r.Length > 1 && r[1].Length > 0) { a = Math.Max(0, len - long.Parse(r[1], CultureInfo.InvariantCulture)); }
                partial = true;
            }
            if (a >= len) { Send(s, "416 Range Not Satisfiable", "text/plain", new byte[0], "Content-Range: bytes */" + len + "\r\n", head); return; }
            var count = b - a + 1;
            var h = (partial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n") + "Content-Type: video/x-matroska\r\nAccept-Ranges: bytes\r\nContent-Length: " + count + "\r\n"
                + (partial ? "Content-Range: bytes " + a + "-" + b + "/" + len + "\r\n" : "") + "Connection: close\r\n\r\n";
            var hb = Encoding.ASCII.GetBytes(h);
            s.Write(hb, 0, hb.Length);
            if (head) return;
            f.Seek(a, SeekOrigin.Begin);
            var buffer = new byte[1 << 20];
            while (count > 0)
            {
                var read = f.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
                if (read <= 0) break;
                s.Write(buffer, 0, read);
                count -= read;
            }
        }
    }

    static string Esc(string t) { return t.Replace("\\", "\\\\").Replace("\"", "\\\""); }

    static string VodInfo(int id)
    {
        var plot = Plots[id % Plots.Length] + (id % 5 == 0 ? " " + Plots[(id + 1) % Plots.Length] + " " + Plots[(id + 2) % Plots.Length] : "");
        var cast = Names[id % Names.Length] + ", " + Names[(id * 3 + 1) % Names.Length] + ", " + Names[(id * 7 + 2) % Names.Length] + ", " + Names[(id * 5 + 3) % Names.Length];
        var year = 1950 + (id * 7) % 77;
        return "{\"info\":{\"movie_image\":\"http://127.0.0.1:8798/poster/" + id + ".png\",\"backdrop_path\":[\"http://127.0.0.1:8798/poster/" + id + ".png?w=1280\"],"
            + "\"plot\":\"" + Esc(plot) + "\",\"cast\":\"" + Esc(cast) + "\",\"director\":\"" + Esc(Names[(id * 2) % Names.Length]) + "\",\"genre\":\"" + Genres[id % Genres.Length] + ", " + Genres[(id + 1 + (id / 8) % 7) % Genres.Length]
            + "\",\"releasedate\":\"" + year + "-0" + (1 + id % 9) + "-1" + (id % 9) + "\",\"duration_secs\":600,\"duration\":\"00:10:00\",\"rating\":\"" + (5 + (id * 7) % 50 / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + "\"},"
            + "\"movie_data\":{\"stream_id\":" + id + ",\"name\":\"Movie " + id + "\",\"container_extension\":\"mkv\"}}";
    }

    static string SeriesInfo(int id)
    {
        var sb = new StringBuilder();
        sb.Append("{\"info\":{\"cover\":\"http://127.0.0.1:8798/poster/" + id + ".png\",\"backdrop_path\":[\"http://127.0.0.1:8798/poster/" + id + ".png?w=1280\"],\"plot\":\"" + Esc(Plots[id % Plots.Length])
            + "\",\"cast\":\"" + Esc(Names[id % Names.Length] + ", " + Names[(id * 3 + 1) % Names.Length]) + "\",\"director\":\"" + Esc(Names[(id * 2) % Names.Length]) + "\",\"genre\":\"" + Genres[id % Genres.Length]
            + "\",\"last_modified\":\"1700000000\"},\"episodes\":{");
        var seasons = 1 + id % 8;
        var k = 0;
        var first = true;
        for (var season = id % 7 == 0 ? 0 : 1; season <= seasons; season++)
        {
            var count = season == 0 ? 3 : 6 + (id * (season + 3) * 7) % 19;
            if (!first) sb.Append(',');
            first = false;
            sb.Append("\"" + season + "\":[");
            for (var e = 1; e <= count; e++)
            {
                k++;
                if (e > 1) sb.Append(',');
                var title = season == 0 ? "Special " + e : "Episode " + e + (e % 5 == 0 ? ": A Longer Title For The Fifth Instalment Of The Season" : "");
                sb.Append("{\"id\":\"" + (id * 1000 + k) + "\",\"episode_num\":" + e + ",\"title\":\"" + title + "\",\"container_extension\":\"mkv\",\"season\":" + season
                    + ",\"info\":{\"duration_secs\":600,\"plot\":\"" + Esc(Plots[(id + k) % Plots.Length]) + "\",\"movie_image\":\"http://127.0.0.1:8798/poster/" + id + ".png?w=1280\"}}");
            }
            sb.Append(']');
        }
        sb.Append("}}");
        return sb.ToString();
    }

    static readonly Color[] Colors = {
        ColorTranslator.FromHtml("#E53935"), ColorTranslator.FromHtml("#1E88E5"), ColorTranslator.FromHtml("#43A047"), ColorTranslator.FromHtml("#FB8C00"),
        ColorTranslator.FromHtml("#8E24AA"), ColorTranslator.FromHtml("#00897B"), ColorTranslator.FromHtml("#3949AB"), ColorTranslator.FromHtml("#F4511E") };

    static byte[] Poster(int n, bool wide)
    {
        int w = wide ? 1280 : 200, h = wide ? 720 : 300;
        using (var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb))
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using (var brush = new LinearGradientBrush(new Rectangle(0, 0, w, h), Colors[n % Colors.Length], Colors[(n / 8 + 3) % Colors.Length], 60f))
                g.FillRectangle(brush, 0, 0, w, h);
            using (var font = new Font("Segoe UI", Math.Min(h / 4f, w * 0.9f / (n.ToString(CultureInfo.InvariantCulture).Length * 0.62f)), FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString(n.ToString(CultureInfo.InvariantCulture), font, Brushes.White, new RectangleF(0, 0, w, h), fmt);
            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }
    }
}
'@
[DemoXtream]::Run($Port, $Root)
