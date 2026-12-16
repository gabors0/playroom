using System;
using System.Threading;
using System.Threading.Tasks;

namespace playroom.Services;

/// <summary>One ordered, bidirectional message connection between a member and the host.</summary>
internal interface IRoomTransport : IDisposable
{
    Task SendAsync<T>(T message);
    Task<T> ReceiveAsync<T>(CancellationToken cancellation = default) where T : class;
}

/// <summary>Accepts connections without exposing socket details to the room session.</summary>
internal interface IRoomListener : IDisposable
{
    int Port { get; }
    Task<IRoomTransport> AcceptAsync();
}
