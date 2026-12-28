import { createHash, randomBytes } from "node:crypto";
import { readdir, readFile } from "node:fs/promises";
import path from "node:path";
import { expect } from "@playwright/test";
import { totp } from "./totp.mjs";

export const baseURL = process.env.HOSTED_UI_BASE_URL;
const mailDirectory = process.env.HOSTED_UI_MAIL_DIR;

// --- API helpers (administration and setup) -----------------------------------------------

export async function call(request, method, url, { token, data, headers } = {}) {
  const response = await request.fetch(url, {
    method,
    data,
    headers: { ...(token ? { Authorization: `Bearer ${token}` } : {}), ...headers }
  });
  const body = await response.json().catch(() => null);
  return { ok: response.ok(), status: response.status(), body, data: body?.data ?? body };
}

async function required(request, method, url, options) {
  const result = await call(request, method, url, options);
  if (!result.ok) throw new Error(`${method} ${url} returned ${result.status}: ${JSON.stringify(result.body)}`);
  return result.data;
}

export async function adminToken(request) {
  const auth = await required(request, "POST", "/api/auth/login", {
    data: { email: process.env.HOSTED_UI_ADMIN_EMAIL, password: process.env.HOSTED_UI_ADMIN_PASSWORD, applicationCode: "AUTHCENTER" }
  });
  return auth.accessToken;
}

/** An application with open self-registration for the test's users, unless another mode is given. */
export async function createApplication(request, token, { requireMfa = false, magicLink = false, confirmEmail = false, registrationMode = "Open" } = {}) {
  const code = `E2E${randomBytes(4).toString("hex").toUpperCase()}`;
  const application = await required(request, "POST", "/api/applications", {
    token,
    data: {
      code,
      name: `Aplicación ${code}`,
      registrationMode,
      allowPasswordLogin: true,
      allowMagicLink: magicLink,
      requireMfa,
      requireEmailConfirmation: confirmEmail
    }
  });
  return { id: application.id, code };
}

export function newPassword() {
  return `Clave-${randomBytes(9).toString("base64url")}-9aZ`;
}

export function newEmail(prefix = "user") {
  return `${prefix}-${randomBytes(6).toString("hex")}@e2e.test`;
}

/**
 * A self-registered user. An application that requires a second factor answers the registration
 * with the enrollment still to do, which the hosted login guides at the first sign-in.
 */
export async function registerUser(request, applicationCode, { email = newEmail(), password = newPassword(), fullName = "Ana Prueba" } = {}) {
  const result = await call(request, "POST", "/api/auth/register", { data: { fullName, email, password, applicationCode } });
  if (!result.ok && !["MFA_SETUP_REQUIRED", "EMAIL_CONFIRMATION_REQUIRED"].includes(result.body?.errorCode))
    throw new Error(`Registration failed: ${result.status} ${JSON.stringify(result.body)}`);
  return { email, password, fullName };
}

/** A public OAuth client of the application whose login is the hosted page. */
export async function createClient(request, token, applicationId, { autoConsent = true } = {}) {
  const clientId = `e2e-${randomBytes(5).toString("hex")}`;
  const redirectUri = `${baseURL}/e2e-callback`;
  await required(request, "POST", "/api/oauth/clients", {
    token,
    data: {
      applicationSystemId: applicationId,
      clientId,
      displayName: "Cliente E2E",
      clientType: 1,
      redirectUris: [redirectUri],
      allowedScopes: ["openid", "profile", "email"],
      grantTypes: ["authorization_code"],
      loginUrl: `${baseURL}/login`,
      requirePkce: true,
      autoConsent
    }
  });
  return { clientId, redirectUri };
}

/** What the application asks for, and what it needs afterwards to exchange the code. */
export function authorizationRequest({ clientId, redirectUri }) {
  const verifier = randomBytes(32).toString("base64url");
  const query = new URLSearchParams({
    response_type: "code",
    client_id: clientId,
    redirect_uri: redirectUri,
    scope: "openid profile email",
    state: randomBytes(8).toString("hex"),
    nonce: randomBytes(8).toString("hex"),
    code_challenge: createHash("sha256").update(verifier).digest("base64url"),
    code_challenge_method: "S256"
  });
  return { url: `/oauth/authorize?${query}`, verifier };
}

export function authorizeUrl(client) {
  return authorizationRequest(client).url;
}

/** The ID token that the application gets with the code: from its own site, so without the browser's cookies. */
export async function exchangeForIdToken(request, { clientId, redirectUri }, code, verifier) {
  const response = await request.post("/oauth/token", {
    form: { grant_type: "authorization_code", client_id: clientId, code, redirect_uri: redirectUri, code_verifier: verifier }
  });
  const tokens = await response.json();
  if (!response.ok()) throw new Error(`The code was not exchanged: ${JSON.stringify(tokens)}`);
  return tokens.id_token;
}

/** Where the application sends the browser to sign out, with its ID token or without. */
export function logoutUrl({ clientId, postLogoutRedirectUri }, idToken) {
  const query = new URLSearchParams({ client_id: clientId });
  if (postLogoutRedirectUri) { query.set("post_logout_redirect_uri", postLogoutRedirectUri); query.set("state", "bye"); }
  if (idToken) query.set("id_token_hint", idToken);
  return `/oauth/logout?${query}`;
}

/** An account with a confirmed email and no access to any application, created by the administrator. */
export async function createPerson(request, token, fullName = "Ana Prueba") {
  const person = { email: newEmail(), password: newPassword(), fullName };
  const { id } = await required(request, "POST", "/api/users", { token, data: person });
  return { id, ...person };
}

/**
 * A browser application of a new organization, open to everybody unless told otherwise and with its
 * callback at /callback, registered through the API of the panel by an administrator of its own.
 */
export async function createExternalApplication(playwright, token, { name = `Tienda ${randomBytes(4).toString("hex")}`, organization = `Acme ${randomBytes(4).toString("hex")}`, entry = "Open" } = {}) {
  const panel = await playwright.request.newContext({ baseURL });
  try {
    const { email, password } = await createPerson(panel, token);
    const step = (url, data, csrf) => required(panel, "POST", url, { data, headers: csrf ? { "X-AuthCenter-CSRF": csrf } : {} });
    const offer = await step("/ui-api/session/login", { email, password, applicationCode: "AUTHCENTER_ORGANIZATIONS" });
    const { enrollmentToken } = await step("/ui-api/session/join", { joinToken: offer.joinToken });
    const { secretBase32 } = await step("/ui-api/session/mfa/enrollment/start", { enrollmentToken });
    const { csrfToken } = await step("/ui-api/session/mfa/enrollment/complete", { enrollmentToken, totpCode: await totp(secretBase32) });
    const { id } = await step("/api/organizations", { name: organization, acceptedTermsVersion: "e2e-1" }, csrfToken);
    const { application } = await step(`/api/organizations/${id}/applications`, { name, type: "Browser", url: baseURL }, csrfToken);
    await required(panel, "PUT", `/api/organizations/${id}/applications/${application.id}`, {
      data: { name, entry, version: application.version }, headers: { "X-AuthCenter-CSRF": csrfToken }
    });
    return {
      id: application.id, name, organization, clientId: application.clientId, redirectUri: application.redirectUris[0],
      postLogoutRedirectUri: application.postLogoutRedirectUris[0], maxPeople: application.maxPeopleInTesting
    };
  } finally { await panel.dispose(); }
}

/** Somebody signs in to the external application and accepts, as the hosted login does, without its pages. */
export async function enterExternalApplication(playwright, person, application) {
  const browser = await playwright.request.newContext({ baseURL });
  try {
    const authorize = await browser.get(authorizeUrl(application), { maxRedirects: 0 });
    const interactionId = new URL(authorize.headers().location, baseURL).searchParams.get("interaction_id");
    const { applicationCode } = await required(browser, "GET", `/oauth/interactions/${interactionId}/context`);
    const { user, csrfToken } = await required(browser, "POST", "/ui-api/session/login", { data: { email: person.email, password: person.password, applicationCode } });
    const { redirectUrl } = await required(browser, "POST", "/oauth/authorize/complete", {
      data: { interactionId, consent: true, personId: user.id }, headers: { "X-AuthCenter-CSRF": csrfToken, "X-AuthCenter-UI": "1" }
    });
    expect(new URL(redirectUrl).searchParams.get("code")).toBeTruthy();
  } finally { await browser.dispose(); }
}

// --- Email pickup ---------------------------------------------------------------------------

const readMail = new Set();

/** The newest unread email of that purpose to that address (the API writes them as JSON files). */
export async function waitForMail(to, purpose, timeout = 30_000) {
  const deadline = Date.now() + timeout;
  while (Date.now() < deadline) {
    const files = (await readdir(mailDirectory).catch(() => [])).filter(file => file.endsWith(".json")).sort().reverse();
    for (const file of files) {
      if (readMail.has(file)) continue;
      let mail;
      try { mail = JSON.parse(await readFile(path.join(mailDirectory, file), "utf8")); }
      catch { continue; /* Still being written. */ }
      if (mail.to.toLowerCase() === to.toLowerCase() && mail.purpose === purpose) {
        readMail.add(file);
        return mail;
      }
    }
    await new Promise(resolve => setTimeout(resolve, 250));
  }
  throw new Error(`No "${purpose}" email reached ${to} within ${timeout} ms.`);
}

export function linkIn(mail) {
  const match = /href="([^"]+)"/.exec(mail.html);
  if (!match) throw new Error(`The "${mail.purpose}" email has no link.`);
  return match[1].replaceAll("&amp;", "&");
}

export function codeIn(mail) {
  const match = />\s*(\d{6})\s*</.exec(mail.html);
  if (!match) throw new Error(`The "${mail.purpose}" email has no code.`);
  return match[1];
}

// --- Browser helpers ------------------------------------------------------------------------------

/** A platform authenticator with user verification, so passkeys work without a real device. */
export async function addVirtualAuthenticator(page) {
  const session = await page.context().newCDPSession(page);
  await session.send("WebAuthn.enable");
  const { authenticatorId } = await session.send("WebAuthn.addVirtualAuthenticator", {
    options: { protocol: "ctap2", transport: "internal", hasResidentKey: true, hasUserVerification: true, isUserVerified: true, automaticPresenceSimulation: true }
  });
  return { session, authenticatorId };
}

export async function signInWithPassword(page, { email, password }, path = "/login") {
  await page.goto(path);
  await page.locator("#email").fill(email);
  await page.locator("#password").fill(password);
  await page.getByRole("button", { name: "Continuar", exact: true }).click();
}

/** Signs another user in from a second tab of the same browser: the page keeps what it had loaded. */
export async function signInInSecondTab(page, { email, password }, applicationCode) {
  const csrf = (await page.context().cookies()).find(cookie => cookie.name === "__Host-AuthCenter.Csrf");
  const session = await required(page.request, "POST", "/ui-api/session/login", {
    data: { email, password, applicationCode },
    headers: csrf ? { "X-AuthCenter-CSRF": csrf.value } : {}
  });
  expect(session.user.email).toBe(email);
}

export async function expectPortal(page, name = "Ana Prueba") {
  await expect(page).toHaveURL(/\/portal/);
  await expect(page.locator("#user-name")).toHaveText(name);
}

/** Signs out from the portal and waits for the login, so the next step starts without a session. */
export async function signOut(page) {
  await page.getByRole("button", { name: "Cerrar sesión" }).click();
  await page.waitForURL(url => url.pathname === "/login");
}

export function statusOf(page) {
  return page.locator("#status");
}
