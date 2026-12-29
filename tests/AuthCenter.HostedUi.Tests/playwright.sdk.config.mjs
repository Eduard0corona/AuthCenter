import { execFileSync } from "node:child_process";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import { defineConfig } from "@playwright/test";

// The whole journey of an outside company: it registers its application in the panel and people enter
// it, with the sample of the .NET SDK. The same server as playwright.config.mjs, on HTTPS, which the
// SDK requires, with a certificate of its own that only the sample is told to trust.
process.env.HOSTED_UI_BASE_URL = "https://localhost:5073";
process.env.HOSTED_UI_DNS_PORT ??= "5075";
process.env.HOSTED_UI_CERTIFICATE_DIR ??= certificateDirectory();
const { default: hosted } = await import("./playwright.config.mjs");
const [dns, server] = hosted.webServer;

/** The certificate of localhost and its key, made with OpenSSL by the runner and deleted when it ends. */
function certificateDirectory() {
  const directory = mkdtempSync(path.join(tmpdir(), "authcenter-https-"));
  process.on("exit", () => rmSync(directory, { recursive: true, force: true }));
  execFileSync("openssl", [
    "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", path.join(directory, "key.pem"), "-out", path.join(directory, "certificate.pem"),
    "-days", "2", "-subj", "/CN=localhost", "-addext", "subjectAltName=DNS:localhost"
  ], { stdio: "ignore" });
  return directory;
}

export default defineConfig({
  ...hosted,
  testDir: "./sdk",
  timeout: 120_000,
  // No trace: it would keep the secret of the application.
  use: { ...hosted.use, ignoreHTTPSErrors: true, trace: "off", actionTimeout: 15_000, navigationTimeout: 30_000 },
  webServer: [dns, {
    ...server,
    ignoreHTTPSErrors: true,
    env: {
      ...server.env,
      Kestrel__Certificates__Default__Path: path.join(process.env.HOSTED_UI_CERTIFICATE_DIR, "certificate.pem"),
      Kestrel__Certificates__Default__KeyPath: path.join(process.env.HOSTED_UI_CERTIFICATE_DIR, "key.pem")
    }
  }]
});
