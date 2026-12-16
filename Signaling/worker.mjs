import { DurableObject } from "cloudflare:workers";

const alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
const roomPath = /^\/rooms\/([A-Z2-9]{4}-[A-Z2-9]{3})(\/signal)?$/;
const encoder = new TextEncoder();
const maxJoiners = 16;
const maxSignalBytes = 32 * 1024;

function json(data, status = 200) {
    return Response.json(data, { status, headers: { "Cache-Control": "no-store" } });
}

function randomCode() {
    let code = "";
    while (code.length < 7) {
        for (const byte of crypto.getRandomValues(new Uint8Array(12))) {
            if (byte < 256 - 256 % alphabet.length) code += alphabet[byte % alphabet.length];
            if (code.length === 7) break;
        }
    }
    return code.slice(0, 4) + "-" + code.slice(4);
}

function hex(bytes) {
    return Array.from(bytes, b => b.toString(16).padStart(2, "0")).join("");
}

async function digest(token) {
    return hex(new Uint8Array(await crypto.subtle.digest("SHA-256", encoder.encode(token))));
}

export default {
    async fetch(request, env) {
        const url = new URL(request.url);
        const create = request.method === "POST" && url.pathname === "/rooms";
        const match = roomPath.exec(url.pathname);
        if (url.search || (!create && (request.method !== "GET" || !match ||
            [...match[1].replace("-", "")].some(c => !alphabet.includes(c))))) {
            return json({ error: "not_found" }, 404);
        }

        const limiter = create ? env.CREATES : env.LOOKUPS;
        const key = request.headers.get("CF-Connecting-IP") ?? "local";
        if (!(await limiter.limit({ key })).success) return json({ error: "slow_down" }, 429);

        if (create) {
            if (request.body !== null && request.headers.get("Content-Length") !== "0") {
                return json({ error: "empty_body_required" }, 400);
            }
            // only the worker chooses a code and can reserve its object
            for (let attempt = 0; attempt < 5; attempt++) {
                const code = randomCode();
                const response = await env.ROOMS.getByName(code).fetch("https://room/rooms/" + code,
                    { method: "POST" });
                if (response.status !== 409) return response;
            }
            return json({ error: "try_again" }, 503);
        }

        const upgrade = request.headers.get("Upgrade")?.toLowerCase() === "websocket";
        if (Boolean(match[2]) !== upgrade) return json({ error: "websocket_required" }, 400);
        return env.ROOMS.getByName(match[1]).fetch(request);
    }
};

function send(socket, message) {
    if (socket?.readyState === WebSocket.OPEN) socket.send(JSON.stringify(message));
}

function close(socket, code, reason) {
    if (socket.readyState === WebSocket.OPEN || socket.readyState === WebSocket.CLOSING) {
        socket.close(code, reason);
    }
}

// build a fresh envelope so a peer can never supply the sender or forward unrelated fields
function signal(data, host) {
    if (!data || typeof data !== "object" || Array.isArray(data)) return;
    if (host ? typeof data.peerId !== "string" : "peerId" in data) return;
    const allowed = new Set(host ? ["type", "peerId"] : ["type"]);
    let result;
    if (data.type === (host ? "offer" : "answer")) {
        if (typeof data.sdp !== "string" || !/^v=0\r?\n/.test(data.sdp)) return;
        allowed.add("sdp");
        result = { type: data.type, sdp: data.sdp };
    } else if (data.type === "ice") {
        const { candidate, sdpMid, sdpMLineIndex } = data;
        if (typeof candidate !== "string" || candidate.length > 2048 ||
            (candidate !== "" && !candidate.startsWith("candidate:")) ||
            (sdpMid != null && (typeof sdpMid !== "string" || sdpMid.length > 64)) ||
            (sdpMLineIndex != null && (!Number.isInteger(sdpMLineIndex) ||
                sdpMLineIndex < 0 || sdpMLineIndex > 65535))) return;
        for (const field of ["candidate", "sdpMid", "sdpMLineIndex"]) allowed.add(field);
        result = { type: "ice", candidate, sdpMid, sdpMLineIndex };
    } else {
        return;
    }
    if (Object.keys(data).every(field => allowed.has(field))) return result;
}

// one temporary signaling room per code, with socket state preserved across hibernation
export class SignalRoom extends DurableObject {
    sockets(tag) {
        return this.ctx.getWebSockets(tag).filter(ws => ws.readyState === WebSocket.OPEN);
    }

    async fetch(request) {
        const url = new URL(request.url);
        const code = url.pathname.split("/")[2];
        const storage = this.ctx.storage;
        if (request.method === "POST") {
            const hostToken = hex(crypto.getRandomValues(new Uint8Array(32)));
            const hash = await digest(hostToken);
            if (await storage.get("room")) return json({ error: "reserved" }, 409);
            const expiresAt = Date.now() + Number(this.env.RESERVATION_TTL_SECONDS ?? 60) * 1000;
            await storage.put("room", { generation: crypto.randomUUID(), hash, expiresAt });
            await storage.setAlarm(expiresAt);
            return json({ code, hostToken, expiresAt }, 201);
        }

        const auth = request.headers.get("Authorization");
        const isHost = auth !== null;
        const hash = isHost && /^Bearer [a-f0-9]{64}$/.test(auth) ? await digest(auth.slice(7)) : null;
        const room = await storage.get("room");
        if (!room || room.expiresAt <= Date.now()) return json({ error: "not_found" }, 404);
        const host = this.sockets("host")[0];
        if (!url.pathname.endsWith("/signal")) {
            return json({ code, ready: Boolean(host), expiresAt: room.expiresAt });
        }

        if (isHost && (!hash || hash !== room.hash || host)) return json({ error: "forbidden" }, 403);
        if (!isHost && !host && !room.hash) return json({ error: "not_found" }, 404);
        if (!isHost && this.sockets("guest").length >= maxJoiners) return json({ error: "full" }, 409);

        if (isHost) {
            // consume the host claim exactly once
            room.hash = null;
            room.expiresAt = Date.now() + Number(this.env.ROOM_TTL_SECONDS ?? 14400) * 1000;
            await storage.put("room", room);
        }

        const pair = new WebSocketPair();
        const socket = pair[1];
        const peerId = isHost ? "host" : crypto.randomUUID();
        const expiresAt = isHost ? room.expiresAt : Math.min(room.expiresAt,
            Date.now() + Number(this.env.JOIN_TTL_SECONDS ?? 120) * 1000);
        this.ctx.acceptWebSocket(socket, isHost ? ["host"] : ["guest"]);
        socket.serializeAttachment({ peerId, generation: room.generation, expiresAt, count: 0 });
        send(socket, { type: "ready", peerId, expiresAt });
        if (isHost) {
            for (const guest of this.sockets("guest")) this.introduce(socket, guest);
        } else if (host) {
            this.introduce(host, socket);
        }
        await this.schedule(room);
        return new Response(null, { status: 101, webSocket: pair[0] });
    }

    introduce(host, guest) {
        const meta = guest.deserializeAttachment();
        if (meta.expiresAt <= Date.now()) return;
        send(host, { type: "peerJoined", peerId: meta.peerId });
        send(guest, { type: "hostReady" });
    }

    webSocketMessage(socket, message) {
        const meta = socket.deserializeAttachment();
        if (meta.expiresAt <= Date.now()) return close(socket, 4001, "Expired");
        if (typeof message !== "string" || message.length > maxSignalBytes ||
            encoder.encode(message).length > maxSignalBytes) return close(socket, 1009, "Invalid frame");
        const isHost = meta.peerId === "host";
        if (++meta.count > (isHost ? 4096 : 256)) return close(socket, 1008, "Signal limit");
        socket.serializeAttachment(meta);
        let data;
        try { data = JSON.parse(message); } catch { /* invalid envelope */ }
        const payload = signal(data, isHost);
        if (!payload) return send(socket, { type: "error", error: "invalid_signal" });
        const target = isHost
            ? this.sockets("guest").find(ws => ws.deserializeAttachment().peerId === data.peerId)
            : this.sockets("host")[0];
        if (!target || target.deserializeAttachment().expiresAt <= Date.now()) {
            return send(socket, { type: "error", error: "peer_unavailable" });
        }
        if (!isHost) payload.peerId = meta.peerId;
        send(target, payload);
    }

    async webSocketClose(socket, code) {
        if (code !== 1006 && socket.readyState === WebSocket.CLOSING) socket.close();
        await this.depart(socket);
    }

    async webSocketError(socket) {
        await this.depart(socket);
    }

    async depart(socket) {
        const meta = socket.deserializeAttachment();
        const room = await this.ctx.storage.get("room");
        if (!room || meta.generation !== room.generation) return;
        if (meta.peerId === "host") {
            await this.finish();
        } else {
            send(this.sockets("host")[0], { type: "peerLeft", peerId: meta.peerId });
        }
    }

    async schedule(room) {
        const next = Math.min(room.expiresAt, ...this.sockets("guest").map(ws => ws.deserializeAttachment().expiresAt));
        await this.ctx.storage.setAlarm(next);
    }

    async alarm() {
        const room = await this.ctx.storage.get("room");
        if (!room) return;
        if (room.expiresAt <= Date.now()) return this.finish();
        for (const guest of this.sockets("guest")) {
            if (guest.deserializeAttachment().expiresAt <= Date.now()) close(guest, 4001, "Expired");
        }
        await this.schedule(room);
    }

    async finish() {
        for (const socket of this.sockets()) close(socket, 4000, "Room closed");
        await this.ctx.storage.deleteAlarm();
        await this.ctx.storage.delete("room");
    }
}
