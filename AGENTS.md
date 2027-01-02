# AGENTS.md

playroom is an Avalonia desktop app (.NET 10) for watching and listening to media together in sync, in private rooms. The same app runs as either the host or a client. For what it does, see [README.md](README.md) and [docs/guide.md](docs/guide.md). For building, testing and the project layout, see [docs/development.md](docs/development.md). For architecture and roadmap questions, see [project_plan.md](project_plan.md). Read the plan only when a task needs it.

## Current state

- **Phases 1–9 are implemented**, including local playback, same-machine rooms, progressive streaming, LAN rooms, playback sync, signaling, WebRTC transport and Phase 9 desktop features.
  - Real local audio playback runs through `Services/IMediaPlayer.cs` (`Services/LibVlcMediaPlayer.cs` at runtime, `Services/NullMediaPlayer.cs` for the Avalonia designer), backed by `Models/MediaSource.cs` and `Services/AudioMetadataReader.cs`.
  - `HostedRoom` owns membership, permissions, the queue and playback. `RoomSession` handles admission and dispatches updates over `IRoomTransport` on the UI synchronization context.
  - `TcpRoomTransport` uses loopback by default or TLS on one selected private IPv4 address. Keep solo playback independent of rooms.
  - `RoomClock` estimates host time. `PlaybackSync` schedules queue items using the host's monotonic timestamps. The player corrects drift locally and cancels pending starts when commands change.
  - `Signaling/worker.mjs` and `SignalingClient` handle temporary internet codes and WebRTC setup. `WebRtcSetup` negotiates one peer connection per guest. `WebRtcRoomTransport` carries the same room protocol as TCP, with a separate channel for chunk replies. Keep passwords, chat, queue, audio and playback traffic off the signaling connection.
  - `RoomMedia` keeps original paths local. `MediaPeer` transfers chunks by file ID through the host. `LocalMediaProxy` serves HTTP ranges from the per-session `ChunkCache` and fetches missing data on demand.
  - Phase 9 also adds video playback, public single-item links, YouTube search (Spotify song links only supply the search text), and appearance customization in the classic desktop layout (one Theme picker: System/Light/Black/Gray/Doki, where Black is the default and Doki Theme palettes bring their own accent; one Accent row of System, the three logo colors and a custom color picker; one Background choice of None, opt-in cached Doki artwork or a local image; one Title bar choice of playroom or System). Only the local uploader invokes `LinkImport`. The room receives an ordinary media offer. Keep appearance preferences local.
- **Stay inside the current phase's scope.** The Phase 9 expansion brings video playback and yt-dlp links forward from the original plan. Other deferred items in `project_plan.md` remain out of scope.

## Commands

```sh
dotnet build        # must finish with 0 warnings and 0 errors
dotnet run
```

Run `dotnet run --project Tests/playroom.Integration.csproj` with port 48392 available for the two-process headless LibVLC integration test.
Append `-- --lan` on a trusted network to include a temporary LAN room and a second process connecting via the machine's own private IPv4 address.

For packaging checks, use PowerShell 7.4+ to run `pwsh -File Tests/Test-Publish.ps1`. Add `-SmokeTest` to exercise the local x64 target. See [docs/development.md](docs/development.md#check-the-files-before-packaging) for build variants.

For signaling or WebRTC changes, see [Signaling/README.md](Signaling/README.md). From `Signaling/`, run `pnpm install --frozen-lockfile --ignore-scripts`, `pnpm test`, `pnpm run test:desktop` and `pnpm run check`. These checks use a local runtime, direct WebRTC connections and a deployment dry run.

## Conventions

- **MVVM with CommunityToolkit.Mvvm.**
  - View models derive from `ViewModelBase` (`ObservableObject`).
  - Properties are written by hand with `SetProperty(ref _field, value)`. Don't use `[ObservableProperty]` source generators.
  - Commands use `RelayCommand`.
- **Compiled bindings are on by default.** Give every view and `DataTemplate` an `x:DataType`.
- **Styling uses the Semi.Avalonia theme.** Use its tokens (`{DynamicResource SemiColor...}`) instead of hard-coded colors or custom brushes, so light and dark mode both work.
- **Room permissions live in `Models/RoomRole.cs`** as extension methods, e.g. `CanControlPlayback()`, `CanAddMedia()`, `CanEditQueue()`. Check roles through those methods, not inline comparisons.
- **Comments:**
  - Use `/// <summary>` on types.
  - Use short lowercase `//` comments on members and non-obvious logic.
- **File-scoped namespaces**, under `playroom.*`.
- **Commits follow Conventional Commits**, e.g. `feat(ui): ...`, `fix(ui): ...`, `chore: ...`. Add a body that explains what changed and why.
