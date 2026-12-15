import { Miniflare, convertV4MiniflareOptions } from "miniflare";
import { readFileSync } from "node:fs";

const config = JSON.parse(readFileSync(new URL("../wrangler.json", import.meta.url), "utf8"));

export function runtime(bindings = {}) {
    return new Miniflare(convertV4MiniflareOptions({
        host: "127.0.0.1",
        port: 0,
        workers: [{
            name: config.name,
            compatibilityDate: config.compatibility_date,
            modules: true,
            scriptPath: config.main,
            durableObjects: { ROOMS: { className: "SignalRoom", useSQLite: true } },
            ratelimits: Object.fromEntries(config.ratelimits.map(({ name, ...options }) => [name, options])),
            bindings
        }]
    }));
}
