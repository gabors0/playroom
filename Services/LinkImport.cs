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

/// <summary>Live status text and optional download percentage reported while preparing a link.</summary>
internal readonly record struct ImportProgress(string Message, double? Percent = null);

/// <summary>Averages download speed over the last few seconds of one link import.</summary>
internal sealed class DownloadRate
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Minimum = TimeSpan.FromSeconds(1);
    private readonly Queue<(TimeSpan Time, double Bytes)> _samples = new();
    private double _lastBytes;
    private double? _speed;

    // bytes per second, or the last known value while there is too little data for a new one
    internal double? Update(TimeSpan now, double downloaded)
    {
        // a retry can repeat some bytes
        if (downloaded < _lastBytes) _samples.Clear();
        _lastBytes = downloaded;
        _samples.Enqueue((now, downloaded));
        // keep one sample from before the window so waiting for data still counts
        while (_samples.Count > 2 && _samples.ElementAt(1).Time <= now - Window) _samples.Dequeue();

        var (time, bytes) = _samples.Peek();
        if (now - time >= Minimum) _speed = (downloaded - bytes) / (now - time).TotalSeconds;
        return _speed;
    }

    // video and audio download one after the other at their own speeds
    internal void Reset()
    {
        _samples.Clear();
        _lastBytes = 0;
        _speed = null;
    }
}

/// <summary>Prepares one temporary original for the existing uploader and room cache.</summary>
internal static partial class LinkImport
{
    private const string ProgressPrefix = "PLAYROOM_PROGRESS|";
    private const string PostprocessPrefix = "PLAYROOM_POST|";
    private const string DownloadProgressTemplate =
        "download:" + ProgressPrefix +
        "%(progress.status)s|%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s";
    private const string PostprocessProgressTemplate =
        "postprocess:" + PostprocessPrefix + "%(progress.status)s|%(progress.postprocessor)s";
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
        var langs = new List<string>(12);
        var requested = new List<string>(6);
        void AddUnique(string code)
        {
            if (!requested.Any(c => c.Equals(code, StringComparison.OrdinalIgnoreCase)))
            {
                requested.Add(code);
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
        // include the video's original spoken-language auto captions when different from the requested languages
        langs.Add(".*-orig");
        foreach (var code in requested)
        {
            langs.Add($"-{code}-orig");
        }
        langs.Add("-live_chat");
        return string.Join(',', langs);
    }

    internal static string[] BuildDownloadArguments(MediaLink link, int quality, bool audioOnly,
        string ffmpeg, string runtime, CultureInfo? uiCulture = null, string? proxyUri = null)
    {
        var isAudioOnly = link.Provider == "SoundCloud" || audioOnly;
        var args = new List<string>
        {
            "--ignore-config", "--no-plugin-dirs", "--no-remote-components", "--no-playlist",
            "--no-cache-dir", "--js-runtimes", runtime, "--encoding", "utf-8",
            "--socket-timeout", "15", "--retries", "2", "--extractor-retries", "1",
            "--concurrent-fragments", "4",
            "--match-filters", "!is_live",
            "--progress", "--newline", "--progress-delta", "0.25",
            "--progress-template", DownloadProgressTemplate,
            "--progress-template", PostprocessProgressTemplate,
            "--playlist-end", "1", "--no-overwrites",
            "--ffmpeg-location", ffmpeg
        };

        if (!string.IsNullOrEmpty(proxyUri))
        {
            args.Add("--proxy");
            args.Add(proxyUri);
        }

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
                // embed manual and auto-generated captions for English, the local UI language and the video's
                // original spoken language; --ignore-errors keeps subtitle 429s from failing the video download,
                // and skip=translated_subs avoids matching translated-from-manual codes like de-de against de-DE
                args.Add("--ignore-errors");
                args.Add("--extractor-args");
                args.Add("youtube:skip=translated_subs");
                args.Add("--write-subs");
                args.Add("--write-auto-subs");
                args.Add("--embed-subs");
                args.Add("--sub-format");
                args.Add("srt/vtt/best");
                args.Add("--sub-langs");
                args.Add(BuildYouTubeSubtitleLanguages(uiCulture));
            }
        }

        args.Add("-o");
        args.Add("media.%(ext)s");
        args.Add("--print");
        args.Add("after_move:%(.{title,uploader,duration,vcodec,acodec,width,height})j");
        args.Add("--");
        args.Add(link.Url);
        return args.ToArray();
    }

    // parses structured yt-dlp progress and postprocessor lines for the UI status bar
    internal static bool TryParseProgressLine(string line, string provider, bool isAudioOnly,
        DownloadRate rate, TimeSpan now, out ImportProgress progress)
    {
        progress = default;
        if (line.StartsWith(ProgressPrefix, StringComparison.Ordinal))
        {
            var parts = line[ProgressPrefix.Length..].Split('|');
            if (parts.Length < 4) return false;
            var status = parts[0];
            var label = isAudioOnly ? $"{provider} audio" : provider;
            if (status == "finished")
            {
                rate.Reset();
                progress = new ImportProgress($"{label}  ·  100%", 100);
                return true;
            }

            if (status != "downloading") return false;
            var downloaded = TryParseDouble(parts[1]);
            var total = TryParseDouble(parts[2]) ?? TryParseDouble(parts[3]);

            var segments = new List<string>(4) { label };
            double? percent = null;
            if (total is > 0 && downloaded is >= 0)
            {
                percent = Math.Clamp(downloaded.Value * 100d / total.Value, 0, 100);
                segments.Add($"{percent.Value:0}%");
            }
            else if (downloaded is > 0)
            {
                segments.Add($"{downloaded.Value / 1048576d:0.0} MiB");
            }
            else
            {
                return false;
            }

            // yt-dlp restarts its own speed for every chunk, so it jumps around and is sometimes missing
            if (rate.Update(now, downloaded.Value) is > 0 and var speed)
            {
                segments.Add(speed >= 1048576d
                    ? $"{speed / 1048576d:0.0} MiB/s"
                    : $"{speed / 1024d:0} KiB/s");
                if ((total - downloaded) / speed is > 0 and < 86400 and var eta)
                    segments.Add($"{FormatDuration((int)Math.Ceiling(eta))} left");
            }

            progress = new ImportProgress(string.Join("  ·  ", segments), percent);
            return true;
        }

        if (line.StartsWith(PostprocessPrefix, StringComparison.Ordinal))
        {
            var parts = line[PostprocessPrefix.Length..].Split('|');
            if (parts.Length < 2 || parts[0] is not ("started" or "processing")) return false;
            if (parts[1].Contains("Merger", StringComparison.OrdinalIgnoreCase))
            {
                progress = new ImportProgress("Combining video and audio…");
                return true;
            }

            if (parts[1].Contains("Subtitle", StringComparison.OrdinalIgnoreCase))
            {
                progress = new ImportProgress("Embedding captions…");
                return true;
            }
        }

        return false;
    }

    private static double? TryParseDouble(string raw) =>
        double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
        double.IsFinite(value) ? value : null;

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

    public static async Task<LocalTrack> PrepareAsync(MediaLink link, int quality, IProgress<ImportProgress> progress,
        CancellationToken cancellation, bool audioOnly = false)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Qualities.Contains(quality)) throw new InvalidDataException("Select a supported video resolution.");
        var tool = Find("yt-dlp") ?? throw new InvalidDataException("Set up yt-dlp to add links.");
        var ffmpeg = Find("ffmpeg") ?? throw new InvalidDataException("Set up FFmpeg to add HD video.");
        var runtime = Runtime ?? throw new InvalidDataException("Set up Deno to add links.");
        var isAudioOnly = link.Provider == "SoundCloud" || audioOnly;
        if (link.IsWebPage) await EnsurePublicHostAsync(link, cancellation);
        // route generic web page downloads (including redirects, embedded manifests, and ffmpeg fetches)
        // through a loopback proxy that re-validates every resolved destination IP against IsPublicAddress
        using var proxy = link.IsWebPage ? new PublicOnlyHttpProxy() : null;
        Directory.CreateDirectory(AppPaths.Downloads);
        var temp = Directory.CreateDirectory(Path.Combine(AppPaths.Downloads, $"playroom-link-{Guid.NewGuid():N}"));
        try
        {
            var start = new ProcessStartInfo(tool)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = temp.FullName,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            if (proxy is not null)
            {
                start.Environment["HTTP_PROXY"] = proxy.ProxyUri;
                start.Environment["HTTPS_PROXY"] = proxy.ProxyUri;
                start.Environment["http_proxy"] = proxy.ProxyUri;
                start.Environment["https_proxy"] = proxy.ProxyUri;
                start.Environment["NO_PROXY"] = "";
                start.Environment["no_proxy"] = "";
            }

            foreach (var arg in BuildDownloadArguments(link, quality, audioOnly, ffmpeg, runtime, proxyUri: proxy?.ProxyUri))
                start.ArgumentList.Add(arg);

            using var process = Process.Start(start) ?? throw new IOException("Cannot start yt-dlp.");
            process.StandardInput.Close();
            string? metadataLine = null;
            var diagnostics = new StringBuilder();
            var rate = new DownloadRate();
            var clock = Stopwatch.StartNew();
            var outputTask = Task.Run(async () =>
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                {
                    if (TryParseProgressLine(line, link.Provider, isAudioOnly, rate, clock.Elapsed, out var update))
                        progress.Report(update);
                    else if (!string.IsNullOrWhiteSpace(line))
                        metadataLine = line.Trim();
                }
            });
            var errorTask = Task.Run(async () =>
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                {
                    if (TryParseProgressLine(line, link.Provider, isAudioOnly, rate, clock.Elapsed, out var update))
                        progress.Report(update);
                    else if (diagnostics.Length < 65536)
                        diagnostics.AppendLine(line);
                }
            });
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
                await process.WaitForExitAsync(deadline.Token);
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
                await Task.WhenAll(outputTask, errorTask);
            }

            var text = metadataLine ?? "";
            var diagnostic = diagnostics.ToString();
            if (process.ExitCode != 0 && proxy?.BlockedRequests > 0)
                throw new InvalidDataException("Links to this machine or the local network are not supported.");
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
            CleanupSidecarFiles(temp, file);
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

    // remove sidecar subtitle files left beside the muxed video so LibVLC does not auto-load duplicate tracks
    internal static void CleanupSidecarFiles(DirectoryInfo directory, FileInfo mediaFile)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var candidate in directory.EnumerateFiles())
        {
            if (string.Equals(candidate.Name, mediaFile.Name, comparison))
            {
                continue;
            }

            try { candidate.Delete(); }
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
