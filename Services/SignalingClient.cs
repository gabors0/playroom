using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace playroom.Services;

/// <summary>WebRTC setup and connection events. Room commands and media use a separate transport.</summary>
internal sealed record SignalFrame(string Type, string? PeerId = null, string? Sdp = null,
    string? Candidate = null, string? SdpMid = null, int? SdpMLineIndex = null,
    string? Error = null, long? ExpiresAt = null);

/// <summary>One temporary signaling connection for a room owner or a prospective listener.</summary>
internal sealed class SignalingClient : IAsyncDisposable
{
    private const int MaxFrameBytes = 32 * 1024;
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        MaxResponseContentBufferSize = 4096
    };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ClientWebSocket _socket;
    private readonly byte[] _buffer = new byte[MaxFrameBytes + 1];
    private readonly SemaphoreSlim _writer = new(1, 1);
    private int _disposed;

    public string Code { get; }
    public Uri Origin { get; }
    public string PeerId { get; }
    public bool IsHost => PeerId == "host";
    public DateTimeOffset ExpiresAt { get; }

    private SignalingClient(ClientWebSocket socket, Uri origin, string code, string peerId, DateTimeOffset expiresAt)
    {
        _socket = socket;
        Origin = origin;
        Code = code;
        PeerId = peerId;
        ExpiresAt = expiresAt;
    }

    public static Uri ServiceUri(string input)
    {
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) ||
            !(uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback) ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 ||
            uri.Fragment.Length != 0 || uri.Port == 0)
        {
            throw new InvalidDataException("Use an HTTPS service address or HTTP on localhost, without a path.");
        }

        return uri;
    }

    public static async Task<SignalingClient> OpenAsync(string service, string? code, CancellationToken cancellation)
    {
        var origin = ServiceUri(service);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        var host = code is null;
        if (!host)
        {
            code = HostedRoom.NormalizeCode(code!);
        }

        using var response = host
            ? await Http.PostAsync(new Uri(origin, "rooms"), null, limit.Token)
            : await Http.GetAsync(new Uri(origin, $"rooms/{code}"), limit.Token);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidDataException(response.StatusCode switch
            {
                HttpStatusCode.NotFound => "Internet code not found or expired.",
                HttpStatusCode.TooManyRequests => "Too many requests. Try again in a minute.",
                _ => "The signaling service could not open this room."
            });
        }

        var room = JsonSerializer.Deserialize<Registration>(await response.Content.ReadAsByteArrayAsync(limit.Token), Json);
        if (room?.Code is null || HostedRoom.NormalizeCode(room.Code) != room.Code ||
            !host && code != room.Code || host && (room.HostToken is not { Length: 64 } ||
                !IsHex(room.HostToken)))
        {
            throw new InvalidDataException("Invalid signaling service response.");
        }

        var socket = new ClientWebSocket();
        try
        {
            var url = new UriBuilder(origin)
            {
                Scheme = origin.Scheme == "https" ? "wss" : "ws",
                Port = origin.Port,
                Path = $"/rooms/{room.Code}/signal"
            };
            if (host)
            {
                socket.Options.SetRequestHeader("Authorization",
                    new AuthenticationHeaderValue("Bearer", room.HostToken).ToString());
            }

            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
            await socket.ConnectAsync(url.Uri, Http, limit.Token);
            var ready = await ReceiveAsync(socket, new byte[4096], limit.Token);
            if (ready is not { Type: "ready", PeerId: { } id, ExpiresAt: > 0 and <= 253402300799999 } ||
                !(host ? id == "host" : Guid.TryParseExact(id, "D", out _)))
            {
                throw new InvalidDataException("The signaling service did not confirm the connection.");
            }

            return new SignalingClient(socket, origin, room.Code, id, DateTimeOffset.FromUnixTimeMilliseconds(ready.ExpiresAt.Value));
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool IsHex(string value)
    {
        foreach (var character in value)
        {
            if (!Uri.IsHexDigit(character)) return false;
        }

        return true;
    }

    public Task<SignalFrame?> ReceiveAsync(CancellationToken cancellation) =>
        ReceiveAsync(_socket, _buffer, cancellation);

    private static async Task<SignalFrame?> ReceiveAsync(ClientWebSocket socket, byte[] buffer,
        CancellationToken cancellation)
    {
        var used = 0;
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(used), cancellation);
            if (part.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            used += part.Count;
            if (part.MessageType != WebSocketMessageType.Text || used >= buffer.Length)
            {
                throw new InvalidDataException("Invalid signaling message.");
            }

            if (part.EndOfMessage)
            {
                return JsonSerializer.Deserialize<SignalFrame>(buffer.AsSpan(0, used), Json)
                    ?? throw new InvalidDataException("Missing signaling message.");
            }
        }
    }

    public async Task SendAsync(SignalFrame frame, CancellationToken cancellation)
    {
        if (frame.Type != "ice" && frame.Type != (IsHost ? "offer" : "answer") ||
            (IsHost ? !Guid.TryParseExact(frame.PeerId, "D", out _) : frame.PeerId is not null))
        {
            throw new InvalidDataException("Invalid signaling message or destination.");
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, Json);
        if (bytes.Length > MaxFrameBytes) throw new InvalidDataException("Signaling message is too large.");
        await _writer.WaitAsync(cancellation);
        try
        {
            await _socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, cancellation);
        }
        finally
        {
            _writer.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await _writer.WaitAsync(limit.Token);
            try
            {
                if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", limit.Token);
                }
            }
            finally
            {
                _writer.Release();
            }
        }
        catch (Exception ex) when (IsConnectionError(ex))
        {
            // the service may already have expired this code
        }
        finally
        {
            _socket.Dispose();
        }
    }

    public static bool IsConnectionError(Exception ex) =>
        ex is HttpRequestException or WebSocketException || RoomSession.IsConnectionError(ex);

    /// <summary>Only a create response includes a single-use host claim.</summary>
    private sealed record Registration(string? Code, string? HostToken);
}
