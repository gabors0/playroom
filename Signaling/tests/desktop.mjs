import { spawn } from "node:child_process";
import { once } from "node:events";
import { runtime } from "./runtime.mjs";

const server = runtime();
try {
    const url = await server.ready;
    const args = process.argv[2] === "--preview"
        ? ["--preview", process.argv[3], "--webrtc", url.origin]
        : process.argv[2]
        ? ["--links", process.argv[2], "--webrtc", url.origin]
        : ["--signaling", url.origin];
    const child = spawn("dotnet", ["run", "--project", "../Tests/playroom.Integration.csproj",
        "-c", "Release", "--", ...args], { stdio: "inherit", windowsHide: true });
    const [exit] = await once(child, "exit");
    process.exitCode = exit ?? 1;
} finally {
    await server.dispose();
}
