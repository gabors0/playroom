# playroom

A cross-platform desktop app for listening to music together in private rooms, in sync. Built with [Avalonia UI](https://avaloniaui.net/) on .NET 10, developed on Linux and Windows.

There is one app. Creating a room makes your instance the **host**. Joining a room makes it a **client**. Host and client are runtime roles, not separate programs.

> **Phase 8 · WebRTC rooms.** Listen together on one computer, on a private IPv4 network, or over a direct WebRTC connection. Internet rooms need a trusted [signaling service](Signaling/README.md) for introductions. No public service address is bundled.

## Features (current)

- **Create a room** on this computer (the default) or select a specific LAN address and port. Passwords are optional.
- **Join a room** by private IPv4 address, `localhost` or `127.0.0.1` with an optional port. The default is `48392`. A short code also works on the same computer.
- **Internet rooms** use temporary codes. WebRTC and local or LAN guests can listen, chat and share the same queue together.
- **Queue & metadata** — pick local audio files (`Add files` or `Ctrl+O`), read title/artist/album/duration tags via TagLibSharp (falling back to filename), and move, remove or clear tracks.
- **Local audio playback**: play, pause, seek, previous/next, live position and duration, volume and mute powered by LibVLCSharp. Only **Owner** and **Admin** roles can control playback or edit the queue; **Member** can also add tracks.
- **Room view** shows connected members and live chat. The owner can change roles or remove members. New and manual joins start as Guests.
- **Automatic reconnect** restores the latest queue, playback position and previous role after a short interruption. Leave the room to stop retrying.
- **Synchronized playback** schedules starts and seeks on the host's clock. Late listeners catch up after buffering. Large timing differences trigger a local correction.
- **Progressive playback** starts while the rest of the track downloads. Seek to request a different part of a file. A thin line under a remote track shows progress until it finishes caching. Hover over the status icon for details.
- **Local mode** keeps solo playback available without opening a network connection.
- **Settings** save the display name, theme, local mode and optional signaling service address in a JSON file.

## Getting started

### Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- For internet rooms, use an x64 build on Windows or Linux. [DataChannelDotnet](https://www.nuget.org/packages/DataChannelDotnet/1.3.1) supplies the native WebRTC library. The bundled Linux binary references glibc 2.38, libstdc++ with `GLIBCXX_3.4.32` and OpenSSL 3. Older distributions may need newer runtimes to use WebRTC.
- **Linux**: system `libvlc` installed (e.g., `vlc` or `libvlc` from your distro's package manager). On **Windows**, LibVLC native libraries are bundled automatically via `VideoLAN.LibVLC.Windows`.

### Build and run

```sh
dotnet run
```

For a release build:

```sh
dotnet build -c Release
```

Debug builds include Avalonia's developer tools (press `F12` in the running app).

### Listen on two computers

1. Use the same Phase 8 build on both computers, connected to a trusted LAN. Turn off **Local mode** in Settings if the Room tab is hidden.
2. On the host, choose your private IPv4 address under **Host on**. Use **Refresh** after changing networks. Keep port `48392` or choose a free TCP port. Set a room password to restrict access and select **Create room**.
3. Share the displayed address, for example `192.168.1.24:48392`. On the second computer, enter the address and password, then select **Join by address**. LAN connections are encrypted with TLS and pin the host's certificate for automatic reconnection.
4. Add an audio file with **Ctrl+O** and start playback. Right-click a track to move it up or down. The owner can assign roles or remove a member in the Room tab. A removed member can manually join again as a Guest.

The host listens on the selected address only. Supported LAN ranges are `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16` and `169.254.0.0/16`. If joining fails, check the selected interface and port, whether the network allows devices to communicate, and the host's private-network firewall settings. No port forwarding is needed.

### Listen on one computer

Open two copies of playroom. Leave **Host on** set to **This computer only** and create a room. In the second copy, enter the password if required, then use the short code and **Join on this computer** or join by address at `127.0.0.1:48392`. Loopback messages are unencrypted. Use a room-specific password on a trusted computer.

Rooms support up to 16 clients and 250 queue entries. Chat is live only. When a connection drops, the client retries for up to 25 seconds using a one-use, in-memory return ticket. On LAN it also checks the same host certificate. Leaving as host closes the room. A new room at the same address needs a fresh join.

### Listen over the internet

1. Use a trusted [HTTPS Worker deployment](Signaling/README.md#deployment) or the [local Worker](Signaling/README.md#local-development) for a same-computer test. Under **Settings → Internet codes**, save the same service address on both copies of playroom. Clearing it disables new internet invites.
2. The host can leave **Host on** set to **This computer only**. Set a room-specific password if desired, create the room, then select **Create internet code**. Share this temporary code privately. Local room codes have a separate purpose.
3. The guest enters the password at the top of the join form if required, enters the code under **Join over the internet**, then selects **Join**. The room status shows **WebRTC** after admission. The host can assign roles, add tracks and start playback as usual.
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

### Settings location

Settings are stored in `settings.json` under the local application data folder:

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
  LibVlcMediaPlayer.cs       Cross-platform LibVLCSharp audio playback engine
  NullMediaPlayer.cs         No-op player for the Avalonia designer and tests
ViewModels/                  MVVM view models (CommunityToolkit.Mvvm)
  MainWindowViewModel.cs     Screens, forms, queue actions, chat, settings, status bar
  MainWindowViewModel.Room.cs Session lifecycle and room updates
  MainWindowViewModel.Signaling.cs  Signaling settings, code controls and waiting status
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
9. UX polish: invite links, drag and drop, connection status, album art
10. Packaging: Windows installer, Linux Flatpak/AppImage

After the MVP: direct media URLs, `yt-dlp` links, video playback, and peer-to-peer chunk sharing.
