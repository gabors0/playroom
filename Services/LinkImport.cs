using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using playroom.Models;

namespace playroom.Services;

/// <summary>A public single-item link explicitly submitted by the local uploader.</summary>
internal sealed record MediaLink(string Provider, string Url)
{
    public static MediaLink Parse(string input)
    {
        if (input.Length > 2048 || !Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
        {
            throw new InvalidDataException("Use an HTTPS link to one public video or song.");
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        var host = uri.IdnHost;
        if (host.StartsWith("www.", StringComparison.Ordinal)) host = host[4..];
        if (host is "youtu.be" or "youtube.com" or "music.youtube.com" or "m.youtube.com")
        {
            var id = host == "youtu.be" ? path.TrimStart('/') :
                path == "/watch" ? Regex.Match(uri.Query, @"[?&]v=([^&]+)").Groups[1].Value :
                Regex.Match(path, @"^/(?:shorts|embed|live)/([^/]+)$").Groups[1].Value;
            if (Regex.IsMatch(id, @"^[A-Za-z0-9_-]{11}$"))
                return new("YouTube", $"https://www.youtube.com/watch?v={id}");
        }

        if (host is "tiktok.com" or "m.tiktok.com" &&
            Regex.IsMatch(path, @"^/(?:@[\w.]+/video/[0-9]{10,24}|t/[\w-]+)$"))
            return new("TikTok", $"https://www.tiktok.com{path}");
        if (host is "vm.tiktok.com" or "vt.tiktok.com" && Regex.IsMatch(path, @"^/[\w-]+$"))
            return new("TikTok", $"https://{host}{path}/");
        if (host == "vimeo.com" && Regex.IsMatch(path, @"^/[0-9]+(?:/[a-zA-Z0-9]+)?$"))
            return new("Vimeo", $"https://vimeo.com{path}");
        if (host == "soundcloud.com" && Regex.IsMatch(path, @"^/[\w-]+/[\w-]+$"))
            return new("SoundCloud", $"https://soundcloud.com{path}");
        if (host == "dailymotion.com" && Regex.IsMatch(path, @"^/video/[\w-]+$"))
            return new("Dailymotion", $"https://www.dailymotion.com{path}");
        if (KnownHost(host))
            throw new InvalidDataException("Paste one YouTube, TikTok, Vimeo, Dailymotion, SoundCloud or Spotify song link.");

        // other pages go to yt-dlp's generic extractor, which finds <video>, og:video and stream manifests
        if (uri.HostNameType != UriHostNameType.Dns || !host.Contains('.'))
            throw new InvalidDataException("Use a public web page or media file link.");
        return new(WebProvider, uri.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped));
    }

    // label for links resolved by the generic extractor
    public const string WebProvider = "Web page";

    public bool IsWebPage => Provider == WebProvider;

    // hosts with a dedicated parser, whose other paths (playlists, profiles) stay rejected
    private static bool KnownHost(string host) =>
        host is "youtu.be" or "youtube.com" or "music.youtube.com" or "m.youtube.com" or
            "tiktok.com" or "m.tiktok.com" or "vm.tiktok.com" or "vt.tiktok.com" or
            "vimeo.com" or "soundcloud.com" or "dailymotion.com" or "open.spotify.com" or "spotify.link" ||
        host.EndsWith(".youtube.com", StringComparison.Ordinal) ||
        host.EndsWith(".tiktok.com", StringComparison.Ordinal) ||
        host.EndsWith(".vimeo.com", StringComparison.Ordinal) ||
        host.EndsWith(".soundcloud.com", StringComparison.Ordinal) ||
        host.EndsWith(".spotify.com", StringComparison.Ordinal);
}

/// <summary>Prepares one temporary original for the existing uploader and room cache.</summary>
internal static partial class LinkImport
{
    internal static readonly int[] Qualities = [360, 480, 720, 1080, 1440, 2160];
    private static readonly string? Tools = AppPaths.Data is { } folder ? Path.Combine(folder, "tools") : null;
    private static string ProgramName(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    internal static bool IsExecutable(string path)
    {
        if (!File.Exists(path)) return false;
        if (OperatingSystem.IsWindows()) return true;
        try
        {
            return (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute |
                UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string? Find(string program)
    {
        var name = ProgramName(program);
        if (Tools != null && IsExecutable(Path.Combine(Tools, name))) return Path.Combine(Tools, name);
        return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(Path.IsPathFullyQualified).Select(folder => Path.Combine(folder, name))
            .FirstOrDefault(IsExecutable);
    }

    private static string? Runtime => Find("deno") is { } deno ? "deno:" + deno :
        Find("node") is { } node ? "node:" + node : null;
    public static bool NeedsSetup => Find("yt-dlp") == null || Runtime == null || Find("ffmpeg") == null;

    public static async Task InstallAsync(CancellationToken cancellation)
    {
        if (Tools == null) throw new InvalidDataException("No user folder is available. Install link tools on PATH.");
        if (Find("yt-dlp") == null) await InstallToolAsync(Tools, "yt-dlp", cancellation);
        if (Runtime == null) await InstallToolAsync(Tools, "deno", cancellation);
        if (Find("ffmpeg") == null) await InstallToolAsync(Tools, "ffmpeg", cancellation);
    }

    internal static async Task InstallToolAsync(string folder, string program, CancellationToken cancellation)
    {
        var win = OperatingSystem.IsWindows();
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || !(win || OperatingSystem.IsLinux()))
            throw new InvalidDataException("Install yt-dlp, FFmpeg and Deno on PATH for this platform.");

        var asset = (program, win) switch
        {
            ("yt-dlp", true) => ("yt-dlp/yt-dlp/releases/download/2026.12.12/yt-dlp.exe",
                "4ECF269CF8D492DF9A1E5C8B52658A2B531BB18CB7739045229707FA3D8C76B6"),
            ("yt-dlp", false) => ("yt-dlp/yt-dlp/releases/download/2026.12.12/yt-dlp_linux",
                "57FB976D662123BE366065E364F0F4A8924007C2988C7B1CA3B309201333CC7A"),
            ("deno", true) => ("denoland/deno/releases/download/v2.9.9/deno-x86_64-pc-windows-msvc.zip",
                "EFDEB5D780FABA02B4AF2DDDAAAE6B360C188F97F0E43774DF56E0240B7AEADE"),
            ("deno", false) => ("denoland/deno/releases/download/v2.9.9/deno-x86_64-unknown-linux-gnu.zip",
                "96D071A7EFE3104F3AAB665EA4CFD7BE8268A9B0E1ECDB4648B0108DA91DD909"),
            ("ffmpeg", true) => ("eugeneware/ffmpeg-static/releases/download/b6.1.1/ffmpeg-win32-x64.gz",
                "8883A3DFFBD0A16CF4EF95206EA05283F78908DBFB118F73C83F4951DCC06D77"),
            ("ffmpeg", false) => ("eugeneware/ffmpeg-static/releases/download/b6.1.1/ffmpeg-linux-x64.gz",
                "BFE8A8FC511530457B528C48D77B5737527B504A3797A9BC4866AECA69C2DFFA"),
            _ => throw new ArgumentOutOfRangeException(nameof(program))
        };
        using var http = new HttpClient { MaxResponseContentBufferSize = 64 * 1024 * 1024 };
        var bytes = await http.GetByteArrayAsync("https://github.com/" + asset.Item1, cancellation);
        if (Convert.ToHexString(SHA256.HashData(bytes)) != asset.Item2)
            throw new InvalidDataException("Download verification failed. Check your connection and try again.");

        Directory.CreateDirectory(folder);
        var name = ProgramName(program);
        var target = Path.Combine(folder, name);
        var temp = target + "." + Guid.NewGuid().ToString("N");
        try
        {
            if (program == "ffmpeg")
            {
                using var input = new System.IO.Compression.GZipStream(new MemoryStream(bytes, writable: false),
                    System.IO.Compression.CompressionMode.Decompress);
                await using var output = File.Create(temp);
                await input.CopyToAsync(output, cancellation);
            }
            else if (program == "deno")
            {
                using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(bytes, writable: false));
                using var input = archive.GetEntry(name)?.Open() ?? throw new InvalidDataException("Deno is missing.");
                await using var output = File.Create(temp);
                await input.CopyToAsync(output, cancellation);
            }
            else await File.WriteAllBytesAsync(temp, bytes, cancellation);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            cancellation.ThrowIfCancellationRequested();
            CompleteInstall(temp, target);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    internal static void CompleteInstall(string temp, string target)
    {
        // two instances may have finished the same verified download
        try { File.Move(temp, target); }
        catch (IOException) when (File.Exists(target))
        {
            using var existing = File.OpenRead(target);
            using var prepared = File.OpenRead(temp);
            if (!IsExecutable(target) || existing.Length != prepared.Length ||
                !SHA256.HashData(existing).AsSpan().SequenceEqual(SHA256.HashData(prepared)))
                throw new InvalidDataException($"Check the existing {Path.GetFileName(target)} in the tools folder and try again.");
        }
    }

    internal static string BuildYouTubeSubtitleLanguages(CultureInfo? culture = null)
    {
        var langs = new List<string>(6);
        void AddUnique(string code)
        {
            if (!langs.Any(c => c.Equals(code, StringComparison.OrdinalIgnoreCase)))
            {
                langs.Add(code);
            }
        }

        var ui = culture ?? CultureInfo.CurrentUICulture;
        var iso = ui.TwoLetterISOLanguageName;
        if (iso.Length == 2 && iso.All(char.IsAsciiLetter) &&
            !iso.Equals("iv", StringComparison.OrdinalIgnoreCase) &&
            !iso.Equals("en", StringComparison.OrdinalIgnoreCase))
        {
            AddUnique(iso.ToLowerInvariant());
            var full = ui.Name;
            if (full.Length is >= 4 and <= 12 && !full.Equals(iso, StringComparison.OrdinalIgnoreCase) &&
                full.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            {
                AddUnique(full);
            }
        }

        AddUnique("en");
        AddUnique("en-US");
        AddUnique("en-GB");
        langs.Add("-live_chat");
        return string.Join(',', langs);
    }

    // probe mode prints the chosen formats as JSON instead of downloading them
    internal static string[] BuildDownloadArguments(MediaLink link, int quality, bool audioOnly,
        string ffmpeg, string runtime, CultureInfo? uiCulture = null, bool probe = false)
    {
        var isAudioOnly = link.Provider == "SoundCloud" || audioOnly;
        var args = new List<string>
        {
            "--ignore-config", "--no-plugin-dirs", "--no-remote-components", "--no-playlist",
            "--no-cache-dir", "--js-runtimes", runtime, "--encoding", "utf-8",
            "--socket-timeout", "15", "--retries", "2", "--extractor-retries", "1",
            "--match-filters", "!is_live", "--no-progress",
            "--playlist-end", "1", "--no-overwrites",
            "--ffmpeg-location", ffmpeg
        };

        if (isAudioOnly)
        {
            args.Add("-f");
            args.Add(link.Provider == "SoundCloud" ? "ba/b" : "ba");
            args.Add("--format-sort-force");
            args.Add("-S");
            args.Add("proto:https,acodec:aac,ext:m4a:opus:webm,abr");
        }
        else
        {
            args.Add("--merge-output-format");
            args.Add("mp4/mkv");
            args.Add("-f");
            args.Add("bv*+ba/b");
            args.Add("--format-sort-force");
            args.Add("-S");
            args.Add($"res:{quality},proto:https,vcodec:h264,acodec:aac,fps");
            if (link.Provider == "YouTube")
            {
                // embed manual creator captions for English + the local UI language without triggering 429 wildcards
                args.Add("--write-subs");
                args.Add("--embed-subs");
                args.Add("--sub-format");
                args.Add("srt/vtt/best");
                args.Add("--sub-langs");
                args.Add(BuildYouTubeSubtitleLanguages(uiCulture));
            }
        }

        if (probe)
        {
            args.Add("-J");
        }
        else
        {
            args.Add("-o");
            args.Add("media.%(ext)s");
            args.Add("--print");
            args.Add("after_move:%(.{title,uploader,duration,vcodec,acodec,width,height})j");
        }
        args.Add("--");
        args.Add(link.Url);
        return args.ToArray();
    }

    // downloads one format chosen by the probe to standard output with yt-dlp's own downloader
    internal static string[] BuildStreamArguments(string infoJson, string formatId, string ffmpeg, string runtime) =>
    [
        "--ignore-config", "--no-plugin-dirs", "--no-remote-components", "--no-cache-dir",
        "--js-runtimes", runtime, "--encoding", "utf-8",
        "--socket-timeout", "15", "--retries", "10", "--fragment-retries", "10",
        "--no-progress", "--quiet", "--ffmpeg-location", ffmpeg,
        "--load-info-json", infoJson, "-f", formatId, "-o", "-"
    ];

    // remuxes the downloaded formats without re-encoding into Matroska, which plays while it grows
    internal static string[] BuildRemuxArguments(IReadOnlyList<string> inputs, bool audioOnly)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-nostdin" };
        foreach (var input in inputs)
        {
            args.Add("-i");
            args.Add(input);
        }

        args.AddRange(inputs.Count == 2 ? ["-map", "0:v:0", "-map", "1:a:0"] :
            audioOnly ? ["-map", "0:a:0"] : ["-map", "0:v:0", "-map", "0:a:0"]);
        args.AddRange(["-c", "copy", "-flush_packets", "1", "-cluster_time_limit", "2000", "-f", "matroska", "pipe:1"]);
        return args.ToArray();
    }

    /// <summary>Formats to stream in order (video first), the expected bytes and the padded size to announce.</summary>
    internal sealed record StreamPlan(string[] Formats, bool AudioOnly, long Expected, long Size, double Seconds);

    // picks a streamable plan from yt-dlp's JSON, or null when the link should download in full first
    internal static StreamPlan? PlanStream(MediaLink link, bool audioOnly, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            root.TryGetProperty("is_live", out var live) && live.ValueKind == JsonValueKind.True ||
            Number(root, "duration") is not (> 0 and < 86400))
            return null;
        var seconds = Number(root, "duration")!.Value;

        var formats = root.TryGetProperty("requested_formats", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().ToArray()
            : [root];
        static bool Has(JsonElement format, string key) =>
            format.TryGetProperty(key, out var codec) && codec.ValueKind == JsonValueKind.String &&
            codec.GetString() is { Length: > 0 } name && name != "none";
        static bool None(JsonElement format, string key) =>
            format.TryGetProperty(key, out var codec) && codec.ValueKind == JsonValueKind.String && codec.GetString() == "none";

        var isAudioOnly = link.Provider == "SoundCloud" || audioOnly;
        // a web page or file link may only hold audio, which plays as a song
        if (!isAudioOnly && link.IsWebPage && formats.All(f => None(f, "vcodec")) && formats.Any(f => Has(f, "acodec")))
            isAudioOnly = true;
        if (isAudioOnly)
        {
            if (formats.Length != 1 || !Has(formats[0], "acodec")) return null;
        }
        else if (formats.Length == 2)
        {
            if (!Has(formats[0], "vcodec")) formats = [formats[1], formats[0]];
            if (!Has(formats[0], "vcodec") || !Has(formats[1], "acodec")) return null;
        }
        else if (formats.Length != 1 || !Has(formats[0], "vcodec") || !Has(formats[0], "acodec"))
        {
            return null;
        }

        long expected = 0;
        double padded = 0;
        var ids = new string[formats.Length];
        for (var i = 0; i < formats.Length; i++)
        {
            if (!formats[i].TryGetProperty("format_id", out var id) || id.ValueKind != JsonValueKind.String ||
                !FormatId().IsMatch(id.GetString()!))
                return null;
            ids[i] = id.GetString()!;
            // remuxing adds little; estimated sizes get a wider margin than exact ones
            if (Number(formats[i], "filesize") is > 0 and var exact)
            {
                expected += (long)exact;
                padded += exact * 1.02;
            }
            else if (Number(formats[i], "filesize_approx") is > 0 and var approx)
            {
                expected += (long)approx;
                padded += approx * 1.25;
            }
            else
            {
                return null;
            }
        }

        return new StreamPlan(ids, isAudioOnly, expected, (long)Math.Ceiling(padded) + 4 * 1024 * 1024, seconds);
    }

    [GeneratedRegex(@"^[A-Za-z0-9_.=-]{1,64}$")]
    private static partial Regex FormatId();

    private static double? Number(JsonElement root, string key) =>
        root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) ? number : null;

    // a metadata string from yt-dlp, collapsed and shortened for display
    private static string? Text(JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        var clean = Regex.Replace(value.GetString()!, @"\s+", " ").Trim();
        return clean.Length == 0 ? null : clean[..Math.Min(240, clean.Length)];
    }

    private static int Dimension(JsonElement root, string key) => root.TryGetProperty(key, out var item) &&
        item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var n) ? n : 0;

    private static string Album(MediaLink link, bool audioOnly, JsonElement root)
    {
        var resolution = Math.Min(Dimension(root, "width"), Dimension(root, "height"));
        return audioOnly
            ? (link.Provider == "SoundCloud" ? link.Provider : $"{link.Provider}  ·  Audio")
            : (resolution > 0 ? $"{link.Provider}  ·  {resolution}p" : link.Provider);
    }

    private static ProcessStartInfo StartInfo(string program, DirectoryInfo folder, IEnumerable<string> args)
    {
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder.FullName,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    // starts a playable stream when yt-dlp reports the formats and their sizes, or returns null to download first
    private static async Task<LocalTrack?> TryStreamAsync(MediaLink link, int quality, bool audioOnly, string tool,
        string ffmpeg, string runtime, DirectoryInfo temp, CancellationToken cancellation)
    {
        var probe = StartInfo(tool, temp, BuildDownloadArguments(link, quality, audioOnly, ffmpeg, runtime, probe: true));
        probe.StandardOutputEncoding = Encoding.UTF8;
        probe.StandardErrorEncoding = Encoding.UTF8;
        string text;
        using (var process = Process.Start(probe) ?? throw new IOException("Cannot start yt-dlp."))
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                await process.WaitForExitAsync(deadline.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                await process.WaitForExitAsync();
                cancellation.ThrowIfCancellationRequested();
                return null;
            }

            text = (await output).Trim();
            if (process.ExitCode != 0 || text.Length == 0) return null;
        }

        JsonDocument info;
        try
        {
            info = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }

        using var document = info;
        var root = info.RootElement;
        if (PlanStream(link, audioOnly, root) is not { } plan) return null;
        var infoPath = Path.Combine(temp.FullName, "stream.json");
        await File.WriteAllTextAsync(infoPath, text, cancellation);

        var name = plan.AudioOnly ? "stream.mka" : "stream.mkv";
        var path = Path.Combine(temp.FullName, name);
        var metadata = new TrackMetadata(Text(root, "title") ?? link.Provider, Text(root, "uploader"),
            Album(link, plan.AudioOnly, root), TimeSpan.FromSeconds(plan.Seconds), name);
        var offer = new MediaOffer(Guid.NewGuid(), plan.Size, Path.GetExtension(name), metadata);
        if (!AudioMetadataReader.IsValidOffer(offer)) return null;

        var downloads = plan.Formats
            .Select(id => StartInfo(tool, temp, BuildStreamArguments(infoPath, id, ffmpeg, runtime))).ToArray();
        try
        {
            var stream = await LinkStream.StartAsync(path, offer, plan.Expected, downloads,
                inputs => StartInfo(ffmpeg, temp, BuildRemuxArguments(inputs, plan.AudioOnly)), cancellation);
            return new LocalTrack(path, offer, DateTime.UtcNow, temp, link, stream);
        }
        catch (IOException) when (!cancellation.IsCancellationRequested)
        {
            // some sources only work as a complete download, such as MP4 files with the index at the end
            return null;
        }
    }

    // turns a yt-dlp error log into a message for the uploader
    internal static string FailureMessage(MediaLink link, string diagnostic)
    {
        if (diagnostic.Contains("sign in", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("logged-in", StringComparison.OrdinalIgnoreCase) ||
            diagnostic.Contains("login", StringComparison.OrdinalIgnoreCase))
            return $"{link.Provider} requires sign-in. Choose a public clip.";
        if (link.IsWebPage && diagnostic.Contains("Unsupported URL", StringComparison.OrdinalIgnoreCase))
            return "No video found on this page. Players loaded by scripts and DRM aren't supported.";
        return $"{link.Provider} could not provide this item. Try a lower resolution or a public, non-live clip.";
    }

    // only public internet addresses, so a pasted page cannot reach this machine or the local network
    internal static bool IsPublicAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return false;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
            return !RoomAddress.IsLan(ip) && ip.GetAddressBytes() is not ([0, ..] or [100, >= 64 and <= 127, ..] or [>= 224, ..]);
        return !ip.IsIPv6LinkLocal && !ip.IsIPv6SiteLocal && !ip.IsIPv6UniqueLocal && !ip.IsIPv6Multicast;
    }

    private static async Task EnsurePublicHostAsync(MediaLink link, CancellationToken cancellation)
    {
        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(new Uri(link.Url).IdnHost, cancellation);
        }
        catch (SocketException)
        {
            throw new InvalidDataException("This web address could not be found.");
        }
        if (addresses.Length == 0 || !addresses.All(IsPublicAddress))
            throw new InvalidDataException("Links to this machine or the local network are not supported.");
    }

    public static async Task<LocalTrack> PrepareAsync(MediaLink link, int quality, IProgress<string> progress,
        CancellationToken cancellation, bool audioOnly = false)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Qualities.Contains(quality)) throw new InvalidDataException("Select a supported video resolution.");
        var tool = Find("yt-dlp") ?? throw new InvalidDataException("Set up yt-dlp to add links.");
        var ffmpeg = Find("ffmpeg") ?? throw new InvalidDataException("Set up FFmpeg to add HD video.");
        var runtime = Runtime ?? throw new InvalidDataException("Set up Deno to add links.");
        var isAudioOnly = link.Provider == "SoundCloud" || audioOnly;
        if (link.IsWebPage) await EnsurePublicHostAsync(link, cancellation);
        Directory.CreateDirectory(AppPaths.Downloads);
        var temp = Directory.CreateDirectory(Path.Combine(AppPaths.Downloads, $"playroom-link-{Guid.NewGuid():N}"));
        try
        {
            if (await TryStreamAsync(link, quality, audioOnly, tool, ffmpeg, runtime, temp, cancellation) is { } streamed)
                return streamed;
            Clear(temp);

            var start = new ProcessStartInfo(tool)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = temp.FullName,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var arg in BuildDownloadArguments(link, quality, audioOnly, ffmpeg, runtime))
                start.ArgumentList.Add(arg);

            using var process = Process.Start(start) ?? throw new IOException("Cannot start yt-dlp.");
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromMinutes(10));
            // Desktop shutdown can stop the dispatcher before async continuations run.
            using var cancelProcess = deadline.Token.Register(() =>
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                Discard(temp);
            });
            try
            {
                var exit = process.WaitForExitAsync(deadline.Token);
                while (!exit.IsCompleted)
                {
                    if (await Task.WhenAny(exit, Task.Delay(350, deadline.Token)) == exit) break;
                    deadline.Token.ThrowIfCancellationRequested();
                    var parts = temp.EnumerateFiles().ToArray();
                    var merging = parts.Any(f => f.Name.Contains(".temp.", StringComparison.Ordinal));
                    var size = parts.Where(f => !f.Name.Contains(".temp.", StringComparison.Ordinal)).Sum(f => f.Length);
                    if (size > 0) progress.Report(merging ? "Combining video and audio…" :
                        isAudioOnly ? $"{link.Provider} audio  ·  {size / 1048576d:0.0} MiB downloaded" :
                        $"{link.Provider}  ·  {size / 1048576d:0.0} MiB downloaded");
                }
                await exit;
                deadline.Token.ThrowIfCancellationRequested();
            }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    await process.WaitForExitAsync();
                }
            }

            var text = (await output).Trim();
            var diagnostic = await errors;
            if (process.ExitCode != 0 || text.Length == 0)
                throw new InvalidDataException(FailureMessage(link, diagnostic));

            using var metadata = JsonDocument.Parse(text);
            var file = temp.EnumerateFiles("media.*").FirstOrDefault(f =>
                f.Name == "media" + f.Extension && AudioMetadataReader.IsSupportedAudioFile(f.Name) && f.Length > 0)
                ?? throw new InvalidDataException("No playable file was available. Try a lower resolution.");
            string? Field(string key) => Text(metadata.RootElement, key);

            if (Field("vcodec") == "none")
            {
                if (file.Extension.Equals(".webm", StringComparison.OrdinalIgnoreCase))
                    file.MoveTo(Path.ChangeExtension(file.FullName, ".weba"));
                else if (file.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
                    file.MoveTo(Path.ChangeExtension(file.FullName, ".m4a"));
            }
            // a web page or file link may only hold audio, which plays as a song
            if (!isAudioOnly && link.IsWebPage && Field("vcodec") == "none" && Field("acodec") != "none" &&
                !MediaSource.VideoExtension(file.Extension))
                isAudioOnly = true;
            if (isAudioOnly)
            {
                if (Field("acodec") == "none" || MediaSource.VideoExtension(file.Extension))
                    throw new InvalidDataException($"{link.Provider} did not supply a playable audio stream.");
            }
            else if (Field("vcodec") == "none" || Field("acodec") == "none" ||
                !MediaSource.VideoExtension(file.Extension))
            {
                throw new InvalidDataException($"{link.Provider} did not supply a playable video with audio.");
            }
            var tags = await Task.Run(() => AudioMetadataReader.Read(file.FullName), deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            var duration = tags.Duration;
            if (duration <= TimeSpan.Zero && metadata.RootElement.TryGetProperty("duration", out var seconds) &&
                seconds.ValueKind == JsonValueKind.Number && seconds.TryGetDouble(out var value) && value is > 0 and < 86400)
                duration = TimeSpan.FromSeconds(value);
            tags = tags with { Title = Field("title") ?? link.Provider, Artist = Field("uploader"),
                Album = Album(link, isAudioOnly, metadata.RootElement), Duration = duration };
            var offer = new MediaOffer(Guid.NewGuid(), file.Length, file.Extension.ToLowerInvariant(), tags);
            if (!AudioMetadataReader.IsValidOffer(offer)) throw new InvalidDataException("Invalid media metadata.");
            return new LocalTrack(file.FullName, offer, file.LastWriteTimeUtc, temp, link);
        }
        catch
        {
            Discard(temp);
            throw;
        }
    }

    // stops a streaming download, then removes its temporary folder
    public static void Discard(LocalTrack? track)
    {
        track?.Stream?.Dispose();
        Discard(track?.Import);
    }

    // removes stream leftovers before falling back to a complete download in the same folder
    private static void Clear(DirectoryInfo directory)
    {
        foreach (var file in directory.EnumerateFiles())
        {
            try { file.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public static void Discard(DirectoryInfo? directory)
    {
        if (directory == null || !Directory.Exists(directory.FullName)) return;
        try
        {
            foreach (var file in directory.EnumerateFiles()) file.Delete();
            directory.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // a decoder may still be releasing the final file handle
            _ = RetryDiscardAsync(directory);
        }
    }

    private static async Task RetryDiscardAsync(DirectoryInfo directory)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            await Task.Delay(500).ConfigureAwait(false);
            if (!Directory.Exists(directory.FullName)) return;
            try
            {
                foreach (var file in directory.EnumerateFiles()) file.Delete();
                directory.Delete();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
