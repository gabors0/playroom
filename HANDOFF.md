# Handoff: 0.3 work in progress

Temporary notes. Delete this file before merging to main.

## Branches

| Branch | Contents | Room protocol |
| --- | --- | --- |
| `feat/0.3` | Everything below including auto-pause and VBR playhead anchor fix. **Continue here.** | 10 |
| `gabors0/feat/buffering` | Loading fix, buffering spinner, two-part seek bar, auto-pause | 10 |
| `gabors0/feat/sync-tools` | "Sync now", sync details | 9 |
| `gabors0/feat/ui-polish` | Doki order, custom background surfaces, role descriptions, maximize video in window (T) | 9 |

Every branch built with 0 warnings and passed the integration suite when it was finished. `feat/0.3` now includes all three feature branches and passes the full integration suite together.

## Merge plan

Only `feat/0.3` should be merged into `main`, after the remaining real-display checks below (and deleting this file).

- `feat/ui-polish`, `feat/sync-tools` and `feat/buffering` are now all included here. Do not merge them as well: that would repeat the same changes and bring back conflicts that are already resolved.
- The three feature branches can be deleted once this branch is merged.

## Status

- The original stutter: large files loaded one 128 KiB chunk at a time, only 12 chunks (1.5 MiB) ahead. Now up to 4 at once, 64 MiB ahead.
- Tested earlier as a guest on a real 0.2 host over WebRTC with a 6.26 GiB video needing 9.55 Mbps: joined, stayed connected, 2 stalls totalling 1.4 s, 0 failed requests.
- `RoomSession.Protocol` is now 10 (with auto-pause included), so `MediaPeer.MaxOutbound` is back to 8 (4 background, 4 reserved for playback demand and relay reads) while `MaxInbound` is 16.
- Variable-bitrate playhead chunk anchoring and mid-video stall position reporting are fixed and covered by `Tests/SyncChecks.cs`.
- Pause on buffer (auto-pause) is ported and integrated with the tracked VBR anchor, covered by `Tests/BufferingChecks.cs`.

## Song search

The search window has a Songs / Videos choice to the search window. Songs uses the public YouTube Music search (`Services/MusicSearch.cs`), because regular YouTube often puts old, worse sounding uploads first. Checked live: search, switching category, a Spotify link and adding a song. This is an undocumented service, so if song search suddenly finds nothing, check the request and `MusicSearch.Parse` first. The fallback for Spotify links has not been tested against a real outage.

## Sync details panel

- Status banner: `SyncDiagnostics.EvaluateHint` returns the message and a level, and the level picks the color and label.
- Charts: `SyncDetailsViewModel` records one sample a second for the whole time in a room, also while the panel is closed. `Views/HistoryChart.cs` draws them.
- Upload speed counts chunks sent to all members for all files (`RoomMedia.RecordUpload`).
- To see every state without a second machine: `dotnet run --project Tests/Playroom.Integration.csproj -- --preview <folder> [video of at least 60 s]` and open the `sync-*.png` files. The history in them is made up.

## To do

### 1. Check on a real display

- Custom backgrounds in Light, Dark and Black AMOLED. Artwork is now at most about 38% visible even with the slider at 100%, to keep text readable (`ThemeResourceApplier.ApplyPlayroomSurfaces`). Decide whether that is too faint.
- Maximize in window (T), fullscreen (F) and Esc, including resizing and moving the window.
- Spinner, buffered seek bar, sync details panel and the "Pause on buffer" toggle.

## Commands

```sh
dotnet build        # 0 warnings, 0 errors
dotnet run
dotnet run --project Tests/Playroom.Integration.csproj   # needs port 48392 free
```
