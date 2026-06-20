# Cross-platform synced music app roadmap

## Project goal

Build a **single cross-platform desktop app** where private groups of users can listen to local music files together in sync.

The app should support:

* Creating private rooms
* Joining rooms
* Uploading local audio files
* Sharing files inside the room
* Playing, pausing, seeking, and skipping in sync
* Simple permissions for who can control playback or upload files
* Easy joining without port forwarding

The app should be developed on both Linux and Windows, likely using **Avalonia UI**.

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

The host should not stream live audio like an internet radio server.

Instead:

1. Users upload/select local audio files.
2. Files are transferred and cached by the other users.
3. Every user plays the file locally.
4. The host sends sync commands like play, pause, seek, skip, and queue updates.

This makes syncing much easier and avoids constant live-streaming latency problems.

Recommended model:

* Host owns the room state.
* Host manages the queue.
* Host checks permissions.
* Host sends playback commands.
* Clients cache audio files.
* Clients play locally based on host sync messages.

For MVP, uploaded files should go:

```text
Uploader → Host → Everyone else
```

Later, peer-to-peer file sharing between clients can be added, but it should not be part of the first version.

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

Use a simple cross-platform playback library first, such as LibVLCSharp, unless sync or packaging issues make another library necessary.

Goal:

```text
The app can play local audio files reliably on Linux and Windows.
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

## Phase 4 — file transfer

Add chunked audio file transfer.

Basic protocol messages:

* `TrackOffer`
* `ChunkRequest`
* `ChunkData`
* `TrackReady`

For MVP, require the full file to download before playback starts.

Files should be stored in an app cache, not mixed into the user’s music library.

Possible cache settings:

* Delete room files when leaving
* Keep cached files
* Ask when leaving
* Cache size limit
* Clear cache button

Goal:

```text
A user can upload a track, and other users can receive and cache it.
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
* DJ
* Uploader
* Listener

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

The host should be the authority for playback state.

Host sends commands like:

```text
Play track X at position Y, starting at host time T
```

Clients estimate the host clock and start playback at the right time.

For casual listening, the sync target does not need to be perfect.

Suggested behavior:

* Under 250 ms difference: ignore
* 250–750 ms difference: resync on next command
* Over 750 ms difference: seek to host position

Goal:

```text
Playback feels synced enough for casual listening with friends.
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
* Linux Flatpak or AppImage
* Portable builds if useful

Do macOS later unless there is access to a Mac for testing.

Goal:

```text
Friends can install and use the app without development tools.
```

---

## Things to avoid in the MVP

Avoid:

* Separate host and listener apps
* Public rooms
* User accounts
* Spotify or YouTube support
* Live audio streaming from the host
* Full peer-to-peer file mesh
* TURN relay as a required feature
* Mobile apps
* Advanced DJ-level sync

Keep the first version focused:

```text
Private rooms
Local files
One app
Host-authoritative room
Cached playback
Casual sync
Easy joining
```
