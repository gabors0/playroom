# playroom guide

The details behind the [README](../README.md): rooms, links, sync, storage and their limits.

## Watch or listen over the internet

1. By default playroom uses `https://playroom.gs0.workers.dev`. To use your own [HTTPS Worker deployment](../Signaling/README.md#deployment) or the [local Worker](../Signaling/README.md#local-development), save the same address under **Settings → Signaling server** on both copies of playroom. Older profiles with a blank address pick up the default. Clearing the address and selecting **Save** disables online invites across restarts.
2. The host sets a room-specific password if desired and selects **Create room**. The room opens with a temporary invite code. Select **Copy code** and share it privately. If the signaling server cannot be reached, the room stays open and **Create invite code** tries again. A LAN room can also get a code with **Create invite code**.
3. The guest enters the invite code and optional password under **Join a room** and selects **Join room**. playroom checks for a local room first and then connects online. The room status shows **WebRTC** after admission.
4. **Stop** retires the invite. Existing connections keep working. New joins and automatic reconnects require an active code, which expires after four hours. Leaving as host closes the whole room.

Direct connections reveal network addresses to the other peer and the signaling service during setup. Use a trusted service and share codes only with people you trust. The app exchanges the room password, names, chat, queue, clock samples and original media over WebRTC after setup. It sends none of those to the Worker.

With a non-loopback signaling address, both peers use [Cloudflare STUN](https://developers.cloudflare.com/realtime/turn/) on UDP port 3478 to discover possible direct routes. No TURN relay is included. Some NATs or networks that block UDP prevent direct connections. If setup times out, check that the host still has an active code and try a network that permits peer connections. A LAN address remains available for members on the same network.

## Watch or listen on two computers

1. Use the same version of playroom on both computers, connected to a trusted LAN. Turn off **Local mode** in Settings if the Room tab is hidden.
2. On the host, unfold **Host on LAN or this computer** under **Create a room** and choose your private IPv4 address. Use the refresh button after changing networks. Keep port `48392` or choose a free TCP port. Set a room password to restrict access and select **Create local room**.
3. Share the displayed address, for example `192.168.1.24:48392`. On the second computer, unfold **Join by IP address** under **Join a room**, enter the password and address, then select **Join by address**. LAN connections are encrypted with TLS and pin the host's certificate for automatic reconnection.
4. Add a video or audio file with **Ctrl+O** and start playback. Right-click an item to move it up or down. The owner can assign roles or remove a member in the Room tab. A removed member can manually join again with the role set under **New people join as**.

The host listens on the selected address only. Supported LAN ranges are `10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16` and `169.254.0.0/16`. If joining fails, check the selected interface and port, whether the network allows devices to communicate, and the host's private-network firewall settings. No port forwarding is needed.

## Watch or listen on one computer

Open two copies of playroom. Unfold **Host on LAN or this computer**, leave it set to **This computer only** and select **Create local room**. In the second copy, enter the local code under **Join a room**, or `127.0.0.1:48392` under **Join by IP address** (plus the password if required), and join. Loopback messages are unencrypted. Use a room-specific password on a trusted computer.

Rooms support up to 16 clients and 250 queue entries. Chat is live only. When a connection drops, the client retries for up to 25 seconds using a one-use, in-memory return ticket. On LAN it also checks the same host certificate. Leaving as host closes the room. A new room at the same address needs a fresh join.

## Share a video or song

1. In a room or in Local mode, paste or drop a public HTTPS link into the queue. Supported link formats include YouTube videos and Shorts, TikTok videos, Vimeo videos, Dailymotion videos and SoundCloud tracks. Other web pages work when the video is in the page itself (a `<video>` tag, `og:video` or an HLS/DASH stream). Direct audio file links are added as songs. Pages that load their player with scripts, DRM services and links to your own machine or local network do not work. Only share media you have permission to share.
2. Choose **Audio only** or a preferred video resolution and select **Set up links** if prompted, or **Add link** if the tools are ready. The person adding the link prepares one temporary file before it appears in the queue. You can cancel during preparation. Other members receive media through the room and need no extra tools.
3. The owner or an Admin can double-click the item to play it for everyone. Use **Maximize in window** (`T`) to fill the app window while keeping it resizable, **Enter fullscreen** (`F`) for fullscreen, switch freely between them, and press `Esc` to restore the queue. The video overlay controls and cursor hide after 2.5 seconds of inactivity, even when paused. Move the pointer or press a key to bring them back.

To search YouTube, type a title, song or artist in the same box. It shows up to ten results. **Songs** finds album versions on YouTube Music, which often sound better than old video uploads, and adds them as audio. **Videos** searches all of YouTube, including music videos and live versions. Check the title, artist and duration or use **Preview** to open a result on YouTube. Select **+ Audio** or pick a resolution under **+ Video** on the version you want. Only the search text goes into the search, without signing in. If song search is unavailable, use **Videos** or paste a YouTube Music link. Results stay on your device until you add one.

**Video quality** defaults to 1080p and offers 360p through 2160p. The app asks for the closest available resolution at or below your preference and can use the smallest available higher format if necessary. The queue shows the actual resolution when provided. FFmpeg combines separate video and audio without re-encoding. To change quality, press `Esc` if the video is enlarged. Hover over the top left of the inline video, choose a resolution and select **Apply**. The person who imported it needs queue editing permission. The old copy keeps playing while the replacement downloads. Everyone switches at the same queue position and playback time.

The importer downloads links in order (you can queue additional links while one is downloading) with a ten-minute timeout per item and no size limit beyond free disk space. Combining separate streams can temporarily need twice the file size on disk. Live streams, playlist downloads, protected media and sign-in flows are unsupported. Provider restrictions, format availability and network conditions can prevent individual imports. Removing an import or leaving the room releases the temporary source. In Local mode, clear the queue or close the app.

The importer looks for [yt-dlp](https://github.com/yt-dlp/yt-dlp), [FFmpeg](https://ffmpeg.org/) and a [supported JavaScript runtime](https://github.com/yt-dlp/yt-dlp/wiki/EJS) in the app's local `tools` directory and on `PATH`. On Windows and Linux x64, **Set up links** downloads missing tools from GitHub releases, including [ffmpeg-static](https://github.com/eugeneware/ffmpeg-static/releases/tag/b6.1.1), and checks pinned SHA-256 hashes. It uses Deno if available, otherwise Node, and downloads Deno if neither is installed. Tools live beside `settings.json` in the `tools` subdirectory. Other architectures need a compatible local installation.

## Spotify song links

Paste a link to one Spotify song in the queue or search box, and playroom looks up its title and artist on Spotify's public embed page, then searches YouTube Music for it, or regular YouTube if there is no match. Pick the version you want to add it to the queue. URIs such as `spotify:track:…` also work.

playroom never plays, downloads or rebroadcasts Spotify audio. Albums, playlists, podcasts, Jam invites and shortened `spotify.link` addresses are not supported.

## Playback timing

The host schedules playback **350 ms ahead** so each player can prepare its source. Pause takes effect immediately. Seeking while paused keeps the room silent. A newer playback command or leaving the room cancels a pending start. Solo playback starts immediately.

Clients estimate the host's monotonic clock when joining and refresh the estimate during playback. Someone joining mid-playback or seeking into an uncached region requests the file header and an estimated target chunk. LibVLC handles exact byte ranges. If buffering runs past the scheduled start, playback begins at the updated host position.

Each player compares its reported position with the room timeline. Differences below 250 ms are ignored. Differences from 250 to 750 ms are corrected on the next playback command. Larger differences trigger a local seek, with a two-second cooldown to avoid repeated corrections. Any member can right-click a queued item and select **Sync now** to start caching an uncached remote item immediately and, on the current item, realign locally regardless of drift thresholds without affecting other members. Select **Sync details** from the queue menu, the info button at the right of the player bar or the one above maximized and fullscreen video (press `Esc` to close). Its status dot is green when playback is healthy, orange when something needs attention and red when playback is stalled or requests time out. Charts cover the last two minutes, including the time before the panel was opened: download speed against what the file needs, buffered time ahead, upload speed, drift and round trip, with stalls shaded. Point at a chart to compare the same moment in all of them. The rows below let you watch live playback drift, host clock RTT/offset, download speed, pending fetches, latency, errors and needed bitrate, or click **Copy details** to copy plain text without file paths, room codes, passwords, IP addresses or member names. Hardware output latency and network conditions can still affect what people see and hear.

## Streaming and cache

- The host relays uploads to other members. Keep the original file available while sharing it. If an uploader leaves, the host keeps completed uploads in the room and removes incomplete ones.
- Each receiving instance caches up to **512 MiB** in a private temporary file under `%LOCALAPPDATA%\playroom\cache` on Windows or `$XDG_CACHE_HOME/playroom/cache` (default `~/.cache/playroom/cache`) on Linux. Leaving the room or clearing the queue releases the cache. Your media library stays unchanged.
- Playback takes priority over background work. The app pipelines chunk prefetching while keeping outbound slots reserved for playback and relay reads, warms the start of the next item, caches the current item, and then finishes caching the next item in the background. Files larger than 256 MiB use a 64 MiB moving read-ahead window (including while paused) and protect active header and read-ahead chunks from eviction. Older chunks can be downloaded again after eviction.
- When **Pause on buffer** is turned on in the Room tab, anyone whose video stalls reports it to the host, which pauses video for everyone, shows who is buffering, and automatically resumes once everyone has buffered ahead of the playhead (or reached the end of the file). Manual pause is never undone by auto-resume, and manual play/resume overrides waiting.
- **Settings → Clear idle cache** drops cached items except the current item and complete uploads the host is keeping for a departed uploader. The cache file can shrink when its trailing blocks are free.

## Updates

playroom checks GitHub for a newer release when it starts.

The Linux AppImage and the installed Windows app download the new version in the background and check it against the size and SHA-256 that GitHub publishes. Select **Restart to update** in the status bar to switch. playroom asks before a restart that would end a room or clear your queue.

If you carry on instead, the AppImage has already replaced its own file, so the next launch is the new version. On Windows, playroom offers the restart again next time. A copy installed for all users asks for an administrator.

To choose when to download, turn off **Settings → Auto-update** and select **Update to …** in the status bar instead. Each update downloads the whole app, about 115 MB on Linux.

The portable Windows zip and builds from source link to the release page. So does an AppImage in a folder you can't write to, or after a download fails.

## Settings location

playroom saves to `settings.json` in the user's local data directory. On Linux, an absolute `XDG_DATA_HOME` overrides the default location. Each save replaces the file after the new copy is complete. If saving fails, Settings warns that changes only apply to this session.

| OS      | Path                                      |
| ------- | ----------------------------------------- |
| Linux   | `~/.local/share/playroom/settings.json`   |
| Windows | `%LOCALAPPDATA%\playroom\settings.json`   |
