using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;
using Google.Protobuf;
using Zeroconf;

namespace Zapline.App.Services.Casting;

public sealed record CastDevice(string Name, IPAddress Address, int Port);

/// <summary>Cast V2 control connection. Media is delivered separately through a receiver-scoped relay.</summary>
internal sealed class CastConnection : IDisposable
{
    private const string Receiver = "receiver-0";
    private const string DefaultApp = "CC1AD845";
    private const string ConnectionNamespace = "urn:x-cast:com.google.cast.tp.connection";
    private const string HeartbeatNamespace = "urn:x-cast:com.google.cast.tp.heartbeat";
    private const string ReceiverNamespace = "urn:x-cast:com.google.cast.receiver";
    private const string MediaNamespace = "urn:x-cast:com.google.cast.media";
    private const int MaxFrame = 64 * 1024;

    private readonly TcpClient _socket = new(AddressFamily.InterNetwork);
    private SslStream? _stream;
    private string? _transport;
    private string? _session;
    private int _requestId;

    private CastConnection() { }

    public IPAddress LocalAddress => ((IPEndPoint)_socket.Client.LocalEndPoint!).Address;

    public static async Task<IReadOnlyList<CastDevice>> DiscoverAsync(CancellationToken cancellation)
    {
        const string serviceName = "_googlecast._tcp.local.";
        var hosts = await ZeroconfResolver.ResolveAsync(serviceName, TimeSpan.FromSeconds(4), cancellationToken: cancellation);
        var devices = new Dictionary<IPAddress, CastDevice>();
        foreach (var host in hosts)
        {
            foreach (var service in host.Services.Values)
            {
                if (service.Port is <= 0 or > 65535)
                    continue;
                var name = service.Properties?.SelectMany(p => p).FirstOrDefault(p => p.Key == "fn").Value;
                if (string.IsNullOrWhiteSpace(name))
                    continue;
                foreach (var address in host.IPAddresses)
                {
                    if (IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                        devices.TryAdd(ip, new CastDevice(name, ip, service.Port));
                }
            }
        }
        return devices.Values.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public static async Task<CastConnection> OpenAsync(CastDevice device, CancellationToken cancellation)
    {
        var connection = new CastConnection();
        try
        {
            await connection._socket.ConnectAsync(device.Address, device.Port, cancellation);
            // Cast devices present a self-signed TLS certificate. Send only an expiring local relay URL
            // that serves the selected receiver's IP. Provider URLs and credentials never use this channel.
            connection._stream = new SslStream(connection._socket.GetStream(), false, (_, _, _, _) => true);
            await connection._stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = device.Address.ToString()
            }, cancellation);
            await connection.SendAsync(Receiver, ConnectionNamespace, new { type = "CONNECT" }, cancellation);
            var id = ++connection._requestId;
            var response = await connection.RequestAsync(Receiver, ReceiverNamespace, new { type = "GET_STATUS", requestId = id }, id, cancellation);
            if (!connection.ReadApplication(response))
            {
                id = ++connection._requestId;
                response = await connection.RequestAsync(Receiver, ReceiverNamespace,
                    new { type = "LAUNCH", appId = DefaultApp, requestId = id }, id, cancellation);
                while (!connection.ReadApplication(response))
                {
                    await Task.Delay(350, cancellation);
                    id = ++connection._requestId;
                    response = await connection.RequestAsync(Receiver, ReceiverNamespace, new { type = "GET_STATUS", requestId = id }, id, cancellation);
                }
            }
            await connection.SendAsync(connection._transport!, ConnectionNamespace, new { type = "CONNECT" }, cancellation);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public async Task<(int Volume, bool Muted)> PrepareAudioAsync(int volume, bool muted, CancellationToken cancellation)
    {
        var id = ++_requestId;
        var response = await RequestAsync(Receiver, ReceiverNamespace, new { type = "GET_STATUS", requestId = id }, id, cancellation);
        var audio = response.GetProperty("status").GetProperty("volume");
        var level = audio.GetProperty("level").GetDouble();
        var receiverMuted = audio.GetProperty("muted").GetBoolean();
        var target = InitialAudio(level, receiverMuted, volume, muted);
        if (target.Muted && !receiverMuted)
            await SetVolumeAsync(new { muted = true }, cancellation);
        if (target.Level < level)
            await SetVolumeAsync(new { level = target.Level }, cancellation);
        return ((int)Math.Round(target.Level * 100), target.Muted);
    }

    internal static (double Level, bool Muted) InitialAudio(double receiverLevel, bool receiverMuted, int volume, bool muted) =>
        (Math.Min(receiverLevel, Math.Clamp(volume, 0, 100) / 100.0), receiverMuted || muted);

    public async Task<CastStatus?> LoadAsync(Uri url, string contentType, string title, bool live, double start, CancellationToken cancellation)
    {
        var id = ++_requestId;
        var response = await RequestAsync(_transport!, MediaNamespace, new
        {
            type = "LOAD",
            requestId = id,
            sessionId = _session,
            autoplay = true,
            currentTime = start,
            media = new
            {
                contentId = url.AbsoluteUri,
                contentType,
                streamType = live ? "LIVE" : "BUFFERED",
                metadata = new { metadataType = 0, title },
            },
        }, id, cancellation);
        return CastStatus.FromResponse(response);
    }

    public async Task<CastStatus?> ControlAsync(string command, long? mediaSession, double? seconds, CancellationToken cancellation)
    {
        var id = ++_requestId;
        var message = new Dictionary<string, object> { ["type"] = command, ["requestId"] = id };
        if (mediaSession is { } session)
            message["mediaSessionId"] = session;
        if (seconds is { } position)
            message["currentTime"] = position;
        var response = await RequestAsync(_transport!, MediaNamespace, message, id, cancellation);
        return CastStatus.FromResponse(response);
    }

    public Task<JsonElement> SetVolumeAsync(object volume, CancellationToken cancellation)
    {
        var id = ++_requestId;
        return RequestAsync(Receiver, ReceiverNamespace, new { type = "SET_VOLUME", requestId = id, volume }, id, cancellation);
    }

    private bool ReadApplication(JsonElement response)
    {
        if (!response.TryGetProperty("status", out var status) || !status.TryGetProperty("applications", out var apps))
            return false;
        foreach (var app in apps.EnumerateArray())
        {
            if (app.GetProperty("appId").GetString() != DefaultApp)
                continue;
            _transport = app.GetProperty("transportId").GetString();
            _session = app.GetProperty("sessionId").GetString();
            return !string.IsNullOrEmpty(_transport) && !string.IsNullOrEmpty(_session);
        }
        return false;
    }

    private async Task<JsonElement> RequestAsync(string to, string ns, object command, int requestId, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(18));
        await SendAsync(to, ns, command, timeout.Token);
        var prefix = new byte[4];
        while (true)
        {
            await _stream!.ReadExactlyAsync(prefix, timeout.Token);
            var length = BinaryPrimitives.ReadInt32BigEndian(prefix);
            if (length <= 0 || length > MaxFrame)
                throw new IOException("Invalid Cast frame size.");
            var frame = new byte[length];
            await _stream.ReadExactlyAsync(frame, timeout.Token);
            var (from, receivedNamespace, json) = ReadFrame(frame);
            if (json is null)
                continue;
            using var document = JsonDocument.Parse(json);
            var response = document.RootElement;
            if (response.ValueKind != JsonValueKind.Object)
                continue;
            var type = response.TryGetProperty("type", out var kind) ? kind.GetString() : null;
            if (receivedNamespace == HeartbeatNamespace && type == "PING")
                await SendAsync(from ?? Receiver, HeartbeatNamespace, new { type = "PONG" }, timeout.Token);
            if (receivedNamespace == ConnectionNamespace && type == "CLOSE")
                throw new IOException("The TV closed the Cast connection.");
            if (from != to || receivedNamespace != ns || !response.TryGetProperty("requestId", out var id)
                || !id.TryGetInt32(out var responseId) || responseId != requestId)
                continue;
            if (type is "LAUNCH_ERROR" or "LOAD_FAILED" or "LOAD_CANCELLED" or "INVALID_REQUEST" or "ERROR")
                throw new IOException("The TV rejected the Cast request.");
            return response.Clone();
        }
    }

    private static (string? From, string? Namespace, string? Payload) ReadFrame(byte[] frame)
    {
        using var buffer = new CodedInputStream(frame);
        string? from = null;
        string? ns = null;
        string? payload = null;
        uint tag;
        while ((tag = buffer.ReadTag()) != 0)
        {
            switch (tag)
            {
                case 18: from = buffer.ReadString(); break;
                case 34: ns = buffer.ReadString(); break;
                case 50: payload = buffer.ReadString(); break;
                default: buffer.SkipLastField(); break;
            }
        }
        return (from, ns, payload);
    }

    private async Task SendAsync(string to, string ns, object command, CancellationToken cancellation)
    {
        using var frame = new MemoryStream();
        frame.SetLength(4);
        frame.Position = 4;
        using (var buffer = new CodedOutputStream(frame, leaveOpen: true))
        {
            buffer.WriteTag(1, WireFormat.WireType.Varint);
            buffer.WriteEnum(0);
            buffer.WriteTag(2, WireFormat.WireType.LengthDelimited);
            buffer.WriteString("sender-0");
            buffer.WriteTag(3, WireFormat.WireType.LengthDelimited);
            buffer.WriteString(to);
            buffer.WriteTag(4, WireFormat.WireType.LengthDelimited);
            buffer.WriteString(ns);
            buffer.WriteTag(5, WireFormat.WireType.Varint);
            buffer.WriteEnum(0);
            buffer.WriteTag(6, WireFormat.WireType.LengthDelimited);
            buffer.WriteString(JsonSerializer.Serialize(command));
        }
        var packet = frame.GetBuffer();
        var length = (int)frame.Length;
        BinaryPrimitives.WriteInt32BigEndian(packet, length - 4);
        await _stream!.WriteAsync(packet.AsMemory(0, length), cancellation);
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _socket.Dispose();
    }
}

internal sealed record CastStatus(long SessionId, string? ContentId, string? State, string? IdleReason, double Position, double? Duration)
{
    public static CastStatus? FromResponse(JsonElement response)
    {
        if (!response.TryGetProperty("status", out var entries) || entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() == 0)
            return null;
        var status = entries[0];
        if (!status.TryGetProperty("mediaSessionId", out var session) || !session.TryGetInt64(out var id))
            return null;
        status.TryGetProperty("media", out var media);
        return new CastStatus(id, ReadString(media, "contentId"), ReadString(status, "playerState"),
            ReadString(status, "idleReason"), ReadNumber(status, "currentTime") ?? 0, ReadNumber(media, "duration"));
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static double? ReadNumber(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
}
