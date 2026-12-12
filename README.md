# playroom

A cross-platform desktop app for listening to music together in private rooms, in sync. Built with [Avalonia UI](https://avaloniaui.net/) on .NET 10, developed on Linux and Windows.

There is one app. Creating a room makes your instance the **host**. Joining a room makes it a **client**. Host and client are runtime roles, not separate programs.

> **Status: Phase 1 (app shell).** The UI is in place, but rooms, members, the queue and playback are all simulated locally by `FakeRoomService`. No audio plays yet and nothing goes over the network. See [Roadmap](#roadmap).

## Features (current)

- **Create a room**: you get a readable join code (e.g. `J7K2-MP9`) and your LAN address, each with a copy button. The password field is optional.
- **Join a room** by code or by local address (`host` or `host:port`, default port `48392`).
- **Room view**: member list with roles, a queue table (tracks still downloading are skipped), and local chat with system messages for room events.
- **Player controls**: play/pause, previous/next, a seek bar, seeking by a delta, volume and mute. Only **Owner** and **DJ** roles can control playback.
- **Settings**: display name and theme (System / Light / Dark), saved to a JSON file.

## Getting started

### Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download)

### Build and run

```sh
dotnet run
```

For a release build:

```sh
dotnet build -c Release
```

Debug builds include Avalonia's developer tools (press `F12` in the running app).

### Settings location

Settings are stored in `settings.json` under the local application data folder:

| OS      | Path                                      |
| ------- | ----------------------------------------- |
| Linux   | `~/.local/share/playroom/settings.json`   |
| Windows | `%LOCALAPPDATA%\playroom\settings.json`   |

## Project layout

```text
Program.cs, App.axaml(.cs)   App entry point and Avalonia setup
Models/                      AppSettings, RoomRole, RoomConnectionKind
Services/
  FakeRoomService.cs         Builds simulated rooms; join code and address parsing
  JsonSettingsService.cs     Loads and saves local settings
ViewModels/                  MVVM view models (CommunityToolkit.Mvvm)
  MainWindowViewModel.cs     Screens, forms, chat, settings, status bar
  RoomViewModel.cs           Room info and members
  QueueTrackViewModel.cs     One queued track
  PlayerViewModel.cs         Simulated playback over the queue
Views/MainWindow.axaml       The whole UI
project_plan.md              Full architecture and roadmap
```

**Stack:** Avalonia 12, [Semi.Avalonia](https://github.com/irihitech/Semi.Avalonia) theme, CommunityToolkit.Mvvm, compiled bindings by default.

## Architecture

The host never re-encodes or streams live audio. Instead:

- The **host owns room state**: the queue, the members and their permissions. It sends timestamped sync commands such as "play item X at position Y, starting at host time T".
- **Each client plays the original media locally** with LibVLCSharp.
- **Shared files stream progressively.** Clients request byte-range chunks from the host and serve them to the player through a localhost HTTP Range proxy, so playback starts after a small buffer while the rest caches in the background.
- **Transport is abstracted** (`IRoomTransport`: localhost, LAN, WebRTC), so room, file and sync logic stay the same across connection modes.
- **Internet joining** will go through a small signaling service (Cloudflare Worker + Durable Object) that only exchanges room codes and WebRTC setup. It stores no music, accounts or history.

### Roles

| Role     | Description                                  |
| -------- | -------------------------------------------- |
| Owner    | Created the room; full control               |
| DJ       | Controls playback and the queue              |
| Uploader | Can add tracks                               |
| Listener | Listens only                                 |

## Roadmap

Full details are in [`project_plan.md`](project_plan.md).

1. ✅ **App shell**: UI with fake room state
2. Local audio playback with LibVLCSharp
3. Two-instance localhost prototype (host + client on one machine)
4. Progressive chunked streaming and cache
5. LAN rooms with permissions and reconnect handling
6. Host-authoritative playback sync
7. Cloudflare signaling service for room codes
8. WebRTC transport
9. UX polish: invite links, drag and drop, connection status, album art
10. Packaging: Windows installer, Linux Flatpak/AppImage

After the MVP: direct media URLs, `yt-dlp` links, video playback, and peer-to-peer chunk sharing.
