using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace playroom.Services;

/// <summary>The caller must confirm the room code before any join details are sent.</summary>
internal sealed class RoomVerificationRequired(string fingerprint) : IOException
{
    public string Fingerprint { get; } = fingerprint;

    public static string DisplayCode(string hash) =>
        $"{hash[..4]}-{hash[4..8]}-{hash[8..12]}-{hash[12..16]}";
}

/// <summary>Listens on one interface. LAN rooms have a per-room TLS identity.</summary>
internal sealed class TcpRoomListener : IRoomListener
{
    private readonly TcpListener _listener;
    private readonly X509Certificate2? _certificate;

    public TcpRoomListener(IPAddress address, int port)
    {
        if (!address.Equals(IPAddress.Loopback) && !RoomAddress.IsLan(address))
        {
            throw new InvalidDataException("Choose a private LAN address.");
        }

        _listener = new TcpListener(address, port);
        _listener.Start();
        try
        {
            if (RoomAddress.IsLan(address))
            {
                _certificate = CreateIdentity();
                VerificationCode = RoomVerificationRequired.DisplayCode(
                    _certificate.GetCertHashString(HashAlgorithmName.SHA256));
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public string? VerificationCode { get; }

    private static X509Certificate2 CreateIdentity()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=playroom", key, HashAlgorithmName.SHA256);
        var now = DateTimeOffset.UtcNow;
        var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(30));
        if (!OperatingSystem.IsWindows())
        {
            return certificate;
        }

        // schannel needs a temporary user key container for the listener's lifetime
        using (certificate)
        {
            var data = certificate.Export(X509ContentType.Pfx);
            try
            {
                return X509CertificateLoader.LoadPkcs12(data, null, X509KeyStorageFlags.UserKeySet);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(data);
            }
        }
    }

    public async Task<IRoomTransport> AcceptAsync()
    {
        while (true)
        {
            var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
            try
            {
                if (_certificate is null || client.Client.RemoteEndPoint is IPEndPoint remote &&
                    RoomAddress.IsLan(remote.Address))
                {
                    return new TcpRoomTransport(client, client.GetStream(), _certificate);
                }
            }
            catch (Exception ex) when (RoomSession.IsConnectionError(ex))
            {
                // a peer that disappears during accept must not close the listener
            }

            client.Dispose();
        }
    }

    public void Dispose()
    {
        _listener.Stop();
        _certificate?.Dispose();
    }
}

/// <summary>Length-prefixed JSON over loopback TCP or a verified LAN TLS stream.</summary>
internal sealed class TcpRoomTransport : IRoomTransport
{
    private const int MaxFrameBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IgnoreReadOnlyProperties = true,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    private readonly TcpClient _client;
    private Stream _stream;
    private X509Certificate2? _serverCertificate;
    private readonly object _writeLock = new();
    private Task _lastWrite = Task.CompletedTask;
    private int _pendingWrites;

    public TcpRoomTransport(TcpClient client, Stream stream, X509Certificate2? serverCertificate = null)
    {
        client.NoDelay = true;
        _client = client;
        _stream = stream;
        _serverCertificate = serverCertificate;
        // detect a lost network even when the room is idle
        client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        try
        {
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 5);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 2);
            client.Client.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (SocketException)
        {
            // older systems use their default keepalive settings
        }
    }

    public static async Task<IRoomTransport> ConnectAsync(IPEndPoint endpoint, string? fingerprint,
        CancellationToken cancellation)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        SslStream? tls = null;
        try
        {
            if (endpoint.Address.Equals(IPAddress.Loopback))
            {
                await client.ConnectAsync(endpoint, cancellation).ConfigureAwait(false);
                return new TcpRoomTransport(client, client.GetStream());
            }

            if (!RoomAddress.IsLan(endpoint.Address))
            {
                throw new InvalidDataException("Choose a private LAN address.");
            }

            await client.ConnectAsync(endpoint, cancellation).ConfigureAwait(false);
            string? observed = null;
            tls = new SslStream(client.GetStream(), false, (_, certificate, _, _) =>
            {
                observed = certificate?.GetCertHashString(HashAlgorithmName.SHA256);
                return observed is not null && observed == fingerprint;
            });
            try
            {
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = endpoint.Address.ToString(),
                    AllowTlsResume = false
                }, cancellation).ConfigureAwait(false);
            }
            catch (AuthenticationException) when (observed is not null && observed != fingerprint)
            {
                throw new RoomVerificationRequired(observed);
            }

            return new TcpRoomTransport(client, tls);
        }
        catch
        {
            tls?.Dispose();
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
        // authenticate under the admission timeout, independently of other accepts
        if (_serverCertificate is { } certificate)
        {
            var tls = new SslStream(_stream);
            _stream = tls;
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                AllowTlsResume = false
            }, cancellation).ConfigureAwait(false);
            _serverCertificate = null;
        }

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

    public void Dispose()
    {
        _client.Dispose();
        _stream.Dispose();
    }
}
