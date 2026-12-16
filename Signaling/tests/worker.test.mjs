import test from "node:test";
import assert from "node:assert/strict";
import { once } from "node:events";
import WebSocket from "ws";
import { runtime } from "./runtime.mjs";

async function start(t, bindings) {
    const mf = runtime(bindings);
    const sockets = [];
    t.after(async () => {
        for (const ws of sockets) ws.terminate();
        await mf.dispose();
    });
    const url = await mf.ready;
    const http = (path, method = "GET", body) => fetch(new URL(path, url), { method, body });

    async function create() {
        const response = await http("/rooms", "POST");
        assert.equal(response.status, 201);
        assert.equal(response.headers.get("cache-control"), "no-store");
        const room = await response.json();
        assert.match(room.code, /^[A-HJKMNP-Z2-9]{4}-[A-HJKMNP-Z2-9]{3}$/);
        assert.match(room.hostToken, /^[0-9a-f]{64}$/);
        assert.ok(room.expiresAt > Date.now());
        return room;
    }

    async function connect(code, token) {
        const ws = new WebSocket(new URL("/rooms/" + code + "/signal", url), {
            // workerd can keep the TCP socket open after delivering the close frame
            closeTimeout: 500,
            headers: token ? { Authorization: "Bearer " + token } : {}
        });
        sockets.push(ws);
        const queue = [];
        ws.on("message", data => queue.push(JSON.parse(data)));
        await once(ws, "open");
        const next = async type => {
            if (!queue.length) await once(ws, "message", { signal: AbortSignal.timeout(3000) });
            const msg = queue.shift();
            assert.equal(msg.type, type);
            return msg;
        };
        const ready = await next("ready");
        return { ws, next, ready, send: data => ws.send(JSON.stringify(data)) };
    }

    return { create, connect, http };
}

test("private codes, one host claim, waiting guests and host exit", async t => {
    const { create, connect, http } = await start(t);
    const { code, hostToken } = await create();
    const path = "/rooms/" + code;
    const status = await (await http(path)).json();
    assert.deepEqual(Object.keys(status).sort(), ["code", "expiresAt", "ready"]);
    assert.equal(status.ready, false);
    assert.equal((await http("/rooms")).status, 404);
    assert.equal((await http("/rooms/not-a-code")).status, 404);
    assert.equal((await http(path, "POST")).status, 404);
    assert.equal((await http("/rooms", "POST", "music")).status, 400);
    assert.equal((await http(path + "/signal")).status, 400);
    await assert.rejects(connect(code, "f".repeat(64)), /403/);
    const guest = await connect(code);
    guest.send({ type: "answer", sdp: "v=0\r\n" });
    assert.equal((await guest.next("error")).error, "peer_unavailable");
    const host = await connect(code, hostToken);
    assert.equal(host.ready.peerId, "host");
    assert.equal((await host.next("peerJoined")).peerId, guest.ready.peerId);
    await guest.next("hostReady");
    assert.equal((await (await http(path)).json()).ready, true);
    await assert.rejects(connect(code, hostToken), /403/);
    const closed = once(guest.ws, "close", { signal: AbortSignal.timeout(3000) });
    host.ws.close();
    assert.equal((await closed)[0], 4000);
    assert.equal((await http(path)).status, 404);
    await assert.rejects(connect(code), /404/);
});

test("SDP and ICE go only to the addressed host or guest", async t => {
    const { create, connect } = await start(t);
    const room = await create();
    const host = await connect(room.code, room.hostToken);
    const first = await connect(room.code);
    const second = await connect(room.code);
    const peerId = (await host.next("peerJoined")).peerId;
    assert.equal(peerId, first.ready.peerId);
    assert.equal((await host.next("peerJoined")).peerId, second.ready.peerId);
    await first.next("hostReady");
    await second.next("hostReady");
    const offer = { type: "offer", sdp: "v=0\r\ns=playroom\r\n" };
    host.send({ ...offer, peerId });
    assert.deepEqual(await first.next("offer"), offer);
    const answer = { type: "answer", sdp: "v=0\r\ns=answer\r\n" };
    first.send(answer);
    assert.deepEqual(await host.next("answer"), { ...answer, peerId });
    const ice = { type: "ice", candidate: "candidate:1 1 UDP 1 127.0.0.1 5000 typ host", sdpMid: "0", sdpMLineIndex: 0 };
    host.send({ ...ice, peerId: second.ready.peerId });
    assert.deepEqual(await second.next("ice"), ice);
    second.send(ice);
    assert.deepEqual(await host.next("ice"), { ...ice, peerId: second.ready.peerId });

    for (const invalid of [offer, { ...answer, peerId }, { ...ice, bytes: "audio" }, { type: "chat" }]) {
        second.send(invalid);
        assert.equal((await second.next("error")).error, "invalid_signal");
    }
    const another = await create();
    const otherGuest = await connect(another.code);
    host.send({ ...offer, peerId: otherGuest.ready.peerId });
    assert.equal((await host.next("error")).error, "peer_unavailable");
    first.ws.close();
    assert.equal((await host.next("peerLeft")).peerId, peerId);
    const closed = once(second.ws, "close", { signal: AbortSignal.timeout(3000) });
    second.ws.send(Buffer.from([0, 1, 2]));
    assert.equal((await closed)[0], 1009);
});

test("guest expiry releases a slot and room expiry disconnects the host", async t => {
    const { create, connect, http } = await start(t, { ROOM_TTL_SECONDS: "3", JOIN_TTL_SECONDS: "1" });
    const room = await create();
    const host = await connect(room.code, room.hostToken);
    const guest = await connect(room.code);
    const joined = await host.next("peerJoined");
    const hostClosed = once(host.ws, "close", { signal: AbortSignal.timeout(7000) });
    const guestClosed = once(guest.ws, "close", { signal: AbortSignal.timeout(4500) });
    assert.equal((await guestClosed)[0], 4001);
    assert.equal((await host.next("peerLeft")).peerId, joined.peerId);
    assert.equal((await hostClosed)[0], 4000);
    assert.equal((await http("/rooms/" + room.code)).status, 404);
});

test("pending guests are bounded per room", async t => {
    const { create, connect } = await start(t);
    const { code } = await create();
    const guests = await Promise.all(Array.from({ length: 16 }, () => connect(code)));
    assert.equal(new Set(guests.map(g => g.ready.peerId)).size, 16);
    await assert.rejects(connect(code), /409/);
});

test("unclaimed codes expire and release waiting guests", async t => {
    const { create, connect, http } = await start(t, { RESERVATION_TTL_SECONDS: "1" });
    const room = await create();
    const guest = await connect(room.code);
    const [closed] = await once(guest.ws, "close", { signal: AbortSignal.timeout(5000) });
    assert.equal(closed, 4000);
    assert.equal((await http("/rooms/" + room.code)).status, 404);
    await assert.rejects(connect(room.code, room.hostToken), /404/);
});

test("only one simultaneous host claim succeeds", async t => {
    const { create, connect } = await start(t);
    const room = await create();
    const claims = await Promise.allSettled([connect(room.code, room.hostToken), connect(room.code, room.hostToken)]);
    assert.equal(claims.filter(result => result.status === "fulfilled").length, 1);
    assert.match(claims.find(result => result.status === "rejected").reason.message, /403/);
});
