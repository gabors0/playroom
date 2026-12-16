# playroom

A cross-platform desktop app for listening to music together in private rooms, in sync. Built with [Avalonia UI](https://avaloniaui.net/) on .NET 10, developed on Linux and Windows.

There is one app. Creating a room makes your instance the **host**. Joining a room makes it a **client**. Host and client are runtime roles, not separate programs.

> **Phase 7 · Internet room codes.** Listen together on one computer or a private IPv4 network. An optional [Cloudflare signaling service](Signaling/README.md) connects hosts and listeners for setup. Internet playback and chat need the WebRTC transport planned for Phase 8.

## Features (current)

- **Create a room** on this computer (the default) or select a specific LAN address and port. Passwords are optional.
- **Join a room** by private IPv4 address, `localhost` or `127.0.0.1` with an optional port. The default is `48392`. A short code also works on the same computer.
- **Internet setup** lets an owner create a temporary code and see how many people are waiting for a connection. Local and LAN rooms continue to work with signaling disabled.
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

1. Use the same Phase 7 build on both computers, connected to a trusted LAN. Turn off **Local mode** in Settings if the Room tab is hidden.
2. On the host, choose your private IPv4 address under **Host on**. Use **Refresh** after changing networks. Keep port `48392` or choose a free TCP port. Set a room password to restrict access and select **Create room**.
3. Share the displayed address, for example `192.168.1.24:48392`. On the second computer, enter the address and password, then select **Join by address**. LAN connections are encrypted with TLS and pin the host's certificate for automatic reconnection.
4. Add an audio file with **Ctrl+O** and start playback. Right-click a track to move it up or down. The owner can assign roles or remove a member in the Room tab. A removed member can manually join again as a Guest.

The host listens on the selected address only. Supported LAN ranges are `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16` and `169.254.0.0/16`. If joining fails, check the selected interface and port, whether the network allows devices to communicate, and the host's private-network firewall settings. No port forwarding is needed.

### Listen on one computer

Open two copies of playroom. Leave **Host on** set to **This computer only** and create a room. In the second copy, enter the password if required, then use the short code and **Join on this computer** or join by address at `127.0.0.1:48392`. Loopback messages are unencrypted. Use a room-specific password on a trusted computer.

Rooms support up to 16 clients and 250 queue entries. Chat is live only. When a connection drops, the client retries for up to 25 seconds using a one-use, in-memory return ticket. On LAN it also checks the same host certificate. Leaving as host closes the room. A new room at the same address needs a fresh join.

### Try internet codes

1. Start the [local Worker](Signaling/README.md#local-development) for a same-computer test, or use a trusted deployment. Under **Settings → Internet codes**, save the same service address on both copies of playroom. Leaving this setting blank disables internet codes.
2. Create a room and select **Create internet code**. Share that code privately. The local room code has a separate purpose.
3. In the other window, enter the new code under **Internet setup** and select **Connect**. The host sees a waiting count. The listener remains outside the room until a media transport is available.
4. Select **Stop** on the host to retire the code while keeping the local room open. Leaving the room also closes the code. Codes expire after four hours and a pending connection lasts up to two minutes.

The app sends setup messages to the service. It keeps passwords, member names, playback, playlists and audio on the existing room connection. Use a localhost or LAN room for listening until Phase 8.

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
- **Transport is abstracted** through `IRoomTransport`. LAN rooms use TLS with a new certificate for each room. Same-computer rooms use loopback TCP. WebRTC is planned.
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
8. WebRTC transport
9. UX polish: invite links, drag and drop, connection status, album art
10. Packaging: Windows installer, Linux Flatpak/AppImage

After the MVP: direct media URLs, `yt-dlp` links, video playback, and peer-to-peer chunk sharing.
