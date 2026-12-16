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
        CheckDiscoveryFormatting();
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
        var videoArgs = LinkImport.BuildDownloadArguments(youtube, 720, audioOnly: false, "/usr/bin/ffmpeg", "deno:/usr/bin/deno");
        var audioArgs = LinkImport.BuildDownloadArguments(youtube, 720, audioOnly: true, "/usr/bin/ffmpeg", "deno:/usr/bin/deno");
        var soundcloud = MediaLink.Parse("https://soundcloud.com/artist/song-1");
        var scArgs = LinkImport.BuildDownloadArguments(soundcloud, 1080, audioOnly: false, "/usr/bin/ffmpeg", "deno:/usr/bin/deno");

        Check(videoArgs.Contains("--merge-output-format") &&
              videoArgs.Contains("bv*[filesize<?950M]+ba/b[filesize<?1G]") &&
              videoArgs.Any(a => a.StartsWith("res:720,", StringComparison.Ordinal)),
            "video mode includes merge-output-format, video+audio format selector, and resolution sort");
        Check(!audioArgs.Contains("--merge-output-format") &&
              audioArgs.Contains("ba[filesize<?1G]/ba") &&
              audioArgs.Contains("proto:https,acodec:aac,ext:m4a:opus:webm,abr") &&
              !audioArgs.Any(a => a.StartsWith("res:", StringComparison.Ordinal)),
            "audio-only mode omits video merge and selects audio-only stream");
        Check(!scArgs.Contains("--merge-output-format") &&
              scArgs.Contains("ba[filesize<?1G]/b[filesize<?1G]"),
            "SoundCloud always uses audio-only arguments");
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
        Check(row.HasDuration && row.HasViews && row.MetaLine == "Blender  ·  1.2M views" && row.IsIdle,
            "VideoMatchViewModel exposes duration, views, and meta line");
    }

    private static void CheckSmartQueueBar()
    {
        var temp = Directory.CreateTempSubdirectory("playroom-discovery-");
        try
        {
            var settings = new JsonSettingsService(Path.Combine(temp.FullName, "settings.json"));
            using var vm = new MainWindowViewModel(() => { }, null, settings);
            Check(!vm.IsSearchQueryDraft && !vm.SpotifyDraft && vm.ShowAudioOnlyToggle && vm.ShowVideoQualityPicker,
                "empty link draft is not a search query");

            vm.LinkDraft = "daft punk instant crush";
            Check(vm.IsSearchQueryDraft && !vm.SpotifyDraft && vm.ImportLabel == "Search" &&
                  !vm.ShowVideoQualityPicker && !vm.ShowAudioOnlyToggle,
                "plain text in queue bar switches to Search mode");

            vm.LinkDraft = "https://youtu.be/aqz-KE_bpKQ";
            Check(!vm.IsSearchQueryDraft && !vm.SpotifyDraft && vm.ShowAudioOnlyToggle && vm.ShowVideoQualityPicker,
                "YouTube URL in queue bar enables media options");
            vm.AudioOnly = true;
            Check(!vm.ShowVideoQualityPicker && (vm.NeedsTool ? vm.ImportLabel == "Set up links" : vm.ImportLabel == "Add audio"),
                "AudioOnly hides video quality picker and updates import label");

            vm.LinkDraft = "https://open.spotify.com/track/4aawyAB9vmqN3uQ7FjRGTy";
            Check(vm.SpotifyDraft && !vm.IsSearchQueryDraft && vm.ImportLabel == "Share Spotify" &&
                  !vm.ShowVideoQualityPicker && !vm.ShowAudioOnlyToggle,
                "Spotify URL in queue bar switches to Share Spotify mode");

            // SpotifyLinkDraft stays independent from LinkDraft
            Check(vm.SpotifyLinkDraft == "" && !vm.HasValidSpotifyDraft,
                "Spotify tab draft is independent from queue bar LinkDraft");
            vm.SpotifyLinkDraft = "spotify:album:4aawyAB9vmqN3uQ7FjRGTy";
            Check(vm.HasValidSpotifyDraft && vm.LinkDraft == "https://open.spotify.com/track/4aawyAB9vmqN3uQ7FjRGTy",
                "updating SpotifyLinkDraft validates independently without altering LinkDraft");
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
        const string album = "https://open.spotify.com/album/" + id;
        foreach (var kind in new[] { "album", "track", "playlist", "artist", "show", "episode", "audiobook", "chapter" })
        {
            var canonical = $"https://open.spotify.com/{kind}/{id}";
            Check(SpotifyShare.Parse($"spotify:{kind}:{id}") == canonical &&
                SpotifyShare.Parse($"https://open.spotify.com/intl-nl/{kind}/{id}?si=share#fragment") == canonical,
                $"Spotify {kind} URI and link");
        }
        Check(SpotifyShare.Parse("https://spotify.link/AbcDe123?si=share") == "https://spotify.link/AbcDe123" &&
            SpotifyShare.Parse("https://open.spotify.com/socialsession/AbcDe123") != null, "Spotify Jam invite");
        foreach (var invalid in new[] { "spotify:track:abc", "https://open.spotify.com/test/" + id,
            "https://open.spotify.com.example.com/album/" + id, "https://other@open.spotify.com/album/" + id,
            "https://open.spotify.com:123/album/" + id, "https://spotify.link/a/b", "http://spotify.link/A12" })
            Check(SpotifyShare.Parse(invalid) == null, "reject malformed Spotify links");

        var validShare = new SpotifyShare(Guid.NewGuid(), album, "Album", "Guest");
        Check(validShare.IsValid() &&
            !(validShare with { Title = "Album\nName" }).IsValid() &&
            !(validShare with { AddedBy = "Guest\0" }).IsValid(),
            "reject control characters in Spotify share metadata");

        var host = new HostedRoom("Owner", "Tests", "");
        var member = Guid.NewGuid();
        host.Join(member, new JoinRequest("Guest", "", null, RoomSession.Protocol));
        var share = new RoomCommand(RoomAction.ShareSpotify, Text: album, DisplayTitle: "Album");
        Check(host.Apply(member, share, _ => false).Error != null, "guest cannot publish Spotify links");
        host.Apply(host.OwnerId, new(RoomAction.SetRole, member, Role: RoomRole.Member), _ => false);
        var item = host.Apply(member, share, _ => false).Spotify!.Single();
        Check(host.Snapshot(member).Spotify is [{ AddedBy: "Guest", Url: album }] &&
            host.Apply(member, share, _ => false).Error != null, "Spotify shared once, also in join snapshot");
        var remove = new RoomCommand(RoomAction.RemoveSpotify, item.Id);
        Check(host.Apply(member, remove, _ => false).Error != null &&
            host.Apply(host.OwnerId, remove, _ => false).Spotify is [], "only queue editors can remove Spotify links");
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
        })
        {
            var link = MediaLink.Parse(input);
            Check(link == new MediaLink(provider, canonical) && MediaLink.Parse(link.Url) == link,
                $"canonical single-item link for {input}");
        }

        foreach (var input in new[]
        {
            "", "relative.mp4", "file:///local.mp4", "https://example.com/song.mp3",
            "http://youtu.be/aqz-KE_bpKQ", "https://youtu.be:8080/aqz-KE_bpKQ",
            "https://user@youtu.be/aqz-KE_bpKQ", "https://youtu.be.example.com/aqz-KE_bpKQ",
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
