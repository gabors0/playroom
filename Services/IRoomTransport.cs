using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace playroom.Services;

/// <summary>Ordered room messages. Chunk replies can travel independently by request ID.</summary>
internal interface IRoomTransport : IDisposable
{
    Task SendAsync<T>(T message);
    Task<T> ReceiveAsync<T>(CancellationToken cancellation = default) where T : class;
}

/// <summary>The same bounded room protocol on TCP and WebRTC.</summary>
internal static class RoomWire
{
    public const int MaxFrameBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        IgnoreReadOnlyProperties = true,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    public static byte[] Encode<T>(T message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Options);
        return bytes.Length <= MaxFrameBytes ? bytes : throw new InvalidDataException("Room message too large.");
    }

    public static T Decode<T>(ReadOnlySpan<byte> bytes) where T : class =>
        JsonSerializer.Deserialize<T>(bytes, Options) ?? throw new InvalidDataException("Empty room message.");
}

/// <summary>Accepts connections without exposing socket details to the room session.</summary>
internal interface IRoomListener : IDisposable
{
    int Port { get; }
    Task<IRoomTransport> AcceptAsync();
}
