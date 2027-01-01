# playroom signaling

The Worker assigns a private code to each temporary signaling room. A host and up to 16 pending peers can exchange WebRTC setup messages over WebSockets. The desktop app negotiates a direct connection for each guest and asks to join the room over that connection. The guest releases its signaling socket after admission. The host can keep the code open to accept more guests.

## Local development

Use Node.js 24 and pnpm 11. Run these commands from `Signaling/`.

```sh
pnpm install --frozen-lockfile --ignore-scripts
pnpm dev
```

Open two copies of playroom. Save `http://127.0.0.1:8787` under **Settings → Signaling server** in both copies, adjusting the port if Wrangler picked another one. Select **Create room** in the first copy to get an invite code. In the second copy, enter the code and optional password under **Join a room** and select **Join room**. Confirm that the room shows two people and the guest sees **WebRTC**. Add a track on the host. Retiring the code should leave the guest connected and playback working.

Only loopback addresses can use HTTP. For a service on another computer use an HTTPS origin without a path, query string or credentials. The app saves the service address and keeps claim tokens in memory. New connections and automatic reconnects use signaling. Loopback tests skip external STUN discovery.

## Checks

```sh
pnpm test
pnpm run test:desktop
pnpm run check
```

- The Worker tests start isolated local Miniflare runtimes. They exercise the HTTP API, simultaneous host claims, pending guests, routing and room isolation, invalid messages, capacity, alarms and disconnects.
- The desktop test starts a temporary local Worker and runs the .NET integration project. It needs the .NET 10 SDK, LibVLC, the [WebRTC runtime dependencies](../docs/development.md#requirements) and port 48392 free for a local room. It covers the signaling protocol, password checks, mixed local and remote membership, large queue updates, role changes, playback across two processes, upload relay, forced reconnect and teardown.
- The last command builds a Wrangler deployment bundle in the ignored `dist/` directory using `--dry-run`. All three checks run without Cloudflare account credentials.

To render the join screen, an online room and Settings as PNG files, run `node tests/desktop.mjs --preview "<output-directory>"`.

For an optional live video test, run `pnpm run test:desktop "<public-video-url>"` with the [link tools](../docs/guide.md#share-a-video-or-song) installed. This uses the local Worker for signaling and contacts the provider for the video. It runs the video scenario in place of the general desktop checks.

## Deployment

For an internet-accessible service, choose a Worker name and rate-limit namespace IDs for your account in `wrangler.json`. Check the target Cloudflare account and applicable usage limits before deploying. The first deployment creates a SQLite-backed Durable Object binding. See [Cloudflare's Durable Object setup](https://developers.cloudflare.com/durable-objects/get-started/).

```sh
pnpm exec wrangler login
pnpm exec wrangler whoami
pnpm exec wrangler deploy
```

Share the resulting HTTPS origin with the participants (or use the app's default `https://playroom.gs0.workers.dev`). Keep operational logs private because request paths can contain room codes. The Worker config disables observability by default.

## Protocol

| Request | Result |
| --- | --- |
| `POST /rooms` with an empty body | HTTP 201 with `code`, one-use `hostToken` and `expiresAt` in Unix milliseconds. The reservation lasts 60 seconds. |
| `GET /rooms/{code}` | Returns `code`, `ready` and `expiresAt`. An unknown or expired code returns 404. There is no room listing. |
| WebSocket `/rooms/{code}/signal` | Send `Authorization: Bearer <hostToken>` in the upgrade headers to claim the host connection. Joiners omit this header. Invalid claims return 403 and a full room returns 409. |

Codes use the same seven-character alphabet as local invites, formatted like `J7K2-MP9`. The app normalizes input. Use the canonical uppercase code in HTTP paths. The Worker generates each code independently and retries collisions. A code is enough to reach the setup service. Share it privately. Admission to a listening room remains the host's responsibility.

Each socket receives a `ready` frame with `peerId` and `expiresAt`. The host ID is `host`. Guest IDs are server-assigned UUIDs. A guest may arrive first and wait. When both sides are present the host receives `peerJoined` with the guest ID and the guest receives `hostReady`. A departing guest produces `peerLeft` on the host.

| Direction | JSON fields |
| --- | --- |
| Host to one guest | `type: "offer"`, `peerId`, `sdp` |
| Guest to host | `type: "answer"`, `sdp` |
| Either direction | `type: "ice"`, `candidate`, optional `sdpMid` and `sdpMLineIndex`. Only the host supplies `peerId`. |

The service removes the destination ID on delivery to a guest and adds the actual sender ID on delivery to the host. A missing target or invalid envelope yields an `error` frame. Setup frames are forwarded directly and never replayed. Send them after the peer notification. The Worker accepts text frames up to 32 KiB and limits each guest to 256 messages and the host to 4,096 per connection.

## Lifetime and privacy

- One Durable Object handles one code. It temporarily stores a generation ID, the digest of the unused host claim and an expiry time. It keeps peer IDs, counters and deadlines in [hibernating WebSocket attachments](https://developers.cloudflare.com/durable-objects/best-practices/websockets/).
- Claiming the room consumes the token and gives the host four hours. Guest setup lasts at most two minutes and cannot outlive the room. Host exit closes all guests. [Durable Object alarms](https://developers.cloudflare.com/durable-objects/api/alarms/) clean up unused reservations and expired sockets. A new host session needs a new code.
- The Worker doesn't persist signaling messages or provide a media, account, chat or playlist API. SDP and ICE may include network addresses, so use a trusted service.
- The configured [Cloudflare rate limits](https://developers.cloudflare.com/workers/runtime-apis/bindings/rate-limit/) are approximate per location and client IP. The defaults allow 10 creations and 100 combined lookups and upgrades per minute. A throttled request receives HTTP 429.
