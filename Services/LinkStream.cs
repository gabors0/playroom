using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using playroom.Models;

namespace playroom.Services;

/// <summary>Signals that a chunk lies past the downloaded part of a link that is still arriving.</summary>
internal sealed class ChunkPendingException() : IOException("This part is still downloading.");

/// <summary>
/// A link import that downloads into a file of fixed announced size while the room already reads it.
/// yt-dlp writes each format to a pipe, ffmpeg remuxes them into Matroska as they arrive,
/// and an EBML Void element pads the finished file to the size announced in the offer.
/// </summary>
internal sealed class LinkStream : IDisposable
{
    // one EBML Void element with an 8-byte size field
    internal const int VoidHeaderSize = 9;
    internal const long StartThreshold = 1024 * 1024;
    private static readonly TimeSpan StallLimit = TimeSpan.FromMinutes(2);

    private readonly long _expected;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Process> _processes = [];
    private readonly object _gate = new();
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private LocalMediaProxy? _proxy;
    private long _available;
    private long _lastProgressMs = Environment.TickCount64;
    private int _percent = -1;
    private volatile bool _complete;
    private volatile string? _failure;
    private volatile bool _disposed;

    private LinkStream(string path, MediaOffer offer, long expected)
    {
        Path = path;
        Offer = offer;
        _expected = Math.Max(1, expected);
    }

    public string Path { get; }
    public MediaOffer Offer { get; }
    public long Available => Interlocked.Read(ref _available);
    public bool IsComplete => _complete;
    public string? Failure => _failure;
    public int Percent => _complete ? 100 : (int)Math.Clamp(100 * Available / _expected, 0, 99);

    // raised on a worker thread with the new download percent
    public event Action<int>? Progressed;

    // raised on a worker thread once when the download stops early
    public event Action<string>? Failed;

    public Uri Url
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                // reads wait for the download, so allow much longer than a peer transfer
                _proxy ??= new LocalMediaProxy(id => id == Offer.FileId ? Offer : null,
                    (_, index, token) => ReadChunkAsync(index, null, token), TimeSpan.FromMinutes(5));
                return _proxy.Url(Offer.FileId);
            }
        }
    }

    // writes an EBML Void element header that covers exactly `length` bytes, header included
    internal static byte[] VoidHeader(long length)
    {
        if (length < VoidHeaderSize) throw new ArgumentOutOfRangeException(nameof(length));
        var header = new byte[VoidHeaderSize];
        header[0] = 0xEC;
        header[1] = 0x01;
        var payload = length - VoidHeaderSize;
        for (var i = 8; i >= 2; i--, payload >>= 8) header[i] = (byte)payload;
        return header;
    }

    // seconds of media from the start that are already on disk, estimated from the expected size
    public double BufferedSeconds(double durationSeconds) => _complete
        ? durationSeconds
        : Math.Clamp(durationSeconds * Available / _expected, 0, durationSeconds);

    /// <summary>Starts the pipeline and returns once the start of the file can be played.</summary>
    internal static async Task<LinkStream> StartAsync(string path, MediaOffer offer, long expected,
        IReadOnlyList<ProcessStartInfo> downloads, Func<IReadOnlyList<string>, ProcessStartInfo> remux,
        CancellationToken cancellation)
    {
        var stream = new LinkStream(path, offer, expected);
        try
        {
            _ = stream.RunAsync(downloads, remux);
            _ = stream.WatchAsync();
            while (true)
            {
                var changed = Volatile.Read(ref stream._changed).Task;
                if (stream._failure is { } failure) throw new IOException(failure);
                if (stream._complete || stream.Available >= StartThreshold) return stream;
                await changed.WaitAsync(cancellation);
            }
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public async Task<byte[]> ReadChunkAsync(int index, TimeSpan? wait, CancellationToken token)
    {
        var length = Offer.LengthOf(index);
        if (length == 0) throw new InvalidDataException("Invalid media chunk.");
        var start = (long)index * Offer.ChunkSize;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        if (wait is { } delay) limit.CancelAfter(delay);
        while (true)
        {
            // take the signal before checking, so a write between the two still wakes this reader
            var changed = Volatile.Read(ref _changed).Task;
            // parts that arrived before a failure stay playable
            if (Available >= start + length) break;
            if (_failure is { } failure) throw new IOException(failure);
            try
            {
                await changed.WaitAsync(limit.Token);
            }
            catch (OperationCanceledException) when (wait != null && !token.IsCancellationRequested &&
                                                     !_stop.IsCancellationRequested)
            {
                throw new ChunkPendingException();
            }
        }

        await using var file = new FileStream(Path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous | FileOptions.RandomAccess);
        file.Position = start;
        var bytes = new byte[length];
        await file.ReadExactlyAsync(bytes, token);
        return bytes;
    }

    private async Task RunAsync(IReadOnlyList<ProcessStartInfo> downloads, Func<IReadOnlyList<string>, ProcessStartInfo> remux)
    {
        using var run = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var listeners = downloads.Select(_ => new TcpListener(IPAddress.Loopback, 0)).ToArray();
        try
        {
            foreach (var listener in listeners) listener.Start();
            var inputs = listeners.Select(l => $"tcp://127.0.0.1:{((IPEndPoint)l.LocalEndpoint).Port}").ToArray();
            var ffmpeg = Launch(remux(inputs));
            var tasks = new List<Task>
            {
                Guard(WriteAsync(ffmpeg.StandardOutput.BaseStream, run.Token), run),
                Guard(ExitAsync(ffmpeg, run.Token), run)
            };
            tasks.AddRange(downloads.Select((download, i) => Guard(FeedAsync(download, listeners[i], run.Token), run)));
            await Task.WhenAll(tasks);

            // pad the remux to the announced size; the demuxer skips the Void element
            var written = Available;
            await using (var file = new FileStream(Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            {
                file.Position = written;
                await file.WriteAsync(VoidHeader(Offer.Size - written), run.Token);
                file.SetLength(Offer.Size);
                await file.FlushAsync(run.Token);
            }

            Interlocked.Exchange(ref _available, Offer.Size);
            _complete = true;
            Signal();
            Report();
        }
        catch (Exception ex)
        {
            Fail(ex is InvalidDataException ? ex.Message : "The download stopped before the end. Try adding the link again.");
        }
        finally
        {
            foreach (var listener in listeners) listener.Stop();
            Kill();
        }
    }

    private static async Task Guard(Task task, CancellationTokenSource run)
    {
        try
        {
            await task;
        }
        catch
        {
            // one failed process stops the whole pipeline instead of leaving the others waiting
            run.Cancel();
            throw;
        }
    }

    private Process Launch(ProcessStartInfo start)
    {
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var process = Process.Start(start) ?? throw new IOException($"Cannot start {start.FileName}.");
            _processes.Add(process);
            process.StandardInput.Close();
            // drain diagnostics so a chatty tool never blocks on a full pipe
            _ = process.StandardError.ReadToEndAsync();
            return process;
        }
    }

    private static async Task ExitAsync(Process process, CancellationToken token)
    {
        await process.WaitForExitAsync(token);
        if (process.ExitCode != 0) throw new IOException($"{System.IO.Path.GetFileName(process.StartInfo.FileName)} failed.");
    }

    private async Task FeedAsync(ProcessStartInfo download, TcpListener listener, CancellationToken token)
    {
        var process = Launch(download);
        using (var client = await listener.AcceptTcpClientAsync(token))
        {
            listener.Stop();
            var output = client.GetStream();
            await process.StandardOutput.BaseStream.CopyToAsync(output, 64 * 1024, token);
            client.Client.Shutdown(SocketShutdown.Send);
        }

        await ExitAsync(process, token);
    }

    private async Task WriteAsync(Stream input, CancellationToken token)
    {
        await using var output = new FileStream(Path, FileMode.CreateNew, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.Asynchronous);
        var buffer = new byte[64 * 1024];
        long written = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, token)) > 0)
        {
            // keep room for the Void header that pads the file to its announced size
            if (written + count > Offer.Size - VoidHeaderSize)
                throw new InvalidDataException("The download was larger than expected. Try a lower resolution.");
            await output.WriteAsync(buffer.AsMemory(0, count), token);
            await output.FlushAsync(token);
            written += count;
            Interlocked.Exchange(ref _available, written);
            Volatile.Write(ref _lastProgressMs, Environment.TickCount64);
            Signal();
            Report();
        }
    }

    private async Task WatchAsync()
    {
        try
        {
            while (!_complete && _failure == null)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _stop.Token);
                if (Environment.TickCount64 - Volatile.Read(ref _lastProgressMs) > StallLimit.TotalMilliseconds)
                {
                    Fail("The download stalled. Check your connection and add the link again.");
                    Kill();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // disposed
        }
    }

    private void Signal() =>
        Interlocked.Exchange(ref _changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .TrySetResult();

    private void Report()
    {
        var percent = Percent;
        if (Interlocked.Exchange(ref _percent, percent) != percent) Progressed?.Invoke(percent);
    }

    private void Fail(string message)
    {
        if (_complete || _disposed) return;
        lock (_gate)
        {
            if (_failure != null) return;
            _failure = message;
        }

        Signal();
        Failed?.Invoke(message);
    }

    private void Kill()
    {
        Process[] processes;
        lock (_gate) processes = _processes.ToArray();
        foreach (var process in processes)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _proxy?.Dispose();
        }

        _stop.Cancel();
        Kill();
        Signal();
        lock (_gate)
        {
            foreach (var process in _processes) process.Dispose();
            _processes.Clear();
        }
    }
}
