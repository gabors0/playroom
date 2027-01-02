# playroom

Watch videos and listen to music with friends, in sync, in a private room. A desktop app for Windows and Linux.

![The playroom window in a room with two people: the shared queue on the left, the room's members on the right and the player along the bottom](docs/screenshot.webp)

**[Download the latest version](https://github.com/gabors0/playroom/releases)**

- **Windows** (64-bit): run the installer, or extract the whole zip and run `playroom.exe` without installing.
- **Linux** (64-bit, glibc 2.39 or newer): make the AppImage executable, then run it.

The installed Windows app and the AppImage keep themselves up to date.

playroom is still a pre-release. The interface will keep changing until 1.0, so use the same version as your friends when you can.

## What it does

- **Plays in sync.** Play, pause and seek happen for everyone together, and people who join late catch up.
- **Plays your files.** Drop in video or audio. Friends can start watching while the rest still downloads to them.
- **Plays links.** Paste one from YouTube, SoundCloud, TikTok, Vimeo or many other sites, search YouTube from the queue, or sign in to your Jellyfin server.
- **Keeps rooms private.** People join with an invite code, and you can add a password. Rooms work online, on your local network or on one computer.
- **Has a chat**, and lets you decide who controls playback.
- **Works alone too.** Local mode plays your files without a room.
- **Comes in your colors.** Black, gray, light and Doki Theme palettes, with optional background images and a title bar that matches.

## Start a room

1. Select **Create room** and send the invite code to your friends.
2. They enter it under **Join a room**.
3. Add files or paste links into the queue, then press play.

New people join as Admin, so everyone shares the controls. For a public room, change **New people join as** to Guest in the Room tab.

| Role   | Can                                             |
| ------ | ----------------------------------------------- |
| Owner  | Do everything, including change roles           |
| Admin  | Control playback and edit the queue             |
| Member | Add to the queue                                |
| Guest  | Watch, listen and chat                          |

The [guide](docs/guide.md) covers local network rooms, supported links, sync and storage.

## Good to know

- Online rooms connect everyone directly to the host, so the host and each guest can see each other's network address. Some strict networks block these connections.
- A small [signaling server](Signaling/README.md) introduces people to each other. Media, chat and passwords never pass through it, and you can run your own.
- The host's computer passes files on to everyone else, so the room closes when the host leaves.
- Only share media you have permission to share.

## Build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download), and VLC 3 on Linux.

```sh
dotnet run
```

See [docs/development.md](docs/development.md) for requirements, tests, packaging and architecture, and [project_plan.md](project_plan.md) for the roadmap.

## License

playroom is licensed under the [GNU General Public License v3.0](LICENSE). It builds on other open-source projects, listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
