# playroom

A cross-platform desktop app for watching and listening to media together in private rooms, in sync. Built with [Avalonia UI](https://avaloniaui.net/) on .NET 10, developed on Linux and Windows.

There is one app. Creating a room makes your instance the **host**. Joining a room makes it a **client**. Host and client are runtime roles, not separate programs.

> **Phase 9 · Video, links and themes.** Watch and listen to media together on one computer, on a private IPv4 network, or over a direct WebRTC connection. Use the same build for everyone in a room. Online rooms use a [signaling server](Signaling/README.md) for introductions (defaulting to `https://playroom.gs0.workers.dev`, configurable or clearable in Settings).

## Features (current)

- **Create a room** online in one click and share the invite code it gives you, or unfold **Host on LAN or this computer** for a local room. Passwords are optional.
- **Join a room** by invite or local code, or unfold **Join by IP address** for a LAN address (default port `48392`).
- **Internet rooms** use temporary codes. WebRTC and local or LAN guests can watch, listen, chat and share the same queue together.
- **Classic desktop layout** puts the **Queue** on the left (with inline [public link](#share-a-video-or-song) input, an in-app video player with in-window maximize (`T`) and fullscreen (`F`) toggles, and YouTube search in the same box) and **Room / Chat / Settings** tabs on the right.
- **Clear queue** asks for confirmation before removing all items. Choose **Cancel** or press `Esc` to keep playing.
- **Queue & metadata** accepts dropped video and audio files, **Add files** (`Ctrl+O`), and public links. The app reads media tags, displays embedded album covers on the device that has the original, and can show concise audio/video quality details in the status bar.
- **Playback** supports local and imported video and audio in-app with LibVLCSharp. Owners and Admins can play, pause, seek, skip and edit the queue. Members can also add items. Everyone controls their own volume and mute. When anyone plays, pauses, seeks or skips, a short label with their name (or **You**, also in solo mode) appears across the middle of the video (rewinds and previous on the left, play and pause in the centre, skips ahead and next on the right). Someone else's action also reveals the video controls. For songs, the label appears centred just above the playback bar. Pause labels stay until playback resumes, and the rest fade after two seconds.
- **Room & Chat tabs** show connected members, live chat, and room controls (including an optional **Pause on buffer** toggle for video playback, controllable by Owners and Admins and visible to everyone). The owner can change roles or remove members, and picks the role new people get with **New people join as** (**Admin** by default, so friends share the controls; choose **Guest** for public rooms).
- **Name colors** tell people apart in the member list, chat and playback labels. Each person gets a free color automatically, or picks one with the circle next to **Username** in Settings. Every viewer sees a shade that is readable on their own theme.
- **Automatic reconnect** restores the latest queue, playback position and previous role after a short interruption. Leave the room to stop retrying.
- **Synchronized playback** schedules starts and seeks on the host's clock. Late joiners catch up after buffering. Large timing differences trigger a local correction. Any member can right-click a queue item and choose **Sync now** to cache it locally ahead of background prefetch or immediately realign the current item locally, or open **Sync details** (also available from the player bar and over maximized or fullscreen video) to see the overall status, two-minute charts and live sync, clock, transfer and bitrate diagnostics, and copy a privacy-safe report.
- **Progressive playback** starts while the rest of the file downloads and continues preloading ahead of the playhead while paused. Both the inline and video overlay seek bars show the contiguous buffered range ahead of the playhead, and a buffering indicator appears over video when playback stalls or waits for another member. A thin line under a remote item shows progress until it finishes caching. Hover over the status icon for details.
- **Local mode** plays files offline. Importing a public link still requires internet access.
- **Appearance** in **Settings → Appearance** supports **System**, **Light**, **Dark**, and **Black (AMOLED)** themes, an inline row of single-color circles (**Default** plus 16 colors, with no popup picker), MIT-licensed **Doki Theme** palettes, and optional background images. Under **Default** (including Black AMOLED), choose **Default**, **System**, or a **Custom** hex accent color. Character artwork is not bundled; click **Download artwork** to fetch and cache a selected character's transparent PNG locally from `doki-theme/doki-theme-assets`, or use **Choose image…** to pick any local PNG, JPEG, or WebP file to display subtly in the main window background on any theme. See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for theme and library attributions.
- **Settings** save your appearance, display name, name color, local mode and signaling server address on your device.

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

1. In a room or in Local mode, paste or drop a public HTTPS link into the queue. Supported link formats include YouTube videos and Shorts, TikTok videos, Vimeo videos, Dailymotion videos and SoundCloud tracks. Other web pages work when the video is in the page itself (a `<video>` tag, `og:video` or an HLS/DASH stream). Direct audio file links are added as songs. Pages that load their player with scripts, DRM services and links to your own machine or local network do not work. Only share media you have permission to share.
2. Choose **Audio only** or a preferred video resolution and select **Set up links** if prompted, or **Add link** if the tools are ready. The person adding the link prepares one temporary file before it appears in the queue. You can cancel during preparation. Other members receive media through the room and need no extra tools.
3. The owner or an Admin can double-click the item to play it for everyone. Use **Maximize in window** (`T`) to fill the app window while keeping it resizable, **Enter fullscreen** (`F`) for fullscreen, switch freely between them, and press `Esc` to restore the queue. The video overlay controls and cursor hide after 2.5 seconds of inactivity, even when paused. Move the pointer or press a key to bring them back.

To search YouTube, type a title, song or artist in the same box. It shows up to ten results. **Songs** finds album versions on YouTube Music, which often sound better than old video uploads, and adds them as audio. **Videos** searches all of YouTube, including music videos and live versions. Check the title, artist and duration or use **Preview** to open a result on YouTube. Select **+ Audio** or pick a resolution under **+ Video** on the version you want. Only the search text goes into the search, without signing in. If song search is unavailable, use **Videos** or paste a YouTube Music link. Results stay on your device until you add one.

**Video quality** defaults to 1080p and offers 360p through 2160p. The app asks for the closest available resolution at or below your preference and can use the smallest available higher format if necessary. The queue shows the actual resolution when provided. FFmpeg combines separate video and audio without re-encoding. To change the current video, hover over its top left, choose a resolution and select **Apply**. The person who imported it needs queue editing permission. The old copy keeps playing while the replacement downloads. Everyone switches at the same queue position and playback time.

The importer downloads links in order (you can queue additional links while one is downloading) with a ten-minute timeout per item and no size limit beyond free disk space. Combining separate streams can temporarily need twice the file size on disk. Live streams, playlist downloads, protected media and sign-in flows are unsupported. Provider restrictions, format availability and network conditions can prevent individual imports. Removing an import or leaving the room releases the temporary source. In Local mode, clear the queue or close the app.

The importer looks for [yt-dlp](https://github.com/yt-dlp/yt-dlp), [FFmpeg](https://ffmpeg.org/) and a [supported JavaScript runtime](https://github.com/yt-dlp/yt-dlp/wiki/EJS) in the app's local `tools` directory and on `PATH`. On Windows and Linux x64, **Set up links** downloads missing tools from GitHub releases, including [ffmpeg-static](https://github.com/eugeneware/ffmpeg-static/releases/tag/b6.1.1), and checks pinned SHA-256 hashes. It uses Deno if available, otherwise Node, and downloads Deno if neither is installed. Tools live beside `settings.json` in the `tools` subdirectory. Other architectures need a compatible local installation.

### Spotify song links

Paste a link to one Spotify song in the queue or search box, and playroom looks up its title and artist on Spotify's public embed page, then searches YouTube Music for it, or regular YouTube if there is no match. Pick the version you want to add it to the queue. URIs such as `spotify:track:…` also work.

playroom never plays, downloads or rebroadcasts Spotify audio. Albums, playlists, podcasts, Jam invites and shortened `spotify.link` addresses are not supported.

### Watch or listen on two computers

1. Use the same Phase 9 build on both computers, connected to a trusted LAN. Turn off **Local mode** in Settings if the Room tab is hidden.
2. On the host, unfold **Host on LAN or this computer** under **Create a room** and choose your private IPv4 address. Use the refresh button after changing networks. Keep port `48392` or choose a free TCP port. Set a room password to restrict access and select **Create local room**.
3. Share the displayed address, for example `192.168.1.24:48392`. On the second computer, unfold **Join by IP address** under **Join a room**, enter the password and address, then select **Join by address**. LAN connections are encrypted with TLS and pin the host's certificate for automatic reconnection.
4. Add a video or audio file with **Ctrl+O** and start playback. Right-click an item to move it up or down. The owner can assign roles or remove a member in the Room tab. A removed member can manually join again with the role set under **New people join as**.

The host listens on the selected address only. Supported LAN ranges are `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16` and `169.254.0.0/16`. If joining fails, check the selected interface and port, whether the network allows devices to communicate, and the host's private-network firewall settings. No port forwarding is needed.

### Watch or listen on one computer

Open two copies of playroom. Unfold **Host on LAN or this computer**, leave it set to **This computer only** and select **Create local room**. In the second copy, enter the local code under **Join a room**, or `127.0.0.1:48392` under **Join by IP address** (plus the password if required), and join. Loopback messages are unencrypted. Use a room-specific password on a trusted computer.

Rooms support up to 16 clients and 250 queue entries. Chat is live only. When a connection drops, the client retries for up to 25 seconds using a one-use, in-memory return ticket. On LAN it also checks the same host certificate. Leaving as host closes the room. A new room at the same address needs a fresh join.

### Watch or listen over the internet

1. By default playroom uses `https://playroom.gs0.workers.dev`. To use your own [HTTPS Worker deployment](Signaling/README.md#deployment) or the [local Worker](Signaling/README.md#local-development), save the same address under **Settings → Signaling server** on both copies of playroom. Older profiles with a blank address pick up the default. Clearing the address and selecting **Save** disables online invites across restarts.
2. The host sets a room-specific password if desired and selects **Create room**. The room opens with a temporary invite code. Select **Copy code** and share it privately. If the signaling server cannot be reached, the room stays open and **Create invite code** tries again. A LAN room can also get a code with **Create invite code**.
3. The guest enters the invite code and optional password under **Join a room** and selects **Join room**. playroom checks for a local room first and then connects online. The room status shows **WebRTC** after admission.
4. **Stop** retires the invite. Existing connections keep working. New joins and automatic reconnects require an active code, which expires after four hours. Leaving as host closes the whole room.

Direct connections reveal network addresses to the other peer and the signaling service during setup. Use a trusted service and share codes only with people you trust. The app exchanges the room password, names, chat, queue, clock samples and original media over WebRTC after setup. It sends none of those to the Worker.

With a non-loopback signaling address, both peers use [Cloudflare STUN](https://developers.cloudflare.com/realtime/turn/) on UDP port 3478 to discover possible direct routes. No TURN relay is included. Some NATs or networks that block UDP prevent direct connections. If setup times out, check that the host still has an active code and try a network that permits peer connections. A LAN address remains available for members on the same network.

### Playback timing

The host schedules playback **350 ms ahead** so each player can prepare its source. Pause takes effect immediately. Seeking while paused keeps the room silent. A newer playback command or leaving the room cancels a pending start. Solo playback starts immediately.

Clients estimate the host's monotonic clock when joining and refresh the estimate during playback. Someone joining mid-playback or seeking into an uncached region requests the file header and an estimated target chunk. LibVLC handles exact byte ranges. If buffering runs past the scheduled start, playback begins at the updated host position.

Each player compares its reported position with the room timeline. Differences below 250 ms are ignored. Differences from 250 to 750 ms are corrected on the next playback command. Larger differences trigger a local seek, with a two-second cooldown to avoid repeated corrections. Any member can right-click a queued item and select **Sync now** to start caching an uncached remote item immediately and, on the current item, realign locally regardless of drift thresholds without affecting other members. Select **Sync details** from the queue menu, the info button at the right of the player bar or the one above maximized and fullscreen video (press `Esc` to close). Its status dot is green when playback is healthy, orange when something needs attention and red when playback is stalled or requests time out. Charts cover the last two minutes, including the time before the panel was opened: download speed against what the file needs, buffered time ahead, upload speed, drift and round trip, with stalls shaded. Point at a chart to compare the same moment in all of them. The rows below let you watch live playback drift, host clock RTT/offset, download speed, pending fetches, latency, errors and needed bitrate, or click **Copy details** to copy plain text without file paths, room codes, passwords, IP addresses or member names. Hardware output latency and network conditions can still affect what people see and hear.

### Streaming and cache

- The host relays uploads to other members. Keep the original file available while sharing it. If an uploader leaves, the host keeps completed uploads in the room and removes incomplete ones.
- Each receiving instance caches up to **512 MiB** in a private temporary file under `%LOCALAPPDATA%\playroom\cache` on Windows or `$XDG_CACHE_HOME/playroom/cache` (default `~/.cache/playroom/cache`) on Linux. Leaving the room or clearing the queue releases the cache. Your media library stays unchanged.
- Playback takes priority over background work. The app pipelines chunk prefetching while keeping outbound slots reserved for playback and relay reads, warms the start of the next item, caches the current item, and then finishes caching the next item in the background. Files larger than 256 MiB use a 64 MiB moving read-ahead window (including while paused) and protect active header and read-ahead chunks from eviction. Older chunks can be downloaded again after eviction.
- When **Pause on buffer** is turned on in the Room tab, anyone whose video stalls reports it to the host, which pauses video for everyone, shows who is buffering, and automatically resumes once everyone has buffered ahead of the playhead (or reached the end of the file). Manual pause is never undone by auto-resume, and manual play/resume overrides waiting.
- **Settings → Clear idle cache** drops cached items except the current item and complete uploads the host is keeping for a departed uploader. The cache file can shrink when its trailing blocks are free.

### Run the integration test

Close any existing localhost room first so the default port is available.

```sh
dotnet run --project Tests/playroom.Integration.csproj
```

The test starts two headless Avalonia windows in separate processes using LibVLC, generated WAV files and isolated settings. It checks admission, role changes, chat, queue editing, playback timing, seeking, automatic advance, reconnect after a forced drop, member removal and shutdown. It also stalls a chunk during playback, checks exact HTTP response bytes and cache eviction, and routes an upload through the host to a third listener. Sync checks cover different clock offsets, delayed replies, cancelled starts and buffering past a deadline. The test moves a running LibVLC client four seconds behind and ahead, then checks that it returns to within 250 ms of the timeline.

To exercise LAN hosting, run the following on a trusted network. This adds a temporary password-protected room on a private IPv4 interface and checks encrypted LAN joining, playback in another process, permissions and recovery on the same machine.

```sh
dotnet run --project Tests/playroom.Integration.csproj -- --lan
```

For WebRTC, run [the desktop integration test](Signaling/README.md#checks) from `Signaling/`. It uses a temporary local Worker, real WebRTC channels and two LibVLC processes. It exercises mixed TCP and WebRTC membership, fragmented queues, upload relay, drift correction, role recovery and code retirement. It requires no public Worker or external STUN service.

For an optional live test with the link tools installed, run `dotnet run --project Tests/playroom.Integration.csproj -- --links "<public-video-url>"`. This contacts the provider and checks two players, pause, resize, seek, resume and cleanup. To inspect the desktop layouts without external downloads, run `dotnet run --project Tests/playroom.Integration.csproj -- --preview "<output-directory>"`. Append a local video path to include playback screenshots.

### Check the files before packaging

With PowerShell 7.4 or newer and the .NET 10 SDK, run the following from the project root.

```sh
pwsh -File Tests/Test-Publish.ps1
```

This creates fresh self-contained Release folders for Windows and Linux x64 under the printed temporary path. It checks the file list against the dependency manifest, verifies Windows VLC files against the restored package, checks the native binaries' architecture and rejects local build paths in the app assembly. It leaves the folders for inspection. It does not create installers, sign files, upload anything or change Git.

On each target OS, close any room on port 48392 and run its own playback check.

```sh
pwsh -File Tests/Test-Publish.ps1 -RuntimeIdentifier win-x64 -SmokeTest
pwsh -File Tests/Test-Publish.ps1 -RuntimeIdentifier linux-x64 -SmokeTest
```

This runs the headless test harness on a separate copy of the checked files. It renders the UI, starts the native WebRTC library without signaling, and exercises two-process playback, cache and reconnect behavior. Append `-SampleVideo "<local-file>"` to exercise video. Cross-building on Windows cannot verify Linux audio output, graphics, library loading or executable permissions. Check a real desktop, speakers and a second device on each target before release.

### Packages

The [Package workflow](.github/workflows/package.yml) builds an AppImage with VLC included (glibc 2.39 or newer, x64) and a portable Windows x64 zip with the Visual C++ runtime included. Start it manually to get both as downloads, or push a `v*` tag to publish them as a GitHub pre-release. Add `.github/release-notes/<tag>.md` before tagging to use it as the release notes, otherwise the release is described as a test build. `Packaging/build-appimage.sh` builds the AppImage on Ubuntu 24.04.

### Settings location

playroom saves to `settings.json` in the user's local data directory. On Linux, an absolute `XDG_DATA_HOME` overrides the default location. Each save replaces the file after the new copy is complete. If saving fails, Settings warns that changes only apply to this session.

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
  LinkDiscovery.cs           Spotify song lookup and YouTube search results
  MusicSearch.cs             Album versions from the YouTube Music search
  VideoFrames.cs             LibVLC frame delivery to the desktop video surface
  NullMediaPlayer.cs         No-op player for the Avalonia designer and tests
ViewModels/                  MVVM view models (CommunityToolkit.Mvvm)
  MainWindowViewModel.cs     Screens, forms, queue actions, chat, settings, status bar
  MainWindowViewModel.Room.cs Session lifecycle and room updates
  MainWindowViewModel.Signaling.cs  Signaling settings, code controls and waiting status
  MainWindowViewModel.Studio.cs     Invites, links, album art and cache controls
  MainWindowViewModel.Discovery.cs  YouTube search and result selection
  StudioPreset.cs            Local theme palettes and accent controls
  RoomViewModel.cs           Room info and members
  QueueTrackViewModel.cs     One queued track and its metadata/source
  PlayerViewModel.cs         Playback state and controls over the queue
Views/MainWindow.axaml       The whole UI
Signaling/                   Cloudflare Worker, Durable Object, tests and deployment instructions
project_plan.md              Full architecture and roadmap
```

**Stack:** Avalonia 12, [Semi.Avalonia](https://github.com/irihitech/Semi.Avalonia) theme, CommunityToolkit.Mvvm, LibVLCSharp, TagLibSharp, compiled bindings by default.

## Architecture

The host never re-encodes or streams live video or audio. Instead:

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
| Member | Can add media                                |
| Guest  | Watches and listens only                     |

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
9. ✅ Drag and drop, local covers, cache controls, themes and synchronized video links
10. Packaging: Windows installer, Linux Flatpak/AppImage

Direct media URLs and peer-to-peer chunk sharing remain future work.

## Third-party notices

See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for attributions and licenses for Doki Theme and the open-source libraries used by playroom.
