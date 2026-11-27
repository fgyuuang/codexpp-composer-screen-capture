import { readFile } from "node:fs/promises";
import { execFile } from "node:child_process";
import { randomUUID } from "node:crypto";
import { join } from "node:path";
import { fileURLToPath } from "node:url";

const chunkSize = 384 * 1024;
const maxEncoded = 7 * 1024 * 1024;
const helper = new URL("./capture.ps1", import.meta.url);
const source = fileURLToPath(new URL("./capture.cs", import.meta.url));
const errorCodes = new Set(["foreground", "minimize", "desktop", "tooLarge", "helper"]);

export default () => {
  let current;
  return {
    async startCapture(params) {
      if (process.platform !== "win32") return { error: "unsupported" };
      if (current && (current.state === "pending" || Date.now() < current.expires)) return { error: "busy" };
      const script = await readFile(helper, "utf8").catch(() => null);
      if (!script) return { error: "helper" };
      if (current && (current.state === "pending" || Date.now() < current.expires)) return { error: "busy" };
      const job = { token: randomUUID(), state: "pending", expires: 0 };
      current = job;
      const shell = join(process.env.SystemRoot || "C:\\Windows", "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
      const command = Buffer.from(script, "utf16le").toString("base64");
      try {
        const child = execFile(shell, [
          "-NoLogo", "-NoProfile", "-NonInteractive", "-STA", "-WindowStyle", "Hidden", "-EncodedCommand", command,
        ], {
          windowsHide: true,
          maxBuffer: 8 * 1024 * 1024,
          env: { ...process.env, CODEXPP_CAPTURE_SOURCE: source, CODEXPP_CAPTURE_HIDE: params?.hide === true ? "1" : "0" },
        }, (failure, stdout) => {
          const output = failure ? "" : stdout.trim();
          const delimiter = output.indexOf(":");
          const marker = delimiter < 0 ? output : output.slice(0, delimiter);
          const data = delimiter < 0 ? "" : output.slice(delimiter + 1);
          if (job.released || marker === "cancelled") {
            job.state = "cancelled";
          } else if ((marker === "png" || marker === "jpeg") && data.length <= maxEncoded && /^[A-Za-z0-9+/]+={0,2}$/.test(data)) {
            job.state = "ready";
            job.data = data;
            job.mime = "image/" + marker;
          } else {
            job.state = "error";
            job.error = marker === "error" && errorCodes.has(data) ? data : "helper";
          }
          job.expires = Date.now() + 100000;
          const expire = setTimeout(() => {
            job.data = undefined;
            if (current === job) current = undefined;
          }, 100000);
          expire.unref();
        });
        // The native process gets time to restore the window even when the renderer reloads.
        child.unref();
      } catch {
        current = undefined;
        return { error: "helper" };
      }
      return { token: job.token };
    },
    captureStatus({ token } = {}) {
      if (!current || current.token !== token || current.released) return { error: "expired" };
      if (current.state === "ready") return {
        state: "ready", mime: current.mime, chunks: Math.ceil(current.data.length / chunkSize),
      };
      return { state: current.state, error: current.error };
    },
    captureChunk({ token, index } = {}) {
      if (!current || current.token !== token || current.state !== "ready" || !Number.isSafeInteger(index) ||
          index < 0 || index > 23 || index * chunkSize >= current.data.length) return { error: "expired" };
      return { data: current.data.slice(index * chunkSize, (index + 1) * chunkSize) };
    },
    releaseCapture({ token } = {}) {
      if (current && current.token === token) {
        current.data = undefined;
        current.released = true;
        if (current.state !== "pending") current = undefined;
      }
      return true;
    },
  };
};
