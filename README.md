# playroom

A cross-platform desktop app for listening to music together in private rooms, in sync. Built with [Avalonia UI](https://avaloniaui.net/) on .NET 10, developed on Linux and Windows.

There is one app. Creating a room makes your instance the **host**. Joining a room makes it a **client**. Host and client are runtime roles, not separate programs.

> **Phase 9 · Music, video and themes.** Listen or watch together on one computer, on a private IPv4 network, or over a direct WebRTC connection. Use the same build for everyone in a room. Internet rooms need a trusted [signaling service](Signaling/README.md) for introductions. No public service address is bundled.

## Features (current)

- **Create a room** on this computer (the default) or select a specific LAN address and port. Passwords are optional.
- **Join a room** by local code, LAN address (default port `48392`), internet code, or a `playroom://` invite link.
- **Internet rooms** use temporary codes. WebRTC and local or LAN guests can listen, chat and share the same queue together.
- **Classic desktop layout** puts the **Queue** on the left (with inline [public link](#share-a-video-or-song) input, an in-app video player with an expand toggle, and **Spotify** and **YouTube** discovery buttons) and **Room / Chat / Settings** tabs on the right.
- **Queue & metadata** accepts dropped files, **Add files** (`Ctrl+O`), and public links. The app reads media tags and displays embedded album covers on the device that has the original.
- **Playback** supports music and in-app video with LibVLCSharp. Owners and Admins can play, pause, seek, skip and edit the queue. Members can also add items. Each listener controls their own volume and mute.
- **Room & Chat tabs** show connected members, live chat, and room controls. The owner can change roles or remove members. New and manual joins start as Guests.
- **Automatic reconnect** restores the latest queue, playback position and previous role after a short interruption. Leave the room to stop retrying.
- **Synchronized playback** schedules starts and seeks on the host's clock. Late listeners catch up after buffering. Large timing differences trigger a local correction.
- **Progressive playback** starts while the rest of the track downloads. Seek to request a different part of a file. A thin line under a remote track shows progress until it finishes caching. Hover over the status icon for details.
- **Local mode** plays files offline. Importing a public link still requires internet access.
- **Appearance** in **Settings** supports **System**, **Light**, **Dark**, and **Black (AMOLED)** themes. Under the **Default** theme (including Black/AMOLED), use the default blue accent, follow the **System** accent color, or pick a **Custom** hex accent color. Open the **Themes** gallery from **Settings → Appearance** to browse **Colors** (Default + 16 color palettes) or **Characters** (48 optional character palettes); when a character theme is selected and **Show character artwork** is enabled, the portrait renders subtly in the background of the main window.
- **Settings** save your appearance, display name, local mode and optional signaling service address on your device.

## Getting started

### Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- For internet rooms, use an x64 build on Windows or Linux. [DataChannelDotnet](https://www.nuget.org/packages/DataChannelDotnet/1.3.1) supplies the native WebRTC library. The bundled Linux binary references glibc 2.38, libstdc++ with `GLIBCXX_3.4.32` and OpenSSL 3. Older distributions may need newer runtimes to use WebRTC.
- Windows internet rooms also need the [Microsoft Visual C++ v14 Redistributable for x64](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist?view=msvc-170). The self-contained .NET build includes OpenSSL but depends on the system for the Visual C++ runtime.
- On **Linux**, install VLC 3 with `libvlc.so.5`, `libvlccore.so.9`, codecs and audio output plugins from your distribution. The self-contained Linux build still needs these system libraries. On **Windows**, `VideoLAN.LibVLC.Windows` supplies the native player automatically.

### Build and run

```sh
dotnet run
```

For a release build:

```sh
dotnet build -c Release
```

Debug builds include Avalonia's developer tools (press `F12` in the running app).

### Share a video or song

1. In a room or in Local mode, paste or drop a public HTTPS link into the queue. Supported link formats include YouTube videos and Shorts, TikTok videos, Vimeo videos, Dailymotion videos and SoundCloud tracks. Only share media you have permission to share.
2. Choose a preferred video resolution and select **Set up links** if prompted, or **Add link** if the tools are ready. The person adding the link prepares one temporary file before it appears in the queue. You can cancel during preparation. Other listeners receive media through the room and need no extra tools.
3. The owner or an Admin can double-click the item to play it for everyone. Use the expand toggle in the video player to expand it and `Esc` to restore the queue.

**Search** accepts a song and artist and shows up to six YouTube results. Check the title, channel and duration or use **Preview** to open a result on YouTube. Select **Add to queue** on the version you want. Only the search text goes into the YouTube search. Results stay on your device until you add one.

**Video quality** defaults to 1080p and offers 360p through 2160p. The app asks for the closest available resolution at or below your preference and can use the smallest available higher format if necessary. The queue shows the actual resolution when provided. FFmpeg combines separate video and audio without re-encoding. To change the current video, hover over its top left, choose a resolution and select **Apply**. The person who imported it needs queue editing permission. The old copy keeps playing while the replacement downloads. Everyone switches at the same queue position and playback time.

The importer accepts one item at a time up to 1 GiB with a ten-minute timeout. Combining separate streams can temporarily need twice the file size on disk. Live streams, playlist downloads, protected media and sign-in flows are unsupported. Provider restrictions, format availability and network conditions can prevent individual imports. Removing an import or leaving the room releases the temporary source. In Local mode, clear the queue or close the app.

The importer looks for [yt-dlp](https://github.com/yt-dlp/yt-dlp), [FFmpeg](https://ffmpeg.org/) and a [supported JavaScript runtime](https://github.com/yt-dlp/yt-dlp/wiki/EJS) in the app's local `tools` directory and on `PATH`. On Windows and Linux x64, **Set up links** downloads missing tools from GitHub releases, including [ffmpeg-static](https://github.com/eugeneware/ffmpeg-static/releases/tag/b6.1.1), and checks pinned SHA-256 hashes. It uses Deno if available, otherwise Node, and downloads Deno if neither is installed. Tools live beside `settings.json` in the `tools` subdirectory. Other architectures need a compatible local installation.

### Spotify links and Jam

Paste a Spotify track, album, playlist, artist, podcast, episode, audiobook or Jam link in the queue or **Spotify links** panel. Spotify URIs such as `spotify:track:…` also work. The sender requests a public title through [Spotify oEmbed](https://developer.spotify.com/personal/documentation/embeds/tutorials/using-the-oembed-api) when available. Up to 50 links remain available while the room is open, including to late joiners. An owner or Admin can remove a link. In Local mode the list stays on that device for the session.

Each listener chooses **Open Spotify** to play in Spotify. Albums and playlists open as collections. For synchronized Spotify playback, start a [Spotify Jam](https://support.spotify.com/us/article/jam/) in Spotify and share the invite. Remote Jam listeners need Premium. Playroom never downloads or rebroadcasts Spotify audio. For a separate version in the Playroom queue, select **Search YouTube**, enter the artist and song yourself and review the matches.

### Invitations

The host can **Copy invite link**. In the other app, paste the link under **Join a room** (or drop it on the window), check the destination, and join. The link uses the active internet code when available, otherwise the LAN address or same-computer code. It omits passwords and the signaling service. These `playroom://` links are handled inside the app.

### Listen on two computers

1. Use the same Phase 9 build on both computers, connected to a trusted LAN. Turn off **Local mode** in Settings if the Room tab is hidden.
2. On the host, choose your private IPv4 address under **Create a room**. Use **Refresh** after changing networks. Keep port `48392` or choose a free TCP port. Set a room password to restrict access and select **Create room**.
3. Share the displayed address, for example `192.168.1.24:48392`. On the second computer, enter the address and password under **Join a room**, then join. LAN connections are encrypted with TLS and pin the host's certificate for automatic reconnection.
4. Add an audio file with **Ctrl+O** and start playback. Right-click a track to move it up or down. The owner can assign roles or remove a member in the Room tab. A removed member can manually join again as a Guest.

The host listens on the selected address only. Supported LAN ranges are `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16` and `169.254.0.0/16`. If joining fails, check the selected interface and port, whether the network allows devices to communicate, and the host's private-network firewall settings. No port forwarding is needed.

### Listen on one computer

Open two copies of playroom. Leave **Host on** set to **This computer only** and create a room. In the second copy, enter the short code or `127.0.0.1:48392` under **Join a room** (plus the password if required) and join. Loopback messages are unencrypted. Use a room-specific password on a trusted computer.

Rooms support up to 16 clients and 250 queue entries. Chat is live only. When a connection drops, the client retries for up to 25 seconds using a one-use, in-memory return ticket. On LAN it also checks the same host certificate. Leaving as host closes the room. A new room at the same address needs a fresh join.

### Listen over the internet

1. Use a trusted [HTTPS Worker deployment](Signaling/README.md#deployment) or the [local Worker](Signaling/README.md#local-development) for a same-computer test. Under **Settings → Internet codes**, save the same service address on both copies of playroom. Clearing it disables new internet invites.
2. The host can leave **Host on** set to **This computer only**. Set a room-specific password if desired, create the room, then select **Create internet code**. Share this temporary code privately. Local room codes have a separate purpose.
3. The guest enters the internet code and optional password under **Join a room** (or pastes a `playroom://` internet invite link), then joins. The room status shows **WebRTC** after admission.
4. **Stop** retires the invite. Existing connections keep working. New joins and automatic reconnects require an active code, which expires after four hours. Leaving as host closes the whole room.

Direct connections reveal network addresses to the other peer and the signaling service during setup. Use a trusted service and share codes only with people you trust. The app exchanges the room password, names, chat, queue, clock samples and original media over WebRTC after setup. It sends none of those to the Worker.

With a non-loopback signaling address, both peers use [Cloudflare STUN](https://developers.cloudflare.com/realtime/turn/) on UDP port 3478 to discover possible direct routes. No TURN relay is included. Some NATs or networks that block UDP prevent direct connections. If setup times out, check that the host still has an active code and try a network that permits peer connections. A LAN address remains available for listeners on the same network.

### Playback timing

The host schedules playback **350 ms ahead** so each player can prepare its source. Pause takes effect immediately. Seeking while paused keeps the room silent. A newer playback command or leaving the room cancels a pending start. Solo playback starts immediately.

Clients estimate the host's monotonic clock when joining and refresh the estimate during playback. A listener joining mid-track or seeking into an uncached region requests the file header and an estimated target chunk. LibVLC handles exact byte ranges. If buffering runs past the scheduled start, playback begins at the updated host position.

Each player compares its reported position with the room timeline. Differences below 250 ms are ignored. Differences from 250 to 750 ms are corrected on the next playback command. Larger differences trigger a local seek, with a two-second cooldown to avoid repeated corrections. Hardware output latency and network conditions can still affect what listeners hear.

### Streaming and cache

- The host relays uploads to other listeners. Keep the original file available while sharing it. If an uploader leaves, the host keeps completed uploads in the room and removes incomplete ones.
- Each receiving instance caches up to **512 MiB** in a private temporary file under `%LOCALAPPDATA%\playroom\cache` on Windows or `$XDG_CACHE_HOME/playroom/cache` (default `~/.cache/playroom/cache`) on Linux. Leaving the room or clearing the queue releases the cache. Your music library stays unchanged.
- Playback takes priority over background work. The app prefetches the start of the next track, caches the current track, and then finishes caching the next track in the background. Tracks larger than 256 MiB use a moving prefetch window. Older chunks can be downloaded again after eviction.
- **Settings → Clear idle cache** drops cached items except the current track and complete uploads the host is keeping for a departed uploader. The cache file can shrink when its trailing blocks are free.

### Run the integration test

Close any existing localhost room first so the default port is available.

```sh
dotnet run --project Tests/Playroom.Integration.csproj
```

The test starts two headless Avalonia windows in separate processes using LibVLC, generated WAV files and isolated settings. It checks admission, role changes, chat, queue editing, playback timing, seeking, automatic advance, reconnect after a forced drop, member removal and shutdown. It also stalls a chunk during playback, checks exact HTTP response bytes and cache eviction, and routes an upload through the host to a third listener. Sync checks cover different clock offsets, delayed replies, cancelled starts and buffering past a deadline. The test moves a running LibVLC client four seconds behind and ahead, then checks that it returns to within 250 ms of the timeline.

To exercise LAN hosting, run the following on a trusted network. This adds a temporary password-protected room on a private IPv4 interface and checks encrypted LAN joining, playback in another process, permissions and recovery on the same machine.

```sh
dotnet run --project Tests/Playroom.Integration.csproj -- --lan
```

For WebRTC, run [the desktop integration test](Signaling/README.md#checks) from `Signaling/`. It uses a temporary local Worker, real WebRTC channels and two LibVLC processes. It exercises mixed TCP and WebRTC membership, fragmented queues, upload relay, drift correction, role recovery and code retirement. It requires no public Worker or external STUN service.

For an optional live test with the link tools installed, run `dotnet run --project Tests/Playroom.Integration.csproj -- --links "<public-video-url>"`. This contacts the provider and checks two players, pause, resize, seek, resume and cleanup. To inspect the desktop layouts without external downloads, run `dotnet run --project Tests/Playroom.Integration.csproj -- --preview "<output-directory>"`. Append a local video path to include playback screenshots.

### Check the files before packaging

With PowerShell 7.4 or newer and the .NET 10 SDK, run the following from the project root.

```sh
pwsh -File Tests/Test-Publish.ps1
```

This creates fresh self-contained Release folders for Windows and Linux x64 under the printed temporary path. It checks the file list against the dependency manifest, verifies Windows VLC files against the restored package, checks the native binaries' architecture and rejects local build paths in the app assembly. It leaves the folders for inspection. It does not create installers, sign files, upload anything or change Git.

The check defaults to the 16 regular themes. Add `-IncludeCharacterThemes` for a private preview with all 48 portraits. Normal builds retain the portraits by default. To omit the artwork in a separate build, pass `-p:IncludeCharacterThemes=false` and use a fresh output directory.

On each target OS, close any room on port 48392 and run its own playback check.

```sh
pwsh -File Tests/Test-Publish.ps1 -RuntimeIdentifier win-x64 -SmokeTest
pwsh -File Tests/Test-Publish.ps1 -RuntimeIdentifier linux-x64 -SmokeTest
```

This runs the headless test harness on a separate copy of the checked files. It renders the UI, starts the native WebRTC library without signaling, and exercises two-process playback, cache and reconnect behavior. Append `-SampleVideo "<local-file>"` to exercise video. Cross-building on Windows cannot verify Linux audio output, graphics, library loading or executable permissions. Check a real desktop, speakers and a second device on each target before release.

### Character artwork

The portraits are unofficial AI-generated fan illustrations for personal preview. Playroom is unaffiliated with the original creators. Character selections draw on [Anime Corner's spring 2026 poll](https://animecorner.me/best-female-character-ranking-spring-2026-anime-season/), [summer rankings](https://animecorner.me/polls/vote/aots-summer2026-female-character/results) and [annual rankings](https://animecorner.me/best-female-character-of-the-year-ranking-2025-anime-awards/). Review permissions before distributing any character art, including [Team Salvato's DDLC guidelines](https://teamsalvato.com/ip-guidelines).

### Settings location

Playroom saves to `settings.json` in the user's local data directory. On Linux, an absolute `XDG_DATA_HOME` overrides the default location. Each save replaces the file after the new copy is complete. If saving fails, Settings warns that changes only apply to this session.

| OS      | Path                                      |
| ------- | ----------------------------------------- |
| Linux   | `~/.local/share/playroom/settings.json`   |
| Windows | `%LOCALAPPDATA%\playroom\settings.json`   |

## Project layout

```text
Program.cs, App.axaml(.cs)   App entry point, Avalonia setup, and player lifetime
Models/                      AppSettings, MediaSource, TrackMetadata, RoomRole, RoomConnectionKind
Services/
  AudioMetadataReader.cs     Reads audio tags and duration via TagLibSharp
  HostedRoom.cs              Host decisions, role checks and playback state
  RoomSession.cs             Join handshake, member lifecycle and ordered updates
  SignalingClient.cs         Temporary internet codes and WebSocket setup messages
  WebRtcSetup.cs             Per-guest SDP and ICE exchange over signaling
  WebRtcRoomTransport.cs     Direct data channels for control, sync and file replies
  RoomClock.cs               Host clock estimate from recent round trips
  PlaybackSync.cs            Queue item scheduling, late starts and drift thresholds
  RoomAddress.cs             Private IPv4 interface selection and endpoint parsing
  TcpRoomTransport.cs        Loopback TCP and verified LAN TLS connections
  MediaPeer.cs               Routes chunk requests and responses alongside room messages
  RoomMedia.cs               Tracks shared files, relays uploads and prefetches chunks
  ChunkCache.cs              Bounded per-session disk storage
  LocalMediaProxy.cs         HTTP byte ranges for LibVLC
  IMediaPlayer.cs            Playback engine abstraction
  JsonSettingsService.cs     Loads and saves local settings
  AppPaths.cs                Resolves per-user data and cache paths
  LibVlcMediaPlayer.cs       Cross-platform LibVLCSharp audio and video playback
  LinkImport.cs              Local preparation of public single-item links
  LinkDiscovery.cs           Spotify link titles and YouTube search results
  VideoFrames.cs             LibVLC frame delivery to the desktop video surface
  NullMediaPlayer.cs         No-op player for the Avalonia designer and tests
ViewModels/                  MVVM view models (CommunityToolkit.Mvvm)
  MainWindowViewModel.cs     Screens, forms, queue actions, chat, settings, status bar
  MainWindowViewModel.Room.cs Session lifecycle and room updates
  MainWindowViewModel.Signaling.cs  Signaling settings, code controls and waiting status
  MainWindowViewModel.Studio.cs     Invites, links, album art and cache controls
  MainWindowViewModel.Discovery.cs  Spotify shares and YouTube result selection
  StudioPreset.cs            Personal theme selections and portrait gallery
  RoomViewModel.cs           Room info and members
  QueueTrackViewModel.cs     One queued track and its metadata/source
  PlayerViewModel.cs         Playback state and controls over the queue
Views/MainWindow.axaml       The whole UI
Signaling/                   Cloudflare Worker, Durable Object, tests and deployment instructions
project_plan.md              Full architecture and roadmap
```

**Stack:** Avalonia 12, [Semi.Avalonia](https://github.com/irihitech/Semi.Avalonia) theme, CommunityToolkit.Mvvm, LibVLCSharp, TagLibSharp, compiled bindings by default.

## Architecture

The host never re-encodes or streams live audio. Instead:

- The **host owns room state**: the queue, the members and their permissions. It sends timestamped sync commands such as "play item X at position Y, starting at host time T".
- **Each client plays the original media locally** with LibVLCSharp.
- **Playback follows the host clock**. The scheduler works with queue item IDs and time positions. Media preparation handles the underlying source. The host alone advances the queue when playback ends. Volume and mute are independent.
- **Progressive streaming** uses 128 KiB chunks over the room connection. LibVLC requests byte ranges from a per-session HTTP proxy bound to `127.0.0.1` on a dynamic port. Cache misses go to the host, which reads its own originals or requests chunks from the uploader.
- **Transport is abstracted** through `IRoomTransport`. LAN rooms use TLS with a new certificate for each room. Same-computer rooms use loopback TCP. WebRTC uses two reliable ordered data channels. One carries room control, clock samples and chunk requests. The other carries chunk replies matched by request ID. Messages are fragmented into pieces up to 16 KiB, with limits on queued bytes and outstanding messages.
- **Internet setup** uses a Cloudflare Worker and one temporary Durable Object per code. It routes WebRTC offers, answers and ICE candidates between a host and individual joiners. See the [service protocol and tests](Signaling/README.md).

### Roles

| Role   | Description                                  |
| ------ | -------------------------------------------- |
| Owner  | Created the room; full control               |
| Admin  | Controls playback and the queue              |
| Member | Can add tracks                               |
| Guest  | Listens only                                 |

## Roadmap

Full details are in [`project_plan.md`](project_plan.md).

1. ✅ **App shell**: UI with fake room state
2. ✅ **Local audio playback**: LibVLCSharp playback, local file picker, and TagLibSharp metadata
3. ✅ Two-instance localhost prototype (host + client on one machine)
4. ✅ Progressive chunked streaming and cache
5. ✅ LAN rooms with permissions and reconnect handling
6. ✅ Host-authoritative playback sync
7. ✅ Cloudflare signaling service for room codes
8. ✅ WebRTC transport
9. ✅ Invite links, drag and drop, local covers, cache controls, themes and synchronized video links
10. Packaging: Windows installer, Linux Flatpak/AppImage

Direct media URLs and peer-to-peer chunk sharing remain future work.
