using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using playroom.Models;

namespace playroom.Services;

/// <summary>Session-local HTTP endpoint for LibVLC. Serves one byte range per connection.</summary>
internal sealed class LocalMediaProxy : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _connections = new(12);
    private readonly Func<Guid, MediaOffer?> _lookup;
    private readonly Func<Guid, int, CancellationToken, Task<byte[]>> _read;
    private readonly string _origin;
    private readonly TimeSpan _readTimeout;

    public LocalMediaProxy(Func<Guid, MediaOffer?> lookup, Func<Guid, int, CancellationToken, Task<byte[]>> read,
        TimeSpan? readTimeout = null)
    {
        _lookup = lookup;
        _read = read;
        _readTimeout = readTimeout ?? TimeSpan.FromSeconds(20);
        _listener.Start();
        _origin = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _ = Task.Run(AcceptAsync);
    }

    public Uri Url(Guid id) => new($"{_origin}/media/{id:N}");

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                if (!_connections.Wait(0))
                {
                    client.Dispose();
                    continue;
                }

                _ = HandleAsync(client);
            }
        }
        catch (Exception ex) when (RoomMedia.IsTransferError(ex))
        {
            // closing the listener interrupts the pending accept
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
        {
            try
            {
                client.SendBufferSize = 64 * 1024;
                client.NoDelay = true;
                var stream = client.GetStream();
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var input = new byte[8192];
                var count = 0;
                while (count < input.Length)
                {
                    var n = await stream.ReadAsync(input.AsMemory(count), timeout.Token);
                    if (n == 0)
                    {
                        return;
                    }

                    count += n;
                    if (input.AsSpan(0, count).IndexOf("\r\n\r\n"u8) >= 0)
                    {
                        await ServeAsync(stream, Encoding.ASCII.GetString(input, 0, count), timeout);
                        return;
                    }
                }

                await ReplyAsync(stream, "431 Request Header Fields Too Large", timeout.Token);
            }
            catch (Exception ex) when (RoomMedia.IsTransferError(ex))
            {
                // VLC closes the old connection when it seeks or stops
            }
            finally
            {
                _connections.Release();
            }
        }
    }

    private async Task ServeAsync(NetworkStream stream, string request, CancellationTokenSource timeout)
    {
        var lines = request.Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length != 3 || first[0] is not ("GET" or "HEAD"))
        {
            await ReplyAsync(stream, "405 Method Not Allowed", timeout.Token, "Allow: GET, HEAD\r\n");
            return;
        }

        if (!first[1].StartsWith("/media/", StringComparison.Ordinal) ||
            !Guid.TryParseExact(first[1].AsSpan(7), "N", out var id) || _lookup(id) is not { } file)
        {
            await ReplyAsync(stream, "404 Not Found", timeout.Token);
            return;
        }

        var ranges = lines.Skip(1).TakeWhile(line => line.Length > 0)
            .Where(line => line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)).ToArray();
        long start = 0;
        var end = file.Size - 1;
        var partial = ranges.Length != 0;
        var extra = $"Content-Type: {Mime(file.Extension)}\r\n";
        if (partial)
        {
            if (ranges.Length != 1 || !RangeHeaderValue.TryParse(ranges[0][6..].Trim(), out var parsed) ||
                !parsed.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || parsed.Ranges.Count != 1 ||
                parsed.Ranges.First() is not { } range || range.From >= file.Size ||
                (range.From is null && range.To is null or 0))
            {
                await ReplyAsync(stream, "416 Range Not Satisfiable", timeout.Token,
                    $"Content-Range: bytes */{file.Size}\r\n");
                return;
            }

            start = range.From ?? Math.Max(0, file.Size - range.To!.Value);
            if (range.From.HasValue && range.To.HasValue)
            {
                end = Math.Min(end, range.To.Value);
            }

            extra += $"Content-Range: bytes {start}-{end}/{file.Size}\r\n";
        }

        var length = end - start + 1;
        var status = partial ? "206 Partial Content" : "200 OK";
        if (first[0] == "HEAD")
        {
            await ReplyAsync(stream, status, timeout.Token, extra, length);
            return;
        }

        var headersSent = false;
        while (start <= end)
        {
            var index = (int)(start / file.ChunkSize);
            byte[] bytes;
            try
            {
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                readTimeout.CancelAfter(_readTimeout);
                bytes = await _read(id, index, readTimeout.Token);
            }
            catch (Exception ex) when (!headersSent && !_stop.IsCancellationRequested && RoomMedia.IsTransferError(ex))
            {
                await ReplyAsync(stream, "502 Bad Gateway", _stop.Token);
                return;
            }

            if (!headersSent)
            {
                await ReplyAsync(stream, status, _stop.Token, extra, length);
                headersSent = true;
            }

            var offset = (int)(start % file.ChunkSize);
            var take = (int)Math.Min(end - start + 1, bytes.Length - offset);
            // do not time out local writes while LibVLC is paused or draining a low-bitrate stream
            await stream.WriteAsync(bytes.AsMemory(offset, take), _stop.Token);
            start += take;
        }
    }

    private static ValueTask ReplyAsync(NetworkStream stream, string status, CancellationToken token,
        string extra = "", long length = 0) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nAccept-Ranges: bytes\r\n" +
            $"Content-Length: {length}\r\n{extra}Cache-Control: no-store\r\nConnection: close\r\n\r\n"), token);

    private static string Mime(string extension) => extension.ToLowerInvariant() switch
    {
        ".wav" => "audio/wav",
        ".mp3" or ".mp2" => "audio/mpeg",
        ".flac" => "audio/flac",
        ".ogg" or ".opus" => "audio/ogg",
        ".m4a" or ".alac" => "audio/mp4",
        ".aac" => "audio/aac",
        ".aif" or ".aiff" => "audio/aiff",
        ".webm" => "video/webm",
        ".weba" => "audio/webm",
        ".mp4" or ".m4v" => "video/mp4",
        ".mkv" => "video/x-matroska",
        ".mov" => "video/quicktime",
        ".avi" => "video/x-msvideo",
        ".mka" => "audio/x-matroska",
        ".wma" => "audio/x-ms-wma",
        _ => "application/octet-stream",
    };

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
