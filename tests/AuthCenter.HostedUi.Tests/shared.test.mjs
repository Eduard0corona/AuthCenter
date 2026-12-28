import test from "node:test";
import assert from "node:assert/strict";
import { api, safeLocalPath, setCsrf } from "../../src/AuthCenter.Api/wwwroot/assets/shared.js";

const origin = "https://identity.example.test";

test("local paths are preserved with query and fragment", () => {
  assert.equal(safeLocalPath("/portal", origin, "/fallback"), "/portal");
  assert.equal(safeLocalPath("/admin-v2/users?page=2#top", origin, "/fallback"), "/admin-v2/users?page=2#top");
});

test("external, protocol-relative and backslash paths fall back", () => {
  for (const value of [
    "https://evil.example/",
    "//evil.example",
    "/\\evil.example",
    "/\\/evil.example",
    "\\\\evil.example",
    "/\tevil",
    "javascript:alert(1)",
    "",
    null,
    undefined
  ]) {
    assert.equal(safeLocalPath(value, origin, "/fallback"), "/fallback", String(value));
  }
});

test("a refusal carries the server's code and details, which are empty when it sends none", async t => {
  const refusals = [
    { success: false, errorCode: "SOLE_ORGANIZATION_ADMINISTRATOR", message: "Appoint another first.", details: ["Acme", "Birch"] },
    { success: false, errorCode: "INVALID_CREDENTIALS", message: "Wrong password." }
  ];
  t.mock.method(globalThis, "fetch", async () =>
    new Response(JSON.stringify(refusals.shift()), { status: 409, headers: { "Content-Type": "application/json" } }));

  await assert.rejects(api("/api/auth/account", { method: "DELETE" }), { code: "SOLE_ORGANIZATION_ADMINISTRATOR", status: 409, details: ["Acme", "Birch"] });
  await assert.rejects(api("/api/auth/account", { method: "DELETE" }), { code: "INVALID_CREDENTIALS", details: [] });
});

// The API's double submit: reading the session replaces the cookie's token, and an unsafe request
// must send the current one. Another tab rotates it by reading the session too.
function csrfServer(t, { signedIn = true, alwaysReject = false, userId = "ana" } = {}) {
  const server = { token: "token-0", reads: 0, sent: [], handled: [] };
  const reply = (status, body) => new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/json" } });
  t.mock.method(globalThis, "fetch", async (path, options = {}) => {
    if (path === "/ui-api/session") {
      if (!signedIn) return reply(401, { success: false, errorCode: "UNAUTHORIZED" });
      server.token = `token-${++server.reads}`;
      return reply(200, { success: true, data: { user: { id: userId }, csrfToken: server.token } });
    }
    const header = new Headers(options.headers).get("X-AuthCenter-CSRF");
    server.sent.push(header);
    if (alwaysReject || header !== server.token)
      return reply(400, { success: false, errorCode: "INVALID_CSRF_TOKEN", message: "A valid same-origin CSRF token is required." });
    server.handled.push(options.body);
    return reply(200, { success: true, data: { done: true } });
  });
  t.after(() => setCsrf(""));
  return server;
}

const post = body => api("/api/auth/forgot-password", { method: "POST", body });

test("a request is repeated once with a fresh token after another tab replaced it", async t => {
  const server = csrfServer(t);
  setCsrf("token-0", "ana");
  server.token = "replaced-by-another-tab";

  assert.deepEqual(await post("one"), { done: true });
  assert.deepEqual(server.sent, ["token-0", "token-1"]);
  assert.deepEqual(server.handled, ["one"]);

  // The renewed token is kept for the next request.
  await post("two");
  assert.equal(server.reads, 1);
});

test("a page opened without a session only repeats what does not depend on the session", async t => {
  const server = csrfServer(t);
  setCsrf("");

  // Signing out, for instance, would end the session of whoever signed in from another tab.
  await assert.rejects(post("one"), { code: "SESSION_CHANGED" });
  assert.deepEqual(server.handled, []);

  await api("/api/auth/forgot-password", { method: "POST", anyUser: true, body: "address" });
  assert.deepEqual(server.handled, ["address"]);
  await assert.rejects(post("two"), { code: "SESSION_CHANGED" });
  assert.deepEqual(server.handled, ["address"]);
});

test("requests that fail together share one renewal", async t => {
  const server = csrfServer(t);
  setCsrf("stale", "ana");

  await Promise.all([post("one"), post("two")]);
  assert.equal(server.reads, 1);
  assert.deepEqual(server.handled.sort(), ["one", "two"]);
});

test("a token that is still rejected after the renewal is reported, not retried again", async t => {
  const server = csrfServer(t, { alwaysReject: true });
  setCsrf("stale", "ana");
  await assert.rejects(post("one"), { code: "INVALID_CSRF_TOKEN", status: 400 });
  assert.equal(server.sent.length, 2);
});

test("without a session to renew the token from, the original error is reported", async t => {
  const server = csrfServer(t, { signedIn: false });
  setCsrf("stale", "ana");
  await assert.rejects(post("one"), { code: "INVALID_CSRF_TOKEN", status: 400 });
  assert.equal(server.sent.length, 1);
});

test("a request is never repeated on the account of somebody else who signed in from another tab", async t => {
  const server = csrfServer(t, { userId: "eva" });
  setCsrf("token-0", "ana");
  server.token = "issued-to-eva";

  await assert.rejects(post("one"), { code: "SESSION_CHANGED" });
  // Asking again changes nothing: the page still belongs to the user it was loaded with.
  await assert.rejects(post("two"), { code: "SESSION_CHANGED" });
  assert.deepEqual(server.handled, []);
});

test("a page that does not know whose token it holds never repeats a request", async t => {
  // An older cached copy of a page's script calls setCsrf without the user.
  const server = csrfServer(t);
  setCsrf("stale");

  await assert.rejects(post("one"), { code: "SESSION_CHANGED" });
  assert.deepEqual(server.handled, []);
});

test("a request that does not act on the signed-in account is repeated whoever signed in", async t => {
  const server = csrfServer(t, { userId: "eva" });
  setCsrf("stale", "ana");

  await api("/api/auth/reset-password", { method: "POST", anyUser: true, body: "link" });
  assert.deepEqual(server.handled, ["link"]);
  // The page itself still belongs to the user it was loaded with.
  await assert.rejects(post("one"), { code: "SESSION_CHANGED" });
  assert.deepEqual(server.handled, ["link"]);
});
