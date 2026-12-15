using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace playroom.Services;

/// <summary>Only accepts connections from this computer.</summary>
internal sealed class LocalhostListener : IRoomListener
{
    private readonly TcpListener _listener;

    public LocalhostListener(int port)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public async Task<IRoomTransport> AcceptAsync() =>
        new LocalhostTransport(await _listener.AcceptTcpClientAsync().ConfigureAwait(false));

    public void Dispose() => _listener.Stop();
}

/// <summary>Length-prefixed JSON over loopback TCP. Each connection has a single reader.</summary>
internal sealed class LocalhostTransport : IRoomTransport
{
    public const int DefaultPort = 48392;
    private const int MaxFrameBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IgnoreReadOnlyProperties = true,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly object _writeLock = new();
    private Task _lastWrite = Task.CompletedTask;
    private int _pendingWrites;

    public LocalhostTransport(TcpClient client)
    {
        client.NoDelay = true;
        _client = client;
        _stream = client.GetStream();
    }

    public static int ParsePort(string input)
    {
        var parts = input.Trim().Split(':');
        if (parts.Length > 2 || !(parts[0].Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                                 parts[0] == "127.0.0.1"))
        {
            throw new InvalidDataException("Use localhost or 127.0.0.1 on this computer.");
        }

        if (parts.Length == 1)
        {
            return DefaultPort;
        }

        return ushort.TryParse(parts[1], out var port) && port > 0
            ? port : throw new InvalidDataException("Enter a port between 1 and 65535.");
    }

    public static async Task<IRoomTransport> ConnectAsync(int port, CancellationToken cancellation)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, cancellation).ConfigureAwait(false);
            return new LocalhostTransport(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public Task SendAsync<T>(T message)
    {
        lock (_writeLock)
        {
            // bound the backlog so a stalled member cannot hold up the room
            if (_pendingWrites >= 32)
            {
                return Task.FromException(new IOException("The receiver fell behind."));
            }

            _pendingWrites++;
            return _lastWrite = WriteAfterAsync(_lastWrite, message);
        }
    }

    private async Task WriteAfterAsync<T>(Task previous, T message)
    {
        try
        {
            await previous.ConfigureAwait(false);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message, JsonOptions);
            if (bytes.Length > MaxFrameBytes)
            {
                throw new InvalidDataException("Room message too large.");
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var header = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(header, bytes.Length);
            await _stream.WriteAsync(header, timeout.Token).ConfigureAwait(false);
            await _stream.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_writeLock)
            {
                _pendingWrites--;
            }
        }
    }

    public async Task<T> ReceiveAsync<T>(CancellationToken cancellation = default) where T : class
    {
        var header = new byte[4];
        await _stream.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > MaxFrameBytes)
        {
            throw new InvalidDataException("Invalid room message length.");
        }

        var bytes = new byte[length];
        await _stream.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(bytes, JsonOptions)
            ?? throw new InvalidDataException("Empty room message.");
    }

    public void Dispose() => _client.Dispose();
}
