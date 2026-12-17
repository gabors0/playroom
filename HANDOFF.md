# Handoff: 0.3 work in progress

Temporary notes. Delete this file before merging to main.

## Branches

| Branch | Contents | Room protocol |
| --- | --- | --- |
| `feat/0.3` | Everything below except auto-pause, conflicts already resolved. **Continue here.** | 9 (joins 0.2 hosts) |
| `gabors0/feat/buffering` | Loading fix, buffering spinner, two-part seek bar, auto-pause | 10 |
| `gabors0/feat/sync-tools` | "Sync now", sync details | 9 |
| `gabors0/feat/ui-polish` | Doki order, custom background surfaces, role descriptions, maximize video in window (T) | 9 |

Every branch built with 0 warnings and passed the integration suite when it was finished. `feat/buffering` has not been tested together with the other two.

## Merge plan

Only `feat/0.3` should be merged into `main`, after the to-dos below.

- `feat/ui-polish` and `feat/sync-tools` are already fully included here as cherry-picked copies. Do not merge them as well: that would repeat the same changes and bring back conflicts that are already resolved. They are only kept as a backup or for releasing one separately.
- `feat/buffering` should not be merged directly either. Bring over only its auto-pause commits (to-do 2).
- The three feature branches can be deleted once auto-pause is here and this branch is merged.

## Status

- The original stutter: large files loaded one 128 KiB chunk at a time, only 12 chunks (1.5 MiB) ahead. Now up to 4 at once, 64 MiB ahead.
- Tested as a guest on a real 0.2 host over WebRTC with a 6.26 GiB video needing 9.55 Mbps: joined, stayed connected, 2 stalls totalling 1.4 s, 0 failed requests. The report appears to cover only a few minutes of playback.
- The request limit on the test branch is 6 total and 4 background (`MediaPeer`), because 0.2 hosts disconnect a peer above 8 open requests. `feat/buffering` allows 8.

## Song search

The search window has a Songs / Videos choice to the search window. Songs uses the public YouTube Music search (`Services/MusicSearch.cs`), because regular YouTube often puts old, worse sounding uploads first. Checked live: search, switching category, a Spotify link and adding a song. This is an undocumented service, so if song search suddenly finds nothing, check the request and `MusicSearch.Parse` first. The fallback for Spotify links has not been tested against a real outage.

## Sync details panel

- Status banner: `SyncDiagnostics.EvaluateHint` returns the message and a level, and the level picks the color and label.
- Charts: `SyncDetailsViewModel` records one sample a second for the whole time in a room, also while the panel is closed. `Views/HistoryChart.cs` draws them.
- Upload speed counts chunks sent to all members for all files (`RoomMedia.RecordUpload`).
- The buffered ahead chart, and any status based on a low buffer, can be wrong until to-do 1 is fixed.
- To see every state without a second machine: `dotnet run --project Tests/Playroom.Integration.csproj -- --preview <folder> [video of at least 60 s]` and open the `sync-*.png` files. The history in them is made up.

## To do

### 1. Wrong playhead position in the file (do this first)

The test report showed `Buffered ahead: 0.0 s (0 B)` while the video played in sync with no pending fetches. Likely cause, from reading the code and not yet reproduced: `RoomMedia.ChunkForPosition` maps time to bytes linearly, which is wrong for variable bitrate video, so the code looks at a part of the file that is not cached.

It affects:
- the sync details value and the buffered part of the seek bar (`GetBufferedEndSeconds`)
- drift correction, which is skipped when `HasBufferedAhead` is false, so a guest may stay out of sync after a stall
- auto-pause on `feat/buffering`: who counts as buffering, and when they have recovered
- `SetCursor` / `SetPositionHint`, which may move the read-ahead window away from the real read position

Suggested fix: use the chunk the player last requested through `LocalMediaProxy` (`ReadForPlayerAsync` already stores it in `Entry.Cursor`) as the anchor during playback, and the linear estimate only before the player has read anything, such as right after a seek or while preparing. LibVLC reads slightly ahead of what is on screen and can also read a container index at the end of the file, so do not let one far-away read move the anchor permanently. Add a check with a file whose bitrate varies strongly.

Also check why the last stall was reported at position `0:00.0` when playback was far into the video.

### 2. Add auto-pause

Bring these from `feat/buffering`: `a9652cf`, `845b32c`, `06240b0`, and the relevant parts of `edf2d3d` (README). This raises `RoomSession.Protocol` to 10, so 0.2 clients and hosts can no longer join. Stall detection in `PlayerViewModel` was extended on the test branch, so merge that part carefully. The request limits can be reviewed again at that point.

### 3. Check on a real display

- Custom backgrounds in Light, Dark and Black AMOLED. Artwork is now at most about 38% visible even with the slider at 100%, to keep text readable (`ThemeResourceApplier.ApplyPlayroomSurfaces`). Decide whether that is too faint.
- Maximize in window (T), fullscreen (F) and Esc, including resizing and moving the window.
- Spinner, buffered seek bar, sync details panel and, later, the "Pause on buffer" toggle.

## Commands

```sh
dotnet build        # 0 warnings, 0 errors
dotnet run
dotnet run --project Tests/Playroom.Integration.csproj   # needs port 48392 free
```
