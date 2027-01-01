using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace playroom.Services;

/// <summary>
/// Loopback HTTP/HTTPS CONNECT proxy that validates every resolved destination IP against
/// <see cref="LinkImport.IsPublicAddress"/> so yt-dlp and ffmpeg cannot reach localhost or LAN
/// services via HTTP redirects, embedded video URLs, HLS/DASH manifests, or DNS rebinding.
/// </summary>
internal sealed class PublicOnlyHttpProxy : IDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    private static readonly byte[] ForbiddenResponse =
        "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();
    private static readonly byte[] BadRequestResponse =
        "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();
    private static readonly byte[] BadGatewayResponse =
        "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray();
    private static readonly byte[] ConnectedResponse =
        "HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray();

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolver;
    private int _blockedRequests;
    private int _disposed;

    public PublicOnlyHttpProxy(Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null)
    {
        _resolver = resolver ?? Dns.GetHostAddressesAsync;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoopAsync(_shutdown.Token);
    }

    public int Port { get; }
    public string ProxyUri => $"http://127.0.0.1:{Port}";
    public int BlockedRequests => Volatile.Read(ref _blockedRequests);

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = HandleClientAsync(client, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var clientStream = client.GetStream();
                using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                headerCts.CancelAfter(TimeSpan.FromSeconds(15));

                var read = await ReadHeadersAsync(clientStream, headerCts.Token).ConfigureAwait(false);
                if (read is null)
                {
                    return;
                }

                var (headerText, leftover) = read.Value;
                var lines = headerText.Split("\r\n");
                if (lines.Length == 0)
                {
                    await WriteResponseAsync(clientStream, BadRequestResponse, ct).ConfigureAwait(false);
                    return;
                }

                var requestLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                if (requestLine.Length < 3)
                {
                    await WriteResponseAsync(clientStream, BadRequestResponse, ct).ConfigureAwait(false);
                    return;
                }

                var method = requestLine[0];
                var target = requestLine[1];
                if (string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleConnectAsync(clientStream, target, leftover, ct).ConfigureAwait(false);
                }
                else
                {
                    await HandleHttpForwardAsync(clientStream, method, target, lines, leftover, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    private async Task HandleConnectAsync(NetworkStream clientStream, string authority, ReadOnlyMemory<byte> leftover,
        CancellationToken ct)
    {
        if (!TryParseAuthority(authority, out var host, out var port))
        {
            await WriteResponseAsync(clientStream, BadRequestResponse, ct).ConfigureAwait(false);
            return;
        }

        var addresses = await ResolvePublicAddressesAsync(host, ct).ConfigureAwait(false);
        if (addresses is null)
        {
            Interlocked.Increment(ref _blockedRequests);
            await WriteResponseAsync(clientStream, ForbiddenResponse, ct).ConfigureAwait(false);
            return;
        }

        using var upstream = await ConnectValidatedAsync(addresses, port, ct).ConfigureAwait(false);
        if (upstream is null)
        {
            await WriteResponseAsync(clientStream, BadGatewayResponse, ct).ConfigureAwait(false);
            return;
        }

        await WriteResponseAsync(clientStream, ConnectedResponse, ct).ConfigureAwait(false);
        var upstreamStream = upstream.GetStream();
        if (!leftover.IsEmpty)
        {
            await upstreamStream.WriteAsync(leftover, ct).ConfigureAwait(false);
        }

        await RelayAsync(clientStream, upstreamStream, ct).ConfigureAwait(false);
    }

    private async Task HandleHttpForwardAsync(NetworkStream clientStream, string method, string target,
        string[] lines, ReadOnlyMemory<byte> leftover, CancellationToken ct)
    {
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(uri.IdnHost))
        {
            Interlocked.Increment(ref _blockedRequests);
            await WriteResponseAsync(clientStream, ForbiddenResponse, ct).ConfigureAwait(false);
            return;
        }

        var addresses = await ResolvePublicAddressesAsync(uri.IdnHost, ct).ConfigureAwait(false);
        if (addresses is null)
        {
            Interlocked.Increment(ref _blockedRequests);
            await WriteResponseAsync(clientStream, ForbiddenResponse, ct).ConfigureAwait(false);
            return;
        }

        using var upstream = await ConnectValidatedAsync(addresses, uri.Port, ct).ConfigureAwait(false);
        if (upstream is null)
        {
            await WriteResponseAsync(clientStream, BadGatewayResponse, ct).ConfigureAwait(false);
            return;
        }

        var sb = new StringBuilder();
        sb.Append(method).Append(' ').Append(uri.PathAndQuery).Append(" HTTP/1.1\r\n");
        var hasHost = false;
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0) continue;
            if (line.StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))
            {
                hasHost = true;
            }

            sb.Append(line).Append("\r\n");
        }

        if (!hasHost)
        {
            sb.Append("Host: ").Append(uri.Authority).Append("\r\n");
        }

        sb.Append("Connection: close\r\n\r\n");

        var upstreamStream = upstream.GetStream();
        await upstreamStream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct).ConfigureAwait(false);
        if (!leftover.IsEmpty)
        {
            await upstreamStream.WriteAsync(leftover, ct).ConfigureAwait(false);
        }

        await RelayAsync(clientStream, upstreamStream, ct).ConfigureAwait(false);
    }

    private async Task<IPAddress[]?> ResolvePublicAddressesAsync(string host, CancellationToken ct)
    {
        var trimmed = host.Trim();
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
        {
            trimmed = trimmed[1..^1];
        }

        if (trimmed.Length == 0)
        {
            return null;
        }

        if (IPAddress.TryParse(trimmed, out var literal))
        {
            return LinkImport.IsPublicAddress(literal) ? [literal] : null;
        }

        IPAddress[] addresses;
        try
        {
            addresses = await _resolver(trimmed, ct).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            return null;
        }

        return addresses.Length > 0 && addresses.All(LinkImport.IsPublicAddress) ? addresses : null;
    }

    private static async Task<TcpClient?> ConnectValidatedAsync(IPAddress[] addresses, int port, CancellationToken ct)
    {
        foreach (var address in addresses)
        {
            var upstream = new TcpClient(address.AddressFamily);
            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(TimeSpan.FromSeconds(15));
                await upstream.ConnectAsync(address, port, connectCts.Token).ConfigureAwait(false);
                upstream.NoDelay = true;
                return upstream;
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                upstream.Dispose();
                if (ct.IsCancellationRequested) return null;
            }
        }

        return null;
    }

    private static async Task RelayAsync(NetworkStream client, NetworkStream upstream, CancellationToken ct)
    {
        using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var c2u = CopyHalfAsync(client, upstream, link);
        var u2c = CopyHalfAsync(upstream, client, link);
        await Task.WhenAll(c2u, u2c).ConfigureAwait(false);
    }

    private static async Task CopyHalfAsync(NetworkStream from, NetworkStream to, CancellationTokenSource link)
    {
        try
        {
            await from.CopyToAsync(to, 16 * 1024, link.Token).ConfigureAwait(false);
            to.Socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            await link.CancelAsync().ConfigureAwait(false);
        }
    }

    private static async Task<(string Headers, ReadOnlyMemory<byte> Leftover)?> ReadHeadersAsync(
        NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[MaxHeaderBytes];
        var filled = 0;
        while (filled < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(filled, buffer.Length - filled), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return null;
            }

            filled += n;
            var end = FindHeaderEnd(buffer.AsSpan(0, filled));
            if (end >= 0)
            {
                var headerText = Encoding.ASCII.GetString(buffer, 0, end);
                var bodyOffset = end + 4;
                var leftover = bodyOffset < filled
                    ? new ReadOnlyMemory<byte>(buffer, bodyOffset, filled - bodyOffset)
                    : ReadOnlyMemory<byte>.Empty;
                return (headerText, leftover);
            }
        }

        return null;
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i <= data.Length - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static bool TryParseAuthority(string authority, out string host, out int port)
    {
        host = "";
        port = 0;
        if (string.IsNullOrWhiteSpace(authority)) return false;

        int colon;
        if (authority[0] == '[')
        {
            var close = authority.IndexOf(']');
            if (close < 0 || close + 2 >= authority.Length || authority[close + 1] != ':') return false;
            host = authority[1..close];
            colon = close + 1;
        }
        else
        {
            colon = authority.LastIndexOf(':');
            if (colon <= 0 || colon == authority.Length - 1) return false;
            host = authority[..colon];
        }

        return int.TryParse(authority[(colon + 1)..], out port) && port is > 0 and <= 65535;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, byte[] response, CancellationToken ct)
    {
        await stream.WriteAsync(response, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _shutdown.Cancel();
        try { _listener.Stop(); } catch (SocketException) { }
        _shutdown.Dispose();
    }
}
