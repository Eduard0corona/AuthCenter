import { createHash, randomBytes } from "node:crypto";
import { readdir, readFile } from "node:fs/promises";
import path from "node:path";
import AxeBuilder from "@axe-core/playwright";
import { expect } from "@playwright/test";
import { totp } from "./totp.mjs";

export const baseURL = process.env.HOSTED_UI_BASE_URL;
const mailDirectory = process.env.HOSTED_UI_MAIL_DIR;
const admin = { email: process.env.HOSTED_UI_ADMIN_EMAIL, password: process.env.HOSTED_UI_ADMIN_PASSWORD };

// As long as they may be, and with nowhere to break the line.
export const LONG_NAME = `Reservas y pedidos del restaurante ${"W".repeat(65)}`;
export const LONG_ORGANIZATION = `Comercializadora ${"Ñ".repeat(60)} S.A. de C.V.`;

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

/** The same for a step that the test needs: a refusal ends it there, saying which. */
export async function required(request, method, url, options) {
  const result = await call(request, method, url, options);
  if (!result.ok) throw new Error(`${method} ${url} returned ${result.status}: ${JSON.stringify(result.body)}`);
  return result.data;
}

export async function adminToken(request) {
  const auth = await required(request, "POST", "/api/auth/login", {
    data: { ...admin, applicationCode: "AUTHCENTER" }
  });
  return auth.accessToken;
}

/** An application with open self-registration for the test's users, unless another mode is given. */
export async function createApplication(request, token, { requireMfa = false, magicLink = false, password = true, confirmEmail = false, registrationMode = "Open" } = {}) {
  const code = `E2E${randomBytes(4).toString("hex").toUpperCase()}`;
  const application = await required(request, "POST", "/api/applications", {
    token,
    data: {
      code,
      name: `Aplicación ${code}`,
      registrationMode,
      allowPasswordLogin: password,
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
export async function createPerson(request, token, fullName = "Ana Prueba", email = newEmail()) {
  const person = { email, password: newPassword(), fullName };
  const { id } = await required(request, "POST", "/api/users", { token, data: person });
  return { id, ...person };
}

/**
 * A browser application of a new organization, open to everybody unless told otherwise, at this server
 * unless given another address and with its callback at /callback, registered through the API of the
 * panel by an administrator of its own.
 */
export async function createExternalApplication(playwright, token, { name = `Tienda ${randomBytes(4).toString("hex")}`, organization = `Acme ${randomBytes(4).toString("hex")}`, entry = "Open", url = baseURL } = {}) {
  const panel = await playwright.request.newContext({ baseURL });
  try {
    const { email, password } = await createPerson(panel, token);
    const step = (url, data, csrf) => required(panel, "POST", url, { data, headers: csrf ? { "X-AuthCenter-CSRF": csrf } : {} });
    const offer = await step("/ui-api/session/login", { email, password, applicationCode: "AUTHCENTER_ORGANIZATIONS" });
    const { enrollmentToken } = await step("/ui-api/session/join", { joinToken: offer.joinToken });
    const { secretBase32 } = await step("/ui-api/session/mfa/enrollment/start", { enrollmentToken });
    const { csrfToken } = await step("/ui-api/session/mfa/enrollment/complete", { enrollmentToken, totpCode: await totp(secretBase32) });
    const { id } = await step("/api/organizations", { name: organization, acceptedTermsVersion: "e2e-1" }, csrfToken);
    const { application } = await step(`/api/organizations/${id}/applications`, { name, type: "Browser", url }, csrfToken);
    await required(panel, "PUT", `/api/organizations/${id}/applications/${application.id}/access`, {
      data: { entry, allowPassword: true, version: application.version }, headers: { "X-AuthCenter-CSRF": csrfToken }
    });
    return {
      id: application.id, name, organization, clientId: application.clientId, redirectUri: application.redirectUris[0],
      postLogoutRedirectUri: application.postLogoutRedirectUris[0], maxPeople: application.maxPeopleInTesting,
      // The session of its administrator, for promote().
      panel: { organizationId: id, password, csrfToken, storageState: await panel.storageState() }
    };
  } finally { await panel.dispose(); }
}

/** Publishes a TXT record in the DNS of the tests, which the server asks about the domains. */
export async function publishRecord(name, value) {
  const response = await fetch(`http://127.0.0.1:${process.env.HOSTED_UI_DNS_PORT}/records`, { method: "PUT", body: JSON.stringify({ name, value }) });
  if (!response.ok) throw new Error(`The record of ${name} was not published: ${response.status}`);
}

/** The organization proves the domain. The step makes a request of its panel. */
export async function proveDomain(step, organization, domain) {
  const added = await step("POST", `${organization}/domains`, { name: domain });
  await publishRecord(added.recordName, added.recordValue);
  await step("POST", `${organization}/domains/${added.id}/check`);
}

/** The organization of createExternalApplication() proves the domain, which covers the application, and takes the application to production. */
export async function promote(playwright, { id, panel: { organizationId, password, csrfToken, storageState } }, domain) {
  const panel = await playwright.request.newContext({ baseURL, storageState });
  try {
    const step = (method, url, data, headers) => required(panel, method, url, { data, headers: { "X-AuthCenter-CSRF": csrfToken, ...headers } });
    const organization = `/api/organizations/${organizationId}`;
    await proveDomain(step, organization, domain);
    const { connectionVersion, version } = await step("GET", `${organization}/applications/${id}`);
    const { proofToken } = await step("POST", "/api/auth/reauth/password", { password, purpose: "organization.application.promote" });
    await step("POST", `${organization}/applications/${id}/promote`, { connectionVersion, version }, { "X-AuthCenter-Reauthentication": proofToken });
  } finally { await panel.dispose(); }
}

/** The panel of createExternalApplication(), for invite(). Whoever opens it disposes of it. */
export function openPanel(playwright, { panel: { storageState } }) {
  return playwright.request.newContext({ baseURL, storageState });
}

async function change(panel, { id, panel: { organizationId } }, what, data) {
  const { csrfToken } = await required(panel, "GET", "/ui-api/session");
  await required(panel, "PUT", `/api/organizations/${organizationId}/applications/${id}/${what}`, { data, headers: { "X-AuthCenter-CSRF": csrfToken } });
}

/** How people sign in to the application from now on: what is left out is off. */
export const changeAccess = (panel, app, access) => change(panel, app, "access", access);

/** How its sign-in looks, with the colours that it is created with. */
export const changeAppearance = (panel, app, appearance) =>
  change(panel, app, "appearance", { name: app.name, primaryColor: "#2563EB", backgroundColor: "#F8FAFC", ...appearance });

/**
 * Invites to an application, with a role of it or without one, or to the team, as Administrator or Reader,
 * for which the password of whoever has the panel open proves that it is them. Answers the link of the email.
 */
export async function invite(panel, organizationId, { applicationId, email, role, password }) {
  const { csrfToken } = await required(panel, "GET", "/ui-api/session");
  const headers = { "X-AuthCenter-CSRF": csrfToken };
  const organization = `/api/organizations/${organizationId}`;
  if (applicationId) await required(panel, "POST", `${organization}/applications/${applicationId}/invitations`, { data: { email, roleId: role }, headers });
  else {
    const { proofToken } = await required(panel, "POST", "/api/auth/reauth/password", { data: { password, purpose: "organization.member.change" }, headers });
    await required(panel, "POST", `${organization}/invitations`, { data: { email, role: role ?? "Reader" }, headers: { ...headers, "X-AuthCenter-Reauthentication": proofToken } });
  }
  return linkIn(await waitForMail(email, "Access governance"));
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

// --- Simulated answers ----------------------------------------------------------------------------

/**
 * Simulates what the server answers to that address until the test calls what this returns; from then on, the server
 * answers. The route is never taken away: with the last one Playwright stops intercepting, and a request that starts at
 * that moment is lost, which leaves the page waiting for ever. For the same reason, no test uses `times` nor `unroute`.
 */
export async function routeUntilTold(page, url, handler) {
  let isOver = false;
  await page.route(url, route => isOver ? route.fallback() : handler(route));
  return () => { isOver = true; };
}

/** The same for the first request only. */
export async function routeOnce(page, url, handler) {
  let isUsed = false;
  await page.route(url, route => {
    if (isUsed) return route.fallback();
    isUsed = true;
    return handler(route);
  });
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

export async function fillCredentials(page, { email, password }) {
  await page.locator("#email").fill(email);
  await page.locator("#password").fill(password);
  await page.getByRole("button", { name: "Continuar", exact: true }).click();
}

export async function signInWithPassword(page, person, path = "/login") {
  await page.goto(path);
  await fillCredentials(page, person);
}

/** Somebody without an account creates one from the sign-in that is open, confirms the address and signs in. */
export async function signUp(page, { email, password, fullName }) {
  await page.getByRole("button", { name: "Crear cuenta" }).click();
  await page.getByLabel("Nombre completo").fill(fullName);
  await page.locator("#register-email").fill(email);
  await page.locator("#register-password").fill(password);
  await page.locator("#register-confirm").fill(password);
  await page.getByRole("button", { name: "Crear cuenta", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Revisa tu correo" })).toBeVisible();

  await page.goto(linkIn(await waitForMail(email, "Email confirmation")));
  await confirmWithPassword(page, password);
  // The panel asks for more than the password, so its sign-in starts again.
  await page.getByRole("link", { name: "Continuar e iniciar sesión" }).click();
  await fillCredentials(page, { email, password });
}

/** On the page of the link that confirms an address, in a browser where nobody is signed in to its account. */
export async function confirmWithPassword(page, password) {
  await page.locator("#current-password").fill(password);
  await page.getByRole("button", { name: "Confirmar correo" }).click();
}

/** Confirms the address of a self-registered user, as its page does. */
export async function confirmAddress(request, { email, password }) {
  const token = new URL(linkIn(await waitForMail(email, "Email confirmation"))).searchParams.get("token");
  await required(request, "POST", "/api/auth/confirm-email", { data: { email, token, password } });
}

/** On the page of an emailed link. */
export async function choosePassword(page, password) {
  await page.locator("#new-password").fill(password);
  await page.locator("#confirm-password").fill(password);
  await page.getByRole("button", { name: "Guardar contraseña" }).click();
}

/** axe and nothing out of the page, on a phone and on a desktop. */
export async function expectAccessible(page) {
  for (const viewport of [{ width: 390, height: 844 }, { width: 1440, height: 900 }]) {
    await page.setViewportSize(viewport);
    const { violations } = await new AxeBuilder({ page }).options({ rules: { "target-size": { enabled: true } } }).analyze();
    expect(violations.map(violation => `${viewport.width} · ${violation.id}: ${violation.nodes.map(node => node.target.join(" ")).join(", ")}`)).toEqual([]);
    expect(await page.evaluate(() => document.documentElement.scrollWidth), `width at ${viewport.width}`).toBeLessThanOrEqual(viewport.width);
  }
}

/** The end of a paragraph, seen on the screen character after character. */
export async function expectInOrder(locator, end) {
  const seen = await locator.evaluate((paragraph, length) => {
    const characters = [];
    const texts = document.createTreeWalker(paragraph, NodeFilter.SHOW_TEXT);
    while (texts.nextNode()) for (let at = 0; at < texts.currentNode.length; at++) {
      const range = document.createRange();
      range.setStart(texts.currentNode, at);
      range.setEnd(texts.currentNode, at + 1);
      const { top, left } = range.getBoundingClientRect();
      characters.push({ character: range.toString(), top: Math.round(top), left });
    }
    return characters.slice(-length).sort((one, other) => one.top - other.top || one.left - other.left).map(({ character }) => character).join("");
  }, end.length);
  expect(seen).toBe(end);
}

/** Signs another user in from a second tab of the same browser: the page, which has to be ready, keeps what it had loaded. */
export async function signInInSecondTab(page, { email, password }, applicationCode) {
  const csrf = (await page.context().cookies()).find(cookie => cookie.name === "__Host-AuthCenter.Csrf");
  const session = await required(page.request, "POST", "/ui-api/session/login", {
    data: { email, password, applicationCode },
    headers: csrf ? { "X-AuthCenter-CSRF": csrf.value } : {}
  });
  expect(session.user.email).toBe(email);
}

/**
 * Signs out from a second tab of the same browser. The page of the first one has to be ready: it reads
 * the session as it opens, and each reading replaces the CSRF cookie that this one has to match.
 */
export async function signOutInSecondTab(page) {
  const { csrfToken } = await required(page.request, "GET", "/ui-api/session");
  await required(page.request, "POST", "/ui-api/session/logout", { headers: { "X-AuthCenter-CSRF": csrfToken } });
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

// --- The organizations panel and its section of the console ---------------------------------------

/** The second factor that the panel requires, for whoever has none yet, and where the sign-in goes on. Answers its secret, for the next codes. */
export async function enrollSecondFactor(page, next = /\/empresas\//) {
  await expect(page.getByRole("heading", { name: "Activa la verificación en dos pasos" })).toBeVisible();
  await page.getByText("¿No puedes escanearlo? Escribe la clave").click();
  const secret = await page.locator("#totp-secret").textContent();
  await page.locator("#totp-code").fill(await totp(secret));
  await page.getByRole("button", { name: "Activar y continuar" }).click();
  await page.getByLabel("Guardé mis códigos en un lugar seguro").check();
  await page.getByRole("button", { name: "Continuar", exact: true }).click();
  await expect(page).toHaveURL(url => next.test(url.pathname));
  return secret;
}

export async function createOrganization(page, name) {
  await page.getByLabel("Nombre de la empresa").fill(name);
  await page.getByRole("checkbox", { name: /Acepto los términos del servicio/ }).check();
  await page.getByRole("button", { name: "Crear empresa" }).click();
  await expect(page.getByRole("heading", { level: 1, name })).toBeVisible();
}

/** The page of the organization in the console, found by its name, in a browser where nobody is signed in. */
export async function openInConsole(page, name) {
  await signInWithPassword(page, admin, "/login?application=AUTHCENTER&return_url=%2Fadmin-v2%2Forganizations");
  await page.getByLabel("Buscar").fill(name);
  await page.getByRole("link", { name: `Abrir ${name}` }).click();
  await expect(page.getByRole("heading", { level: 1, name })).toBeVisible();
  return page;
}

export async function changeInConsole(page, action, confirm, { email, reason }) {
  await page.getByRole("button", { name: action, exact: true }).click();
  const dialog = page.getByRole("dialog");
  if (email) await dialog.getByLabel("Correo de la persona").fill(email);
  await dialog.getByLabel("Motivo").fill(reason);
  await dialog.getByLabel("Tu contraseña actual").fill(admin.password);
  await dialog.getByRole("button", { name: confirm, exact: true }).click();
  await expect(dialog).toBeHidden();
}
