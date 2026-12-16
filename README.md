# playroom

A cross-platform desktop app for listening to music together in private rooms, in sync. Built with [Avalonia UI](https://avaloniaui.net/) on .NET 10, developed on Linux and Windows.

There is one app. Creating a room makes your instance the **host**. Joining a room makes it a **client**. Host and client are runtime roles, not separate programs.

> **Phase 3 · Localhost rooms.** Two copies on one computer can share a queue, chat and play local files together. File transfer, LAN rooms and internet joining are [planned](#roadmap).

## Features (current)

- **Create a room** with a readable join code, a loopback address and an optional password.
- **Join a room** on this computer by code, `localhost` or `127.0.0.1` with an optional port. The default is `48392`.
- **Queue & metadata**: pick local audio files (`Add files` or `Ctrl+O`), read title/artist/album/duration tags via TagLibSharp (falling back to filename), and remove or clear tracks.
- **Local audio playback**: play, pause, seek, previous/next, live position and duration, volume and mute powered by LibVLCSharp. Only **Owner** and **Admin** roles can control playback or edit the queue; **Member** can also add tracks.
- **Room view** shows connected members and live chat. The owner can change a member's role. New and returning members start as Guests.
- **Local mode** keeps solo playback available without opening a network connection.
- **Settings**: display name and theme (System / Light / Dark), saved to a JSON file, plus a keyboard shortcut reference.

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

### Try a room

1. Launch playroom twice on the same computer. Turn off **Local mode** in Settings if the Room tab is hidden.
2. In the first window, select **Create room** and add a local audio file with **Ctrl+O**.
3. In the second window, enter the password if one was set. Paste the code and select **Join with code**, or enter `127.0.0.1:48392` and select **Join by address**.
4. Start playback in the first window. Both copies follow the same track and position. Mute one to avoid hearing the track twice. The owner's member list lets you grant **Admin** or **Member** permissions.
5. Leaving as the host closes the room. A client can leave and join again while the host stays connected.

The prototype uses one host on TCP port 48392 with up to 16 clients and 250 queue entries. Codes identify the local room. Joining by address also works, so set a room password if you want to restrict access. Use a disposable password on a trusted machine. Loopback messages are unencrypted and include full local track paths. Both copies must have access to the selected files. Chat is live only.

### Run the integration test

Close any existing localhost room first so the default port is available.

```sh
dotnet run --project Tests/Playroom.Integration.csproj
```

The test starts two headless Avalonia windows in separate processes using LibVLC, a silent WAV file and isolated settings. It checks admission, role changes, chat, queue editing, playback timing, seeking, automatic advance, rejoining and shutdown.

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
  LocalhostTransport.cs      Loopback TCP implementation of IRoomTransport
  IMediaPlayer.cs            Playback engine abstraction
  JsonSettingsService.cs     Loads and saves local settings
  LibVlcMediaPlayer.cs       Cross-platform LibVLCSharp audio playback engine
  NullMediaPlayer.cs         No-op player for the Avalonia designer and tests
ViewModels/                  MVVM view models (CommunityToolkit.Mvvm)
  MainWindowViewModel.cs     Screens, forms, queue actions, chat, settings, status bar
  MainWindowViewModel.Room.cs Session lifecycle and room updates
  RoomViewModel.cs           Room info and members
  QueueTrackViewModel.cs     One queued track and its metadata/source
  PlayerViewModel.cs         Playback state and controls over the queue
Views/MainWindow.axaml       The whole UI
project_plan.md              Full architecture and roadmap
```

**Stack:** Avalonia 12, [Semi.Avalonia](https://github.com/irihitech/Semi.Avalonia) theme, CommunityToolkit.Mvvm, LibVLCSharp, TagLibSharp, compiled bindings by default.

## Architecture

The host never re-encodes or streams live audio. Instead:

- The **host owns room state**: the queue, the members and their permissions. It sends timestamped sync commands such as "play item X at position Y, starting at host time T".
- **Each client plays the original media locally** with LibVLCSharp.
- **Playback uses the machine's monotonic clock** for mid-track joins and position updates. The host alone advances the queue when playback ends. Volume and mute are independent.
- **Progressive streaming is planned for Phase 4.** A localhost HTTP Range proxy will serve cached audio chunks to the player.
- **Transport is abstracted** through `IRoomTransport`. The current implementation uses loopback TCP. LAN and WebRTC are planned.
- **Internet joining** will go through a small signaling service (Cloudflare Worker + Durable Object) that only exchanges room codes and WebRTC setup. It stores no music, accounts or history.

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
4. Progressive chunked streaming and cache
5. LAN rooms with permissions and reconnect handling
6. Host-authoritative playback sync
7. Cloudflare signaling service for room codes
8. WebRTC transport
9. UX polish: invite links, drag and drop, connection status, album art
10. Packaging: Windows installer, Linux Flatpak/AppImage

After the MVP: direct media URLs, `yt-dlp` links, video playback, and peer-to-peer chunk sharing.
