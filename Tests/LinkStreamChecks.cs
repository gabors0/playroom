using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Channels;
using playroom.Models;
using playroom.Services;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Checks links that play while yt-dlp and ffmpeg are still downloading them.</summary>
internal static class LinkStreamChecks
{
    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    public static async Task RunAsync(DirectoryInfo directory)
    {
        CheckPlanning();
        await CheckPendingGuestAsync();
        await CheckPipelineAsync(directory);
    }

    private static void CheckPlanning()
    {
        var header = LinkStream.VoidHeader(1000);
        Check(header.Length == LinkStream.VoidHeaderSize && header[0] == 0xEC && header[1] == 0x01 &&
              BitConverter.ToInt64([.. header[2..].Reverse(), 0]) == 1000 - LinkStream.VoidHeaderSize,
            "Void header covers the padding exactly with an 8-byte size");

        var youtube = MediaLink.Parse("https://youtu.be/YE7VzlLtp-4");
        using var merged = JsonDocument.Parse("""
            {"duration": 597, "is_live": false, "requested_formats": [
              {"format_id": "140", "vcodec": "none", "acodec": "mp4a.40.2", "filesize": 9655276},
              {"format_id": "136", "vcodec": "avc1.4D401F", "acodec": "none", "filesize": 75024681}]}
            """);
        var plan = LinkImport.PlanStream(youtube, audioOnly: false, merged.RootElement);
        Check(plan is { AudioOnly: false, Formats: ["136", "140"], Expected: 84679957, Seconds: 597 } &&
              plan.Size == (long)Math.Ceiling(84679957 * 1.02) + 4 * 1024 * 1024,
            "separate video and audio stream video first with a small margin over exact sizes");

        using var approx = JsonDocument.Parse("""
            {"duration": 60, "format_id": "hls-720", "vcodec": "avc1", "acodec": "mp4a", "filesize_approx": 1000000}
            """);
        var web = MediaLink.Parse("https://example.com/watch/1");
        Check(LinkImport.PlanStream(web, false, approx.RootElement) is { Formats: ["hls-720"], Size: 1250000 + 4194304 },
            "a single muxed format with an estimated size gets a wider margin");

        using var song = JsonDocument.Parse("""
            {"duration": 200, "format_id": "mp3", "vcodec": "none", "acodec": "mp3", "filesize": 3200000}
            """);
        Check(LinkImport.PlanStream(web, false, song.RootElement) is { AudioOnly: true } &&
              LinkImport.PlanStream(youtube, true, song.RootElement) is { AudioOnly: true },
            "audio-only pages and audio imports stream as songs");

        using var unknown = JsonDocument.Parse("""{"duration": 60, "format_id": "0", "vcodec": "h264", "acodec": "aac"}""");
        using var live = JsonDocument.Parse("""
            {"duration": 60, "is_live": true, "format_id": "0", "vcodec": "h264", "acodec": "aac", "filesize": 10}
            """);
        using var odd = JsonDocument.Parse("""
            {"duration": 60, "format_id": "a+b", "vcodec": "h264", "acodec": "aac", "filesize": 10}
            """);
        using var silent = JsonDocument.Parse("""
            {"duration": 60, "format_id": "0", "vcodec": "h264", "acodec": "none", "filesize": 10}
            """);
        Check(LinkImport.PlanStream(web, false, unknown.RootElement) == null &&
              LinkImport.PlanStream(web, false, live.RootElement) == null &&
              LinkImport.PlanStream(web, false, odd.RootElement) == null &&
              LinkImport.PlanStream(web, false, silent.RootElement) == null,
            "unknown sizes, live streams, unusual format IDs and silent video download in full instead");

        var stream = LinkImport.BuildStreamArguments("/tmp/info.json", "136", "/usr/bin/ffmpeg", "deno:/usr/bin/deno");
        var probe = LinkImport.BuildDownloadArguments(youtube, 720, false, "/usr/bin/ffmpeg", "deno:/usr/bin/deno", probe: true);
        Check(stream[^6..].SequenceEqual(["--load-info-json", "/tmp/info.json", "-f", "136", "-o", "-"]) &&
              probe.Contains("-J") && !probe.Contains("--print") && probe[^1] == youtube.Url,
            "the probe prints formats and each format downloads to standard output");
        var pair = LinkImport.BuildRemuxArguments(["tcp://a", "tcp://b"], false);
        var audio = LinkImport.BuildRemuxArguments(["tcp://a"], true);
        Check(string.Join(' ', pair).Contains("-i tcp://a -i tcp://b -map 0:v:0 -map 1:a:0 -c copy") &&
              string.Join(' ', audio).Contains("-map 0:a:0 -c copy") && pair[^3..].SequenceEqual(["-f", "matroska", "pipe:1"]),
            "remux copies the streams into Matroska on standard output");
    }

    // a guest keeps waiting through pending replies instead of failing playback
    private static async Task CheckPendingGuestAsync()
    {
        const int block = MediaOffer.BlockSize;
        var original = new byte[block * 6];
        new Random(7).NextBytes(original);
        var file = new MediaOffer(Guid.NewGuid(), original.Length, ".mkv",
            new TrackMetadata("stream", null, null, TimeSpan.FromSeconds(10), "stream.mkv"));
        var track = new RoomTrack(Guid.NewGuid(), file, Guid.NewGuid(), "uploader");
        using var media = new RoomMedia(Guid.NewGuid(), hosting: false);
        var transport = new PendingSender(original, pendingIndex: 4, pendingReplies: 5);
        using var peer = new MediaPeer(transport, media);
        var reader = peer.ReceiveControlAsync();
        string? error = null;
        media.Error += message => error = message;
        media.Apply(new(Queue: [track]), _ => peer);
        var url = media.Source(file.FileId).Location;

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(block * 4, block * 4 + 99);
        using var response = await Http.SendAsync(request);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Check(response.StatusCode == HttpStatusCode.PartialContent && bytes.SequenceEqual(original[(block * 4)..(block * 4 + 100)]) &&
              transport.PendingSent >= 5 && error == null,
            "a guest waits through pending replies and then plays the downloaded part");
        transport.Control();
        await reader.WaitAsync(TimeSpan.FromSeconds(3));
    }

    // the real yt-dlp-free half of the pipeline: generated media remuxed by ffmpeg while the room reads it
    private static async Task CheckPipelineAsync(DirectoryInfo directory)
    {
        var ffmpeg = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(folder => Path.Combine(folder, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg"))
            .FirstOrDefault(File.Exists);
        if (ffmpeg == null)
        {
            Console.WriteLine("SKIP: link stream pipeline (no ffmpeg on PATH)");
            return;
        }

        var folder = directory.CreateSubdirectory($"link-stream-{Guid.NewGuid():N}");
        var path = Path.Combine(folder.FullName, "stream.mkv");
        var offer = new MediaOffer(Guid.NewGuid(), 128L * 1024 * 1024, ".mkv",
            new TrackMetadata("generated", null, null, TimeSpan.FromSeconds(8), "stream.mkv"));
        // a real-time source keeps the download running while the checks below read it
        var generator = new ProcessStartInfo(ffmpeg);
        foreach (var arg in new[]
                 {
                     "-hide_banner", "-loglevel", "error", "-nostdin", "-re",
                     "-f", "lavfi", "-i", "testsrc=size=640x360:rate=25:duration=8",
                     "-f", "lavfi", "-i", "sine=frequency=440:duration=8",
                     "-c:v", "mjpeg", "-q:v", "2", "-c:a", "pcm_s16le", "-f", "nut", "pipe:1"
                 })
            generator.ArgumentList.Add(arg);
        ProcessStartInfo Remux(IReadOnlyList<string> inputs)
        {
            var start = new ProcessStartInfo(ffmpeg);
            foreach (var arg in LinkImport.BuildRemuxArguments(inputs, false)) start.ArgumentList.Add(arg);
            return start;
        }

        using var stream = await LinkStream.StartAsync(path, offer, 64L * 1024 * 1024, [generator], Remux,
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
        Check(stream.Available >= LinkStream.StartThreshold && !stream.IsComplete,
            "a link stream is offered once its start is on disk");

        var uploader = Guid.NewGuid();
        var track = new LocalTrack(path, offer, DateTime.UtcNow, folder, null, stream);
        using var media = new RoomMedia(uploader, hosting: true);
        using var requester = new MediaPeer(new PendingSender([], -1, 0), media);
        media.Register([track]);
        media.Apply(new(Queue: [new RoomTrack(Guid.NewGuid(), offer, uploader, "uploader")]), _ => null);
        var last = offer.ChunkCount - 1;
        var timer = Stopwatch.StartNew();
        try
        {
            await media.ReadForPeerAsync(requester, new ChunkRequest(Guid.NewGuid(), offer.FileId, last), CancellationToken.None);
            throw new InvalidOperationException("A chunk past the download was served.");
        }
        catch (ChunkPendingException)
        {
        }

        Check(timer.Elapsed >= RoomMedia.PendingWait - TimeSpan.FromMilliseconds(200) &&
              timer.Elapsed < TimeSpan.FromSeconds(9) && !media.HasBufferedAhead(offer.FileId, TimeSpan.Zero,
                  offer.Metadata.Duration, requiredSeconds: 7.9),
            "the uploader answers pending before the requester's timeout");
        var first = await media.ReadForPeerAsync(requester, new ChunkRequest(Guid.NewGuid(), offer.FileId, 0), CancellationToken.None);
        Check(first.AsSpan(0, 4).SequenceEqual(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }), "the start is a Matroska file");

        // the player endpoint waits for data that has not arrived yet
        var url = media.Source(offer.FileId).Location;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(offer.Size - 10, null);
        var tail = Http.SendAsync(request);
        await Until(() => stream.IsComplete, "the remux finishes");
        using var response = await tail.WaitAsync(TimeSpan.FromSeconds(10));
        var info = new FileInfo(path);
        Check(response.StatusCode == HttpStatusCode.PartialContent && (await response.Content.ReadAsByteArrayAsync()).Length == 10 &&
              info.Length == offer.Size && stream.Available == offer.Size && stream.Percent == 100 &&
              media.HasBufferedAhead(offer.FileId, TimeSpan.FromSeconds(7), offer.Metadata.Duration),
            "a finished stream is padded to its announced size and fully readable");

        using (var player = new LibVlcMediaPlayer())
        {
            Check(player.Play(media.Source(offer.FileId)), "LibVLC opened the padded stream");
            await Until(() => player.IsPlaying && player.Position > TimeSpan.FromMilliseconds(300),
                "LibVLC plays the remuxed link");
            player.Stop();
        }

        media.Apply(new(Queue: []), _ => null);
        await Until(() => !Directory.Exists(folder.FullName), "removing a link stream deletes its files");
    }

    /// <summary>Answers one chunk as pending a few times before sending it, like an uploader still downloading.</summary>
    private sealed class PendingSender(byte[] data, int pendingIndex, int pendingReplies) : IRoomTransport
    {
        private readonly Channel<RoomPacket> _replies = Channel.CreateUnbounded<RoomPacket>();
        private int _pendingSent;
        public int PendingSent => Volatile.Read(ref _pendingSent);

        public Task SendAsync<T>(T message)
        {
            if (message is not RoomPacket { Request: { } request }) return Task.CompletedTask;
            if (request.Index == pendingIndex && Interlocked.Increment(ref _pendingSent) <= pendingReplies)
            {
                _replies.Writer.TryWrite(new(Data: new ChunkData(request.RequestId, null, Pending: true)));
                return Task.CompletedTask;
            }

            var offset = request.Index * MediaOffer.BlockSize;
            _replies.Writer.TryWrite(new(Data: new ChunkData(request.RequestId,
                data[offset..Math.Min(data.Length, offset + MediaOffer.BlockSize)])));
            return Task.CompletedTask;
        }

        public void Control() => _replies.Writer.TryWrite(new(Update: new RoomUpdate()));

        public async Task<T> ReceiveAsync<T>(CancellationToken cancellation = default) where T : class =>
            (T)(object)await _replies.Reader.ReadAsync(cancellation);

        public void Dispose() => _replies.Writer.TryComplete();
    }
}
