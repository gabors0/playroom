# Developing playroom

See [project_plan.md](../project_plan.md) for the full architecture and roadmap.

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- For internet rooms, use an x64 build on Windows or Linux. [DataChannelDotnet](https://www.nuget.org/packages/DataChannelDotnet/1.3.1) supplies the native WebRTC library. The bundled Linux binary references glibc 2.38, libstdc++ with `GLIBCXX_3.4.32` and OpenSSL 3. Older distributions may need newer runtimes to use WebRTC.
- Windows internet rooms also need the [Microsoft Visual C++ v14 Redistributable for x64](https://learn.microsoft.com/en-us/cpp/windows/latest-supported-vc-redist?view=msvc-170). The self-contained .NET build includes OpenSSL but depends on the system for the Visual C++ runtime.
- On **Linux**, install VLC 3 with `libvlc.so.5`, `libvlccore.so.9`, codecs and audio output plugins from your distribution. The self-contained Linux build still needs these system libraries. On **Windows**, `VideoLAN.LibVLC.Windows` supplies the native player automatically.

## Build and run

```sh
dotnet run
```

For a release build:

```sh
dotnet build -c Release
```

Debug builds include Avalonia's developer tools (press `F12` in the running app).

## Run the integration test

Close any existing localhost room first so the default port is available.

```sh
dotnet run --project Tests/playroom.Integration.csproj
```

The test starts two headless Avalonia windows in separate processes using LibVLC, generated WAV files and isolated settings. It checks admission, role changes, chat, queue editing, playback timing, seeking, automatic advance, reconnect after a forced drop, member removal and shutdown. It also stalls a chunk during playback, checks exact HTTP response bytes and cache eviction, and routes an upload through the host to a third listener. Sync checks cover different clock offsets, delayed replies, cancelled starts and buffering past a deadline. The test moves a running LibVLC client four seconds behind and ahead, then checks that it returns to within 250 ms of the timeline.

To exercise LAN hosting, run the following on a trusted network. This adds a temporary password-protected room on a private IPv4 interface and checks encrypted LAN joining, playback in another process, permissions and recovery on the same machine.

```sh
dotnet run --project Tests/playroom.Integration.csproj -- --lan
```

For WebRTC, run [the desktop integration test](../Signaling/README.md#checks) from `Signaling/`. It uses a temporary local Worker, real WebRTC channels and two LibVLC processes. It exercises mixed TCP and WebRTC membership, fragmented queues, upload relay, drift correction, role recovery and code retirement. It requires no public Worker or external STUN service.

For an optional live test with the link tools installed, run `dotnet run --project Tests/playroom.Integration.csproj -- --links "<public-video-url>"`. This contacts the provider and checks two players, pause, resize, seek, resume and cleanup. To inspect the desktop layouts without external downloads, run `dotnet run --project Tests/playroom.Integration.csproj -- --preview "<output-directory>"`. Append a local video path to include playback screenshots.

## Check the files before packaging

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

## Title bar

playroom draws its own title bar on Windows and Linux, with the system's button shapes. Linux support relies on `X11PlatformOptions.EnableDrawnDecorations`, which Avalonia still marks as experimental, so recheck moving, resizing and maximizing after an Avalonia update. The headless tests show the bar through `MainWindow.DrawsTitleBar`. To run only these checks, append `-- --title-bar` to the integration test command.

On Linux, check the native window menu on a desktop that supports `_GTK_SHOW_WINDOW_MENU`, such as KDE Plasma. Right-click the title bar in both normal and maximized windows. The menu should open at the pointer and reflect the current window state. This check needs a window manager.

## Packages

The [Package workflow](../.github/workflows/package.yml) builds an AppImage with VLC included (glibc 2.39 or newer, x64) and, for Windows x64, an installer and a portable zip with the Visual C++ runtime included. Start it manually to get all three as downloads, or push a `v*` tag to publish them as a GitHub pre-release. Add `.github/release-notes/<tag>.md` before tagging to use it as the release notes, otherwise the release is described as a test build. The tag has to match `<Version>` in `playroom.csproj` (`v0.8` or `v0.8.0` for `0.8.0`), since the app compares the two to find updates. `Packaging/build-appimage.sh` builds the AppImage on Ubuntu 24.04.

`Packaging/playroom.iss` builds the installer with [Inno Setup 6](https://jrsoftware.org/isinfo.php) from a published `win-x64` folder that includes the Visual C++ runtime. It installs for the current user without an admin prompt, or for everyone if chosen. A newer installer updates the existing copy in place and closes the app if it is running. Settings and caches in `%LOCALAPPDATA%\playroom` are kept, also after uninstalling. Never change its `AppId`, because updates use it to find the installed copy. The installer is not signed, so Windows SmartScreen may warn about it.

To check an installer on Windows, run the following. It installs, updates a running copy and uninstalls silently, and refuses to start if playroom is already installed.

```powershell
pwsh -File Tests/Test-Installer.ps1 playroom-win-x64-setup.exe
```

Installed copies update themselves from these releases. They look for `playroom-linux-x64.AppImage` and `playroom-win-x64-setup.exe`, so keep those names. On Windows the app runs the new installer with `/SILENT /relaunch=1`, which opens playroom again afterwards.

Another kind of install can update itself by implementing `IUpdateInstaller` and returning it from `UpdateInstallers.Detect()`. To run only the updater checks, append `-- --updates` to the integration test command.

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
  UpdateChecker.cs           Finds newer GitHub releases and their files
  IUpdateInstaller.cs        Self-update abstraction and install detection
  UpdateDownload.cs          Downloads and verifies one release file
  AppImageInstaller.cs       Replaces the running AppImage
  InnoInstaller.cs           Runs the next Windows installer
  LinuxDesktopSettings.cs    Reads the desktop's button layout and icon theme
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
  MainWindowViewModel.Updates.cs    Update badge, downloads and the restart prompt
  StudioPreset.cs            Theme and accent controls
  RoomViewModel.cs           Room info and members
  QueueTrackViewModel.cs     One queued track and its metadata/source
  PlayerViewModel.cs         Playback state and controls over the queue
Views/
  MainWindow.axaml           The whole UI below the title bar
  TitleBar.axaml             App icon, window title and window buttons
  MainWindow.TitleBar.cs     Switches between playroom's title bar and the system's
  SystemWindowButtons.cs     Finds the system's button shapes and their layout
  SvgGlyph.cs                Reads single-color SVG icons that can be tinted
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
- **Internet setup** uses a Cloudflare Worker and one temporary Durable Object per code. It routes WebRTC offers, answers and ICE candidates between a host and individual joiners. See the [service protocol and tests](../Signaling/README.md).
