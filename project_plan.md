# Cross-platform synced media app roadmap

## Project goal

Build a **single cross-platform desktop app** where private groups of users can listen to music (and later watch videos) together in sync.

The MVP focuses on local audio files and private rooms, while designing the playback, transfer, and sync architecture so it naturally extends to **video**, **direct media URLs**, **Jellyfin links**, and **`yt-dlp`-resolved links** without a rewrite.

The app should support:

* Creating private rooms
* Joining rooms
* Sharing local audio files inside the room (with low-wait progressive playback)
* Playing, pausing, seeking, and skipping in sync
* Simple permissions for who can control playback or add media
* Easy joining without port forwarding

The app should be developed on both Linux and Windows using **Avalonia UI**.

---

## Core app structure

There is only **one desktop app**.

The same app can act as either:

* **Host**, when the user creates a room
* **Client/listener**, when the user joins a room

This is only a runtime role, not a separate application.

The app should have shared core systems:

* UI
* Audio playback
* Room state
* Queue
* Permissions
* File cache
* Networking
* File transfer

When a user creates a room, their app starts the room host logic locally. When a user joins a room, their app starts the client logic and connects to the host.

---

## Recommended architecture

The host should **not** do live real-time audio/video re-encoding (like an internet radio server or Discord screen share).

Instead, use a **unified timestamp-sync + progressive streaming model**:

1. Every queue item is backed by a `MediaSource` (MVP: shared local file; later: direct HTTP URL, Jellyfin item, or `yt-dlp`-resolved stream URL).
2. For **shared local files**, clients request random-access byte chunks on demand and expose them to the local media player (`LibVLCSharp`) via a tiny **localhost HTTP Range proxy** (`HTTP 206 Partial Content`), caching chunks to disk as they arrive and prefetching ahead of the playhead.
3. Playback starts as soon as a small initial buffer is ready—avoiding long wait times for large audio files or future video files—while still playing original, untouched media locally.
4. For **direct URLs and `yt-dlp` links** (post-MVP), each client streams directly from the remote URL in `LibVLCSharp` without routing media bytes through the host.
5. In all cases, every client uses the **exact same host-driven sync commands** (play, pause, seek, skip, queue updates) anchored to timestamps.

Recommended model:

* Host owns the room state and queue.
* Host checks permissions and sends playback sync commands.
* Clients play media locally via `LibVLCSharp` (either from the local chunk-backed HTTP proxy or a direct/resolved URL).
* Clients cache received file chunks locally and prefetch upcoming queue items in the background.

For MVP, shared local file chunks should go:

```text
Uploader → Host → Everyone else
```

Later, peer-to-peer chunk sharing (BitTorrent-style piece sharing between clients) can be added—which will be especially valuable for video—without changing the player or sync architecture.

---

## Networking approach

The app should eventually support three connection modes.

### 1. Local/dev mode

Used during early development.

Two instances of the same app run on one machine:

* App instance A creates a room and becomes the host.
* App instance B joins the room as a client.

This confirms that one app can support both hosting and joining.

### 2. LAN mode

Used on the same local network.

The host creates a room and the app shows something like:

```text
192.168.1.24:48392
```

Other users on the same network can join with that address.

This does not require port forwarding, but only works on the same network.

### 3. Internet/private room mode

Used for friends joining over the internet.

Because direct IP joining usually does not work without port forwarding, the app should use a tiny signaling service.

The signaling service should only handle:

* Creating short room codes
* Connecting host and joiners
* Exchanging WebRTC setup messages
* Temporary room coordination

It should not store music, accounts, playlists, or public rooms.

Recommended service:

```text
Cloudflare Worker + Durable Object
```

Example flow:

```text
Host creates room
→ App requests room code
→ Service returns J7K2-MP9
→ Friend enters code
→ Apps connect through signaling
→ WebRTC tries to establish direct connection
→ Music files and playback commands go between users
```

TURN relay support can be added later if direct connections fail too often, but it should not be required for the MVP.

---

## Phase 1 — Avalonia app shell

Build the basic UI first.

Screens/components:

* Create room screen
* Join room screen
* Room view
* User list
* Queue panel
* Player controls
* Basic settings screen

No real networking yet. Fake the room state locally.

Goal:

```text
The app looks and feels like the final product, but everything is local/fake.
```

---

## Phase 2 — local audio playback

Add basic playback support.

Features:

* Select local audio file
* Play
* Pause
* Seek
* Display duration
* Display current position
* Read basic metadata if possible

Use **LibVLCSharp** as the playback engine because it natively handles local files, HTTP `Range` progressive streams (including seeking), direct URLs, and video/subtitles later across both Linux and Windows.

Goal:

```text
The app can play local audio files reliably on Linux and Windows, with a playback layer ready for HTTP streams and video later.
```

---

## Phase 3 — local two-instance prototype

Run two copies of the same Avalonia app on one machine.

Setup:

* Instance A clicks “Create room”
* Instance B clicks “Join room”

Implement:

* Join localhost room
* Send queue updates
* Send play/pause/seek commands
* Sync basic playback state

This is still one app. Running two instances is only for testing.

Goal:

```text
Two copies of the same app can act as host and client.
```

---

## Phase 4 — progressive chunked streaming & cache

Add random-access chunked file transfer backed by a local HTTP Range proxy so playback can start after a small buffer instead of waiting for the entire file to download.

Basic protocol messages:

* `MediaOffer` (file ID, size, mime/extension, metadata, chunk size)
* `ChunkRequest` (`fileId`, `offset`, `length` / chunk index)
* `ChunkData`
* `MediaReady` / `BufferState` (client reports when initial buffer is ready or full file is cached)

How client playback works:

1. Client exposes each remote file at `http://127.0.0.1:<port>/media/{fileId}` supporting `Accept-Ranges: bytes` and `HTTP 206 Partial Content`.
2. `LibVLCSharp` opens that local URL directly—handling decoding, container headers (e.g., MP4 `moov` atom at end of file), and seeking automatically via byte-range requests.
3. On a range request, the proxy serves cached chunks immediately or fetches missing chunks over `IRoomTransport`, writing them into the local sparse/chunk cache.
4. A background prefetcher pulls upcoming chunks sequentially ahead of the playhead and begins prefetching the next item in the queue.

Files should be stored in an app cache, not mixed into the user’s music library.

Possible cache settings:

* Delete room files when leaving
* Keep cached files
* Ask when leaving
* Cache size limit
* Clear cache button

Goal:

```text
A user can share a track and other users start playing it within seconds via chunked streaming, while caching and prefetching in the background.
```

---

## Phase 5 — LAN rooms

Add real same-network hosting.

Features:

* Host local server
* Join by IP:port
* User list
* Queue editing
* Basic permissions
* Disconnect/reconnect handling

Basic permission roles:

* Owner
* Admin
* Member
* Guest

Example permissions:

* Upload
* Play/pause
* Seek
* Skip
* Edit queue
* Manage users
* Change permissions

Goal:

```text
The app works between two computers on the same network.
```

---

## Phase 6 — basic sync system

Add casual playback sync.

The host should be the authority for playback state. Sync commands operate on abstract queue items (`MediaItem`), so the same sync engine works for chunk-streamed local files, direct URLs, `yt-dlp` links, and video.

Host sends commands like:

```text
Play item X at position Y, starting at host time T
```

Clients estimate the host clock, buffer the initial chunks/stream at position `Y`, and start playback at the right time. If a client joins mid-track or seeks to an uncached position, it requests chunks starting from the target byte/time range and catches up to the host clock once buffered.

For casual listening, the sync target does not need to be perfect.

Suggested behavior:

* Under 250 ms difference: ignore
* 250–750 ms difference: resync on next command
* Over 750 ms difference: seek to host position

Goal:

```text
Playback feels synced enough for casual listening with friends, including mid-track joins and seeks.
```

---

## Phase 7 — Cloudflare signaling service

Build the tiny internet joining service.

Possible endpoints:

* `POST /rooms`
* `GET /rooms/{code}`
* `WebSocket /rooms/{code}/signal`

The service temporarily stores:

* Room code
* Host connection
* Pending joiners
* Signaling messages
* Expiry time

It should not store:

* Music files
* User accounts
* Public room lists
* Long-term room history

Goal:

```text
Users can create private room codes without port forwarding.
```

---

## Phase 8 — WebRTC transport

Add WebRTC data channels for internet connections.

Possible channels:

* Control channel
* File-transfer channel
* Ping/sync channel

The app protocol should stay mostly the same as LAN mode. Only the transport changes.

This means the app should be designed with a networking abstraction, for example:

```text
IRoomTransport
  ├─ Localhost transport
  ├─ LAN transport
  └─ WebRTC transport
```

Goal:

```text
The same room/file/sync logic works over WebRTC.
```

---

## Phase 9 — UX polish

Add features that make the app feel nice to use.

Features:

* Invite links
* Drag-and-drop upload
* Role dropdown
* Connection status
* Download progress
* Cache manager
* Better error messages
* Track metadata
* Album art if possible

Example connection states:

* LAN connection
* Direct P2P connection
* Relayed connection
* Host unreachable
* Downloading track
* Waiting for host
* Track not ready yet

Goal:

```text
The app is understandable for normal users, not just developers.
```

---

## Phase 10 — packaging and release

Package the app for real use.

Targets:

* Windows x64 installer
* Linux AppImage that updates itself
* Portable builds if useful

Do macOS later unless there is access to a Mac for testing.

Goal:

```text
Friends can install and use the app without development tools.
```

---

## Post-MVP expansions (enabled by the same architecture)

Because playback uses `LibVLCSharp` + `MediaSource` + timestamp sync, these additions plug in without rewriting the core:

* **Direct media URLs:** Paste a direct link to an audio or video file; every client streams it directly in `LibVLCSharp` and follows host sync commands.
* **Jellyfin link integration (hybrid):** Paste a Jellyfin web link (track, album, or playlist) without building a full library browser.
  * **Server profile:** Users can save a Jellyfin server profile in Settings (server URL + user login token or API key), keyed by Jellyfin's stable `serverId`.
  * **Link resolution & sync:** The uploader's client parses the item `id` from the pasted Jellyfin URL, fetches track metadata (title, artist, album, duration, size, container) from the Jellyfin API, and queues direct static streams (`static=true`, no transcoding) so every client plays the exact same untouched audio file.
  * **Hybrid delivery (no credential sharing):** The room shares only `{ serverId, itemId }` and metadata—tokens never leave a user's machine.
    * Listeners with a saved Jellyfin profile matching `serverId` stream directly from Jellyfin using their own credentials (even when reaching the same server through different base URLs, e.g., LAN IP vs. public domain).
    * Listeners without a matching Jellyfin profile automatically fall back to progressive chunked streaming from the uploader through the existing `RoomMedia` / `MediaPeer` / `ChunkCache` pipeline, so only one Jellyfin account is needed and private/LAN-only Jellyfin servers still work.
* **`yt-dlp` integration:** Resolve supported video/audio links (optionally per-client so each user fetches directly from the origin rather than proxying through the host), then sync playback identically.
* **Video playback UI:** Add an Avalonia `VideoView` surface for `LibVLCSharp` (plus subtitle/audio track selection) using the exact same chunked HTTP Range proxy for local videos.
* **P2P chunk sharing:** Let connected peers serve cached chunks to each other (BitTorrent-style swarming) to take upload pressure off the host—especially helpful for higher-bitrate videos.

---

## Things to avoid in the MVP

Avoid:

* Separate host and listener apps
* Public rooms
* User accounts
* Live real-time audio/video transcoding from the host
* Full peer-to-peer chunk mesh in v1
* Video UI and `yt-dlp` integration in v1 (keep the abstractions ready, ship audio MVP first)
* TURN relay as a required feature
* Mobile apps
* Advanced DJ-level sync

Keep the first version focused:

```text
Private rooms
Local files
One app
Host-authoritative room
Progressive chunked streaming + cache
Casual sync
Easy joining
```
