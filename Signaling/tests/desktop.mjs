import { spawn } from "node:child_process";
import { once } from "node:events";
import { runtime } from "./runtime.mjs";

const server = runtime();
try {
    const url = await server.ready;
    const child = spawn("dotnet", ["run", "--project", "../Tests/Playroom.Integration.csproj",
        "-c", "Release", "--", "--signaling", url.origin], { stdio: "inherit", windowsHide: true });
    const [exit] = await once(child, "exit");
    process.exitCode = exit ?? 1;
} finally {
    await server.dispose();
}
