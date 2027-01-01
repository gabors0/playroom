using playroom.Models;
using playroom.Services;
using playroom.ViewModels;
using static playroom.Tests.Program;

namespace playroom.Tests;

/// <summary>Offline checks for single-item links, video sources and cache cleanup.</summary>
internal static class MediaImportChecks
{
    public static void Run()
    {
        CheckLinks();
        CheckDownloadArguments();
        CheckSidecarCleanup();
        CheckDownloadProgress();
        CheckDiscoveryFormatting();
        CheckMusicSearch();
        CheckSmartQueueBar();
        CheckToolInstall();
        CheckSpotify();
        CheckVideoChanges();
        CheckSources();
        CheckCacheTrim();
        CheckCacheStorage();
    }

    private static void CheckDownloadArguments()
    {
        var youtube = MediaLink.Parse("https://youtu.be/aqz-KE_bpKQ");
        var enCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        var huCulture = System.Globalization.CultureInfo.GetCultureInfo("hu-HU");
        var huNeutral = System.Globalization.CultureInfo.GetCultureInfo("hu");
        var videoArgs = LinkImport.BuildDownloadArguments(youtube, 720, audioOnly: false, "/usr/bin/ffmpeg", "deno:/usr/bin/deno", enCulture);
        var huVideoArgs = LinkImport.BuildDownloadArguments(youtube, 720, audioOnly: false, "/usr/bin/ffmpeg", "deno:/usr/bin/deno", huCulture);
        var huNeutralArgs = LinkImport.BuildDownloadArguments(youtube, 720, audioOnly: false, "/usr/bin/ffmpeg", "deno:/usr/bin/deno", huNeutral);
        var invariantArgs = LinkImport.BuildDownloadArguments(youtube, 720, audioOnly: false, "/usr/bin/ffmpeg", "deno:/usr/bin/deno", System.Globalization.CultureInfo.InvariantCulture);
        var audioArgs = LinkImport.BuildDownloadArguments(youtube, 720, audioOnly: true, "/usr/bin/ffmpeg", "deno:/usr/bin/deno", enCulture);
        var soundcloud = MediaLink.Parse("https://soundcloud.com/artist/song-1");
        var scArgs = LinkImport.BuildDownloadArguments(soundcloud, 1080, audioOnly: false, "/usr/bin/ffmpeg", "deno:/usr/bin/deno", enCulture);
        var vimeo = MediaLink.Parse("https://vimeo.com/1084537");
        var vimeoArgs = LinkImport.BuildDownloadArguments(vimeo, 720, audioOnly: false, "/usr/bin/ffmpeg", "deno:/usr/bin/deno", enCulture);

        Check(videoArgs.Contains("--merge-output-format") &&
              videoArgs.Contains("bv*+ba/b") && !videoArgs.Contains("--max-filesize") &&
              videoArgs.Contains("--concurrent-fragments") && videoArgs.Contains("--progress") &&
              videoArgs.Contains("--newline") && videoArgs.Contains("--progress-template") &&
              videoArgs.Any(a => a.StartsWith("res:720,", StringComparison.Ordinal)),
            "video mode includes merge-output-format, concurrent fragments, structured progress, and resolution sort");
        Check(videoArgs.Contains("--ignore-errors") &&
              videoArgs.Contains("--extractor-args") &&
              videoArgs.Contains("youtube:skip=translated_subs") &&
              videoArgs.Contains("--write-subs") &&
              videoArgs.Contains("--write-auto-subs") &&
              videoArgs.Contains("--embed-subs") &&
              videoArgs.Contains("en,en-US,en-GB,.*-orig,-en-orig,-en-US-orig,-en-GB-orig,-live_chat"),
            "YouTube video mode embeds manual and auto-generated captions including original-language fallback without duplicating English");
        Check(huVideoArgs.Contains("hu,hu-HU,en,en-US,en-GB,.*-orig,-hu-orig,-hu-HU-orig,-en-orig,-en-US-orig,-en-GB-orig,-live_chat"),
            "YouTube video mode includes the local UI language alongside English and original-language auto captions");
        Check(huNeutralArgs.Contains("hu,en,en-US,en-GB,.*-orig,-hu-orig,-en-orig,-en-US-orig,-en-GB-orig,-live_chat") &&
              invariantArgs.Contains("en,en-US,en-GB,.*-orig,-en-orig,-en-US-orig,-en-GB-orig,-live_chat"),
            "neutral and invariant cultures build deduplicated YouTube subtitle language filters");
        Check(!audioArgs.Contains("--merge-output-format") &&
              !audioArgs.Contains("--ignore-errors") &&
              !audioArgs.Contains("--write-subs") &&
              !audioArgs.Contains("--write-auto-subs") &&
              !audioArgs.Contains("--embed-subs") &&
              audioArgs.Contains("ba") &&
              audioArgs.Contains("proto:https,acodec:aac,ext:m4a:opus:webm,abr") &&
              !audioArgs.Any(a => a.StartsWith("res:", StringComparison.Ordinal)),
            "audio-only mode omits video merge and subtitles and selects audio-only stream");
        Check(!scArgs.Contains("--merge-output-format") &&
              !scArgs.Contains("--ignore-errors") &&
              !scArgs.Contains("--write-subs") &&
              !scArgs.Contains("--write-auto-subs") &&
              scArgs.Contains("ba/b"),
            "SoundCloud always uses audio-only arguments without subtitles");
        Check(!vimeoArgs.Contains("--ignore-errors") &&
              !vimeoArgs.Contains("--write-subs") &&
              !vimeoArgs.Contains("--write-auto-subs"),
            "non-YouTube video links do not add YouTube-specific subtitle flags");
    }

    private static void CheckSidecarCleanup()
    {
        var temp = Directory.CreateTempSubdirectory("playroom-sidecar-");
        try
        {
            var media = new FileInfo(Path.Combine(temp.FullName, "media.mp4"));
            var enSub = Path.Combine(temp.FullName, "media.en.srt");
            var origSub = Path.Combine(temp.FullName, "media.ko-orig.vtt");
            File.WriteAllBytes(media.FullName, [1, 2, 3, 4]);
            File.WriteAllText(enSub, "1\n00:00:00,000 --> 00:00:01,000\nhello\n");
            File.WriteAllText(origSub, "WEBVTT\n");

            LinkImport.CleanupSidecarFiles(temp, media);

            Check(File.Exists(media.FullName) && !File.Exists(enSub) && !File.Exists(origSub),
                "sidecar cleanup removes leftover subtitle files while keeping the muxed media file");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static void CheckDownloadProgress()
    {
        const double MiB = 1048576;
        var rate = new DownloadRate();

        // feeds one yt-dlp line at a chosen time and returns the status text
        string Line(double seconds, string fields, bool audioOnly = false)
        {
            Check(LinkImport.TryParseProgressLine("PLAYROOM_PROGRESS|" + fields, "YouTube", audioOnly,
                rate, TimeSpan.FromSeconds(seconds), out var update), $"progress line parses: {fields}");
            return update.Message;
        }
        string Downloading(double seconds, double mib, double totalMib = 400) =>
            Line(seconds, FormattableString.Invariant($"downloading|{mib * MiB:0}|{totalMib * MiB:0}|NA"));

        Check(Downloading(0, 0) == "YouTube  ·  0%" && Downloading(0.25, 20) == "YouTube  ·  5%",
            "download speed waits for a full second of data");
        Check(Downloading(2, 20) == "YouTube  ·  5%  ·  10.0 MiB/s  ·  0:38 left",
            "download progress shows percent, average speed and time left");
        Check(Downloading(4, 60) == "YouTube  ·  15%  ·  15.0 MiB/s  ·  0:23 left",
            "download speed averages uneven chunks");
        Check(Downloading(12, 100) == "YouTube  ·  25%  ·  5.0 MiB/s  ·  1:00 left",
            "download speed includes time spent waiting for a chunk");
        Check(Downloading(18, 399.5) == "YouTube  ·  100%  ·  49.9 MiB/s  ·  0:01 left",
            "download speed forgets old samples and time left stays visible near the end");
        Check(Downloading(18.1, 398) == "YouTube  ·  100%  ·  49.9 MiB/s  ·  0:01 left",
            "download speed keeps its last value when a retry repeats some bytes");

        Check(Line(18.5, "finished|419430400|419430400|NA") == "YouTube  ·  100%",
            "finished progress reports 100%");
        Check(Downloading(19, 0, 40) == "YouTube  ·  0%" &&
              Downloading(21, 4, 40) == "YouTube  ·  10%  ·  2.0 MiB/s  ·  0:18 left",
            "download speed starts over for the audio stream");

        rate = new DownloadRate();
        Line(0, "downloading|1024|NA|NA", audioOnly: true);
        Check(Line(4, "downloading|2098176|NA|NA", audioOnly: true) == "YouTube audio  ·  2.0 MiB  ·  512 KiB/s",
            "download progress falls back to MiB and KiB/s when total size is unknown");

        Check(LinkImport.TryParseProgressLine("PLAYROOM_POST|started|Merger", "YouTube", false, rate, default, out var merge) &&
              merge.Percent is null && merge.Message == "Combining video and audio…",
            "merger postprocessor reports combining state");
        Check(LinkImport.TryParseProgressLine("PLAYROOM_POST|started|EmbedSubtitle", "YouTube", false, rate, default, out var subs) &&
              subs.Percent is null && subs.Message == "Embedding captions…",
            "subtitle postprocessor reports embedding captions state");
        Check(!LinkImport.TryParseProgressLine("{\"title\":\"Big Buck Bunny\"}", "YouTube", false, rate, default, out _),
            "JSON metadata lines are not treated as progress");
    }

    private static void CheckDiscoveryFormatting()
    {
        Check(LinkImport.FormatDuration(0) == "" &&
              LinkImport.FormatDuration(-5) == "" &&
              LinkImport.FormatDuration(65) == "1:05" &&
              LinkImport.FormatDuration(3661) == "1:01:01",
            "duration formatting handles zero, minutes, and hours");
        Check(LinkImport.FormatViews(0) == "" &&
              LinkImport.FormatViews(920) == "920 views" &&
              LinkImport.FormatViews(84_000) == "84K views" &&
              LinkImport.FormatViews(1_250_000) == "1.3M views" &&
              LinkImport.FormatViews(2_500_000_000) == "2.5B views",
            "view count formatting scales cleanly");
        var subtitle = LinkImport.BuildMatchSubtitle("Blender", "1.2M views", "10:34");
        Check(subtitle == "Blender  ·  1.2M views  ·  10:34" &&
              LinkImport.BuildMatchSubtitle("Blender", "", "10:34") == "Blender  ·  10:34",
            "match subtitle omits empty parts");
        var match = new VideoMatch("https://www.youtube.com/watch?v=aqz-KE_bpKQ", "Big Buck Bunny", subtitle,
            "Blender", "10:34", "1.2M views", "https://i.ytimg.com/vi/aqz-KE_bpKQ/mqdefault.jpg");
        using var row = new VideoMatchViewModel(match);
        Check(row.HasDuration && row.HasViews && row.MetaLine == "Blender  ·  1.2M views" && !row.IsAdding && !row.IsAdded,
            "VideoMatchViewModel exposes duration, views, and meta line");
    }

    private static void CheckMusicSearch()
    {
        static string Column(params string[] runs) =>
            "{\"musicResponsiveListItemFlexColumnRenderer\":{\"text\":{\"runs\":[" +
            string.Join(',', runs.Select(r => $"{{\"text\":\"{r}\"}}")) + "]}}}";
        static string Row(string? id, params string[] columns) => "{\"musicResponsiveListItemRenderer\":{" +
            (id is null ? "" : $"\"playlistItemData\":{{\"videoId\":\"{id}\"}},") +
            $"\"flexColumns\":[{string.Join(',', columns)}]}}}}";
        var rows = new[]
        {
            Row("nV4iEGODQtI", Column("Teen Angst"), Column("M83", " • ", "Before The Dawn Heals Us", " • ", "5:04"), Column("5M plays")),
            Row("nV4iEGODQtI", Column("Duplicate"), Column("M83")),
            Row("aqz-KE_bpKQ", Column("Duet"), Column("First", " & ", "Second", " • ", "1:02:03")),
            Row("bad id", Column("Broken"), Column("Nobody")),
            Row(null, Column("Unavailable"), Column("Nobody"))
        };
        var songs = MusicSearch.Parse($"{{\"contents\":{{\"tabs\":[{{\"items\":[{string.Join(',', rows)}]}}]}}}}");
        Check(songs.Length == 2 && songs.All(s => s.IsSong), "song search keeps playable, unique songs");
        Check(songs[0] is { Title: "Teen Angst", Channel: "M83", Album: "Before The Dawn Heals Us", DurationText: "5:04",
                ViewsText: "5M plays", Url: "https://www.youtube.com/watch?v=nV4iEGODQtI" },
            "song search reads artist, album, length and plays");
        Check(songs[1] is { Channel: "First & Second", Album: "", DurationText: "1:02:03", ViewsText: "" },
            "song search handles several artists and a missing album");
        Check(MusicSearch.Parse("{}").Length == 0 && MusicSearch.Parse("[1,null,\"x\"]").Length == 0,
            "song search tolerates an unexpected response");

        using var song = new VideoMatchViewModel(songs[0]);
        using var video = new VideoMatchViewModel(songs[0] with { IsSong = false });
        Check(!song.ShowAddVideo && video.ShowAddVideo && song.MetaLine == "M83  ·  Before The Dawn Heals Us  ·  5M plays",
            "songs can only be added as audio");
        video.IsAdding = true;
        Check(!video.ShowAddVideo, "adding hides the video button");
    }

    private static void CheckSmartQueueBar()
    {
        var temp = Directory.CreateTempSubdirectory("playroom-discovery-");
        try
        {
            var settings = new JsonSettingsService(Path.Combine(temp.FullName, "settings.json"));
            using var vm = new MainWindowViewModel(() => { }, null, settings);
            Check(!vm.IsSearchQueryDraft && !vm.ShowImportFormat && vm.ShowImportAction == vm.NeedsTool,
                "empty link draft hides the format picker and no-op action button");
            vm.LinkDraft = "   ";
            Check(!vm.IsSearchQueryDraft && !vm.ShowImportFormat && vm.ShowImportAction == vm.NeedsTool,
                "whitespace-only link draft also hides the action button");
            vm.LinkDraft = "";
            Check(vm.SearchSongs && !vm.SearchVideos, "search starts with songs");
            vm.SearchVideos = true;
            Check(!vm.SearchSongs && !vm.IsSearching, "switching category before a search starts nothing");
            vm.SearchSongs = true;

            vm.LinkDraft = "daft punk instant crush";
            Check(vm.IsSearchQueryDraft && vm.ImportLabel == "Search" &&
                  !vm.ShowImportFormat && vm.ShowImportAction,
                "plain text in queue bar switches to Search mode");

            vm.LinkDraft = "https://youtu.be/aqz-KE_bpKQ";
            Check(!vm.IsSearchQueryDraft && vm.ShowImportFormat && vm.ShowImportAction,
                "YouTube URL in queue bar enables media options");
            vm.ImportFormat = "720p";
            Check(!vm.AudioOnly && vm.VideoQuality == "720p", "picking a resolution selects video");
            vm.ImportFormat = "Audio only";
            Check(vm.AudioOnly && vm.VideoQuality == "720p" && (vm.NeedsTool ? vm.ImportLabel == "Set up links" : vm.ImportLabel == "Add audio"),
                "Audio only keeps the preferred resolution and updates import label");

            vm.LinkDraft = "https://open.spotify.com/track/4aawyAB9vmqN3uQ7FjRGTy";
            Check(vm.IsSearchQueryDraft && vm.ImportLabel == "Search" &&
                  !vm.ShowImportFormat && vm.ShowImportAction,
                "Spotify song link in queue bar switches to Search mode");
        }
        finally { temp.Delete(recursive: true); }
    }

    private static void CheckToolInstall()
    {
        var folder = Directory.CreateTempSubdirectory("playroom-tools-");
        try
        {
            var target = Path.Combine(folder.FullName, "tool");
            var first = target + ".first";
            var second = target + ".second";
            File.WriteAllText(first, "one");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(first, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                Check(!LinkImport.IsExecutable(first), "a tool without execute permissions needs attention");
                File.SetUnixFileMode(first, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            File.Copy(first, second);
            LinkImport.CompleteInstall(first, target);
            LinkImport.CompleteInstall(second, target);
            Check(LinkImport.IsExecutable(target), "two copies can finish setup of the same tool");
            File.WriteAllText(second, "two");
            try
            {
                LinkImport.CompleteInstall(second, target);
                throw new InvalidOperationException("Accepted a different tool at the destination.");
            }
            catch (InvalidDataException)
            {
                Check(File.ReadAllText(target) == "one", "setup never replaces a different existing tool");
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    private static void CheckSpotify()
    {
        const string id = "4aawyAB9vmqN3uQ7FjRGTy";
        foreach (var link in new[] { $"spotify:track:{id}", $"https://open.spotify.com/track/{id}",
            $"https://open.spotify.com/intl-nl/track/{id}?si=share#fragment" })
            Check(SpotifyTrack.IsSpotifyLink(link) && SpotifyTrack.ParseId(link) == id, $"Spotify song link: {link}");

        foreach (var link in new[] { $"spotify:album:{id}", $"https://open.spotify.com/playlist/{id}",
            "https://open.spotify.com/socialsession/AbcDe123", "https://spotify.link/AbcDe123", "spotify:track:abc" })
        {
            Check(SpotifyTrack.IsSpotifyLink(link), $"recognize unsupported Spotify link: {link}");
            try { SpotifyTrack.ParseId(link); }
            catch (InvalidDataException) { continue; }
            throw new InvalidOperationException($"Accepted an unsupported Spotify link: {link}");
        }
        foreach (var text in new[] { "", "spotify: a history", "daft punk", "https://open.spotify.com.example.com/track/" + id })
            Check(!SpotifyTrack.IsSpotifyLink(text), $"not a Spotify link: '{text}'");

        static string Page(string entity) =>
            "<html><script id=\"__NEXT_DATA__\" type=\"application/json\">{\"props\":{\"pageProps\":{\"state\":{\"data\":{\"entity\":" +
            entity + "}}}}}</script></html>";
        Check(SpotifyTrack.ParseQuery(Page("""{"name":"Get Lucky","artists":[{"name":"Daft Punk"},{"name":"Pharrell Williams"}]}""")) ==
            "Daft Punk Pharrell Williams Get Lucky", "Spotify search includes every artist");
        foreach (var page in new[] { "", "<html></html>", Page("null"), Page("""{"name":"Home"}"""),
            Page("""{"name":"Home","artists":[]}"""), Page("""{"name":4,"artists":[7]}"""), Page("{"),
            """<script id="__NEXT_DATA__">{"props":{"pageProps":{"status":404}}}</script>""" })
            Check(SpotifyTrack.ParseQuery(page) == null, "unreadable Spotify page gives no search");
    }

    private static void CheckVideoChanges()
    {
        var host = new HostedRoom("Owner", "Tests", "");
        var video = new MediaOffer(Guid.NewGuid(), 500, ".mp4",
            new TrackMetadata("Movie", null, "YouTube", TimeSpan.FromMinutes(3), "media.mp4"));
        RoomUpdate Apply(RoomCommand command) => host.Apply(host.OwnerId, command, _ => false);
        var item = Apply(new(RoomAction.Add, Tracks: [video])).Queue!.Single();
        Apply(new(RoomAction.Play, item.Id));
        Apply(new(RoomAction.Pause));
        Apply(new(RoomAction.Seek, item.Id, PositionMs: 42_000));
        var replace = new RoomCommand(RoomAction.ReplaceVideo, item.Id, Tracks: [video with { FileId = Guid.NewGuid() }]);
        var update = Apply(replace);
        Check(update.Queue is [var next] && next.Id != item.Id && update.Playback is { Playing: false, PositionMs: 42_000 } &&
            update.Playback.TrackId == next.Id, "video quality replacement preserves queue position and paused time");
        Check(Apply(replace).Error != null, "late quality changes cannot replace a different track");
    }

    private static void CheckLinks()
    {
        const string youtube = "https://www.youtube.com/watch?v=aqz-KE_bpKQ";
        const string tiktok = "https://www.tiktok.com/@studio.one/video/6718335390845095173";
        foreach (var (input, provider, canonical) in new[]
        {
            ("  https://youtu.be/aqz-KE_bpKQ?si=share  ", "YouTube", youtube),
            ("https://music.youtube.com/watch?x=1&v=aqz-KE_bpKQ&list=mix", "YouTube", youtube),
            ("https://m.youtube.com/shorts/aqz-KE_bpKQ#fragment", "YouTube", youtube),
            ("https://youtube.com/embed/aqz-KE_bpKQ", "YouTube", youtube),
            ("https://youtube.com/live/aqz-KE_bpKQ", "YouTube", youtube),
            ("https://m.tiktok.com/@studio.one/video/6718335390845095173/?share=1", "TikTok", tiktok),
            ("https://vm.tiktok.com/Zab12/?x=1", "TikTok", "https://vm.tiktok.com/Zab12/"),
            ("https://vt.tiktok.com/Zab12", "TikTok", "https://vt.tiktok.com/Zab12/"),
            ("https://www.tiktok.com/t/Zab12/", "TikTok", "https://www.tiktok.com/t/Zab12"),
            ("https://www.vimeo.com/1084537/abc123?share=copy", "Vimeo", "https://vimeo.com/1084537/abc123"),
            ("https://dailymotion.com/video/x123?foo=1", "Dailymotion", "https://www.dailymotion.com/video/x123"),
            ("https://soundcloud.com/artist/song-1/?si=1", "SoundCloud", "https://soundcloud.com/artist/song-1"),
            ("https://example.com/song.mp3", MediaLink.WebProvider, "https://example.com/song.mp3"),
            ("https://archive.org/details/clip?x=1#t=5", MediaLink.WebProvider, "https://archive.org/details/clip?x=1"),
            ("https://cdn.example.org/live/stream.m3u8", MediaLink.WebProvider, "https://cdn.example.org/live/stream.m3u8"),
            // a lookalike host is never treated as youtube
            ("https://youtu.be.example.com/aqz-KE_bpKQ", MediaLink.WebProvider, "https://youtu.be.example.com/aqz-KE_bpKQ"),
        })
        {
            var link = MediaLink.Parse(input);
            Check(link == new MediaLink(provider, canonical) && MediaLink.Parse(link.Url) == link,
                $"canonical single-item link for {input}");
        }

        foreach (var input in new[]
        {
            "", "relative.mp4", "file:///local.mp4", "http://example.com/song.mp3",
            "https://localhost/clip.mp4", "https://192.168.1.20/clip.mp4", "https://[::1]/clip.mp4",
            "https://open.spotify.com/album/abc", "https://gaming.youtube.com/channel/x",
            "http://youtu.be/aqz-KE_bpKQ", "https://youtu.be:8080/aqz-KE_bpKQ",
            "https://user@youtu.be/aqz-KE_bpKQ",
            "https://youtube.com/watch?v=short", "https://www.youtube.com/playlist?list=mix",
            "https://www.tiktok.com/@artist", "https://www.tiktok.com/@artist/video/wrong",
            "https://soundcloud.com/artist/sets/playlist", youtube + "&x=" + new string('a', 2048),
        })
        {
            try
            {
                MediaLink.Parse(input);
            }
            catch (InvalidDataException)
            {
                continue;
            }
            throw new InvalidOperationException($"Unexpectedly accepted unsupported link {input}");
        }

        var page = MediaLink.Parse("https://example.com/watch/1");
        Check(LinkImport.FailureMessage(page, "ERROR: Unsupported URL: https://example.com/watch/1")
            .StartsWith("No video found on this page", StringComparison.Ordinal), "web page without a video explains why");
        Check(LinkImport.FailureMessage(MediaLink.Parse(youtube), "ERROR: Unsupported URL")
            .StartsWith("YouTube could not provide", StringComparison.Ordinal), "known providers keep the generic failure");
        Check(LinkImport.FailureMessage(page, "ERROR: this video requires login").Contains("sign-in", StringComparison.Ordinal),
            "web page sign-in failure");
        foreach (var address in new[] { "93.184.215.14", "2606:2800:21f:cb07:6820:80da:af6b:8b2c" })
            Check(LinkImport.IsPublicAddress(System.Net.IPAddress.Parse(address)), $"public address {address} allowed");
        foreach (var address in new[] { "127.0.0.1", "10.0.0.5", "172.16.4.1", "192.168.1.20", "169.254.1.1",
            "100.64.0.1", "0.0.0.0", "224.0.0.1", "::1", "::", "fe80::1", "fd00::1", "::ffff:192.168.1.20" })
            Check(!LinkImport.IsPublicAddress(System.Net.IPAddress.Parse(address)), $"local address {address} refused");
    }

    private static void CheckSources()
    {
        foreach (var name in new[] { "film.MP4", "film.m4v", "film.WebM", "film.mov", "film.mkv", "film.avi" })
        {
            var source = MediaSource.FromFile(name);
            Check(source.IsLocalFile && source.IsVideo && source.Location == Path.GetFullPath(name),
                $"local video source for {name}");
        }
        foreach (var name in new[] { "song.mp3", "song.M4A", "film.mp4.wav", "song.weba" })
            Check(!MediaSource.FromFile(name).IsVideo, $"audio source for {name}");

        var uri = new Uri("http://127.0.0.1:48392/media/track");
        var video = MediaSource.FromUri(uri, isVideo: true);
        Check(video.IsVideo && !video.IsLocalFile && !MediaSource.FromUri(uri).IsVideo,
            "proxy sources carry the video flag without a file extension");
    }

    private static void CheckCacheTrim()
    {
        using var cache = new ChunkCache(capacity: 3);
        var pinned = new MediaOffer(Guid.NewGuid(), 3, ".wav",
            new TrackMetadata("Sample", null, null, TimeSpan.FromSeconds(1), "sample.wav"));
        var playing = pinned with { FileId = Guid.NewGuid(), Size = MediaOffer.BlockSize + 3 };
        var idle = pinned with { FileId = Guid.NewGuid() };
        byte[] first = [1, 2, 3];
        byte[] tail = [4, 5, 6];
        cache.Write(pinned, 0, first, CancellationToken.None);
        cache.Write(playing, 1, tail, CancellationToken.None);
        cache.Write(idle, 0, [7, 8, 9], CancellationToken.None);
        Check(cache.PinIfComplete(pinned) && !cache.PinIfComplete(playing), "only complete uploads can be pinned");

        var before = cache.OccupiedBytes;
        Check(cache.Trim(playing.FileId) is [var cleared] && cleared == idle.FileId && cache.Read(idle, 0) == null &&
              cache.OccupiedBytes < before, "trimming drops the idle track and releases trailing storage");
        Check(cache.Read(pinned, 0)?.SequenceEqual(first) == true && cache.Read(playing, 1)?.SequenceEqual(tail) == true &&
              cache.Trim(playing.FileId).Length == 0, "repeated trimming keeps the pinned upload and playing chunks");
        Check(cache.Trim(Guid.Empty) is [var stopped] && stopped == playing.FileId && cache.Read(playing, 1) == null &&
              cache.Read(pinned, 0)?.SequenceEqual(first) == true, "stopping releases the playing track but keeps the pin");
        cache.Remove(pinned.FileId);
        Check(cache.OccupiedBytes == 0 && cache.FilePath == null, "removing the final pin closes the cache");
    }

    private static void CheckCacheStorage()
    {
        var cacheRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppPaths.Cache));
        var downloadsRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppPaths.Downloads));
        Check(downloadsRoot.StartsWith(cacheRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
              Path.GetFileName(downloadsRoot) == "downloads",
            "AppPaths.Downloads is a subdirectory of AppPaths.Cache");

        var root = Directory.CreateTempSubdirectory("playroom-cache-checks-");
        try
        {
            var cacheDir = Path.Combine(root.FullName, "cache");
            var downloadsDir = Path.Combine(cacheDir, "downloads");
            var legacyDir = Path.Combine(root.FullName, "legacy-temp");
            Directory.CreateDirectory(cacheDir);
            Directory.CreateDirectory(downloadsDir);
            Directory.CreateDirectory(legacyDir);

            // missing directories return zero usage without throwing
            var empty = CacheStorage.GetUsage(Path.Combine(root.FullName, "missing-c"),
                Path.Combine(root.FullName, "missing-d"), activeChunkBytes: 0);
            Check(empty.TotalBytes == 0 && empty.DownloadItemCount == 0, "missing directories report zero usage");

            // active + stale .chunks files
            var activeChunks = Path.Combine(cacheDir, "active.chunks");
            var staleChunks = Path.Combine(cacheDir, "stale.chunks");
            File.WriteAllBytes(activeChunks, new byte[1024]);
            File.WriteAllBytes(staleChunks, new byte[2048]);

            // active + orphaned downloads inside downloadsDir
            var activeDownloadDir = Directory.CreateDirectory(Path.Combine(downloadsDir, "playroom-link-active"));
            var activeDownloadFile = Path.Combine(activeDownloadDir.FullName, "media.mp4");
            File.WriteAllBytes(activeDownloadFile, new byte[4096]);

            var orphanDownloadDir = Directory.CreateDirectory(Path.Combine(downloadsDir, "playroom-link-orphan"));
            File.WriteAllBytes(Path.Combine(orphanDownloadDir.FullName, "media.mp4"), new byte[3072]);

            var strayFile = Path.Combine(downloadsDir, "stray.part");
            File.WriteAllBytes(strayFile, new byte[512]);

            // orphaned + protected legacy temp directories
            var legacyOrphanDir = Directory.CreateDirectory(Path.Combine(legacyDir, "playroom-link-old"));
            File.WriteAllBytes(Path.Combine(legacyOrphanDir.FullName, "clip.mkv"), new byte[1536]);

            var legacyProtectedDir = Directory.CreateDirectory(Path.Combine(legacyDir, "playroom-link-keep"));
            File.WriteAllBytes(Path.Combine(legacyProtectedDir.FullName, "clip.mkv"), new byte[256]);

            // unrelated directory in legacy temp must never be touched
            var unrelatedTempDir = Directory.CreateDirectory(Path.Combine(legacyDir, "other-app-temp"));
            File.WriteAllBytes(Path.Combine(unrelatedTempDir.FullName, "data.bin"), new byte[128]);

            var usage = CacheStorage.GetUsage(cacheDir, downloadsDir, activeChunkBytes: 1024, activeChunkPath: activeChunks);
            Check(usage.ActiveChunkBytes == 1024 &&
                  usage.StaleCacheBytes == 2048 &&
                  usage.DownloadsBytes == 4096 + 3072 + 512 &&
                  usage.DownloadItemCount == 3 &&
                  usage.TotalBytes == 1024 + 2048 + 4096 + 3072 + 512,
                "GetUsage accurately sums active chunks, stale chunks and downloads without double-counting");

            var protectedPaths = new HashSet<string>
            {
                activeChunks,
                activeDownloadFile,
                legacyProtectedDir.FullName
            };
            var result = CacheStorage.ClearUnused(cacheDir, downloadsDir, protectedPaths, legacyDir);
            Check(result.BytesFreed == 2048 + 3072 + 512 + 1536 &&
                  result.ItemsRemoved == 4 &&
                  result.SkippedLocked == 0,
                "ClearUnused frees orphaned cache, downloads and legacy temp folders");

            Check(File.Exists(activeChunks) && !File.Exists(staleChunks),
                "ClearUnused keeps active .chunks and deletes stale .chunks");
            Check(Directory.Exists(activeDownloadDir.FullName) && File.Exists(activeDownloadFile) &&
                  !Directory.Exists(orphanDownloadDir.FullName) && !File.Exists(strayFile),
                "ClearUnused preserves protected download folders and deletes orphaned downloads");
            Check(!Directory.Exists(legacyOrphanDir.FullName) &&
                  Directory.Exists(legacyProtectedDir.FullName) &&
                  Directory.Exists(unrelatedTempDir.FullName),
                "ClearUnused cleans only unprotected playroom-link-* folders in legacy temp");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
