import { execFileSync } from "node:child_process";
import { generateKeyPairSync, randomBytes } from "node:crypto";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { defineConfig, devices } from "@playwright/test";

// End-to-end tests of the hosted pages (login, portal, emailed links) against the real API,
// started from the Release build with a throwaway SQL Server database, emails written to a pickup
// directory and a DNS where the tests publish records (dns.mjs). Requires
// AUTHCENTER_RELATIONAL_TEST_CONNECTION (a server, no database).
const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
// playwright.sdk.config.mjs gives its own address.
const baseURL = process.env.HOSTED_UI_BASE_URL ?? `http://localhost:${process.env.HOSTED_UI_PORT ?? 5071}`;
const connection = process.env.AUTHCENTER_RELATIONAL_TEST_CONNECTION;
if (!connection) throw new Error("Set AUTHCENTER_RELATIONAL_TEST_CONNECTION to a SQL Server (without a database) to run the hosted UI end-to-end tests.");

// Generated once by the runner; the workers inherit them through the environment.
process.env.HOSTED_UI_BASE_URL = baseURL;
process.env.HOSTED_UI_DNS_PORT ??= "5072";
process.env.HOSTED_UI_MAIL_DIR ??= mkdtempSync(path.join(tmpdir(), "authcenter-mail-"));
process.env.HOSTED_UI_DATABASE ??= `AuthCenter_HostedUi_${randomBytes(6).toString("hex")}`;
process.env.HOSTED_UI_ADMIN_EMAIL ??= "hosted-ui-admin@authcenter.test";
process.env.HOSTED_UI_ADMIN_PASSWORD ??= `Adm1n-${randomBytes(12).toString("base64url")}`;
process.env.HOSTED_UI_SIGNING_KEY ??= generateKeyPairSync("rsa", {
  modulusLength: 2048,
  privateKeyEncoding: { type: "pkcs8", format: "pem" },
  publicKeyEncoding: { type: "spki", format: "pem" }
}).privateKey;

process.env.HOSTED_UI_SAML_PASSWORD ??= randomBytes(12).toString("base64url");
process.env.HOSTED_UI_SAML_CERTIFICATE ??= samlCertificate(process.env.HOSTED_UI_SAML_PASSWORD);

const executablePath = process.env.HOSTED_UI_CHROMIUM || undefined;

/** The PKCS#12 certificate AuthCenter signs its SAML assertions with, made with OpenSSL. */
function samlCertificate(password) {
  const directory = mkdtempSync(path.join(tmpdir(), "authcenter-saml-"));
  const key = path.join(directory, "key.pem");
  const certificate = path.join(directory, "certificate.pem");
  const pkcs12 = path.join(directory, "certificate.pfx");
  try {
    execFileSync("openssl", ["req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", key, "-out", certificate, "-days", "2", "-subj", "/CN=AuthCenter hosted UI tests"], { stdio: "ignore" });
    execFileSync("openssl", ["pkcs12", "-export", "-inkey", key, "-in", certificate, "-out", pkcs12, "-passout", `pass:${password}`], { stdio: "ignore" });
    return readFileSync(pkcs12).toString("base64");
  } finally {
    rmSync(directory, { recursive: true, force: true });
  }
}

export default defineConfig({
  testDir: "./e2e",
  testMatch: "*.spec.mjs",
  timeout: 60_000,
  expect: { timeout: 15_000 },
  fullyParallel: true,
  workers: process.env.CI ? 2 : 4,
  retries: 0,
  reporter: process.env.CI ? [["line"], ["html", { open: "never", outputFolder: "playwright-report" }]] : [["line"]],
  outputDir: process.env.HOSTED_UI_OUTPUT_DIR ?? "test-results",
  use: {
    baseURL,
    locale: "es-ES",
    trace: "retain-on-failure",
    launchOptions: executablePath ? { executablePath } : {}
  },
  projects: [{ name: "chromium", use: { ...devices["Desktop Chrome"], launchOptions: executablePath ? { executablePath } : {} } }],
  webServer: [{
    command: `node "${path.join(root, "tests/AuthCenter.HostedUi.Tests/dns.mjs")}" ${process.env.HOSTED_UI_DNS_PORT}`,
    url: `http://127.0.0.1:${process.env.HOSTED_UI_DNS_PORT}/records`,
    reuseExistingServer: false
  }, {
    command: `dotnet run --project "${path.join(root, "src/AuthCenter.Api/AuthCenter.Api.csproj")}" --configuration Release --no-build --no-launch-profile --urls ${baseURL}`,
    url: `${baseURL}/health/live`,
    timeout: 240_000,
    reuseExistingServer: false,
    stdout: process.env.HOSTED_UI_SERVER_LOG ? "pipe" : "ignore",
    stderr: "pipe",
    env: {
      ASPNETCORE_ENVIRONMENT: "Development",
      ConnectionStrings__DefaultConnection: `${connection};Database=${process.env.HOSTED_UI_DATABASE};MultipleActiveResultSets=true`,
      Database__MigrateOnStartup: "true",
      Database__SeedOnStartup: "true",
      Seed__AdminEmail: process.env.HOSTED_UI_ADMIN_EMAIL,
      Seed__AdminPassword: process.env.HOSTED_UI_ADMIN_PASSWORD,
      Seed__AdminFullName: "Hosted UI Admin",
      Jwt__RsaPrivateKeyPem: process.env.HOSTED_UI_SIGNING_KEY,
      Jwt__Issuer: baseURL,
      Oidc__PublicOrigin: baseURL,
      Mfa__EncryptionKey: randomBytes(32).toString("base64"),
      Saml__SigningCertificateBase64: process.env.HOSTED_UI_SAML_CERTIFICATE,
      Saml__SigningCertificatePassword: process.env.HOSTED_UI_SAML_PASSWORD,
      Email__DevelopmentPickupDirectory: process.env.HOSTED_UI_MAIL_DIR,
      ActionLinks__DefaultBaseUrl: baseURL,
      ActionLinks__ApplicationBaseUrls__AUTHCENTER: baseURL,
      Passkeys__RelyingPartyId: "localhost",
      Passkeys__AllowedOrigins__0: baseURL,
      // Off by default everywhere else. Nothing reads the documents; the panel only links to them.
      Organizations__Enabled: "true",
      Organizations__TermsVersion: "e2e-1",
      Organizations__TermsUrl: "https://terms.e2e.test/service",
      Organizations__DataProcessingUrl: "https://terms.e2e.test/data-processing",
      Organizations__AdministratorEmail: "administrator@e2e.test",
      Organizations__SignOnEnabled: "true",
      Organizations__DnsServers__0: `127.0.0.1:${process.env.HOSTED_UI_DNS_PORT}`,
      RateLimiting__Enabled: "false",
      RateLimiting__DistributedEnabled: "false",
      Logging__LogLevel__Default: "Warning",
      Serilog__MinimumLevel__Default: "Warning"
    }
  }]
});
