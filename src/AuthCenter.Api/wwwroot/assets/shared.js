let csrfToken = "";
let sessionUserId = "";

// The CSRF token of the session this page acts for, and the user that session belongs to. Browsers
// cache each script on its own, so this export keeps working with older copies of the pages' scripts.
export function setCsrf(value, userId) {
  csrfToken = value || "";
  sessionUserId = userId || "";
}

// options.anyUser: the request acts on what it carries (credentials, an address, the token of a link
// or of a sign-in step) and not on the signed-in account, so it may be repeated whoever is signed in.
export function api(path, { anyUser = false, ...options } = {}) {
  return send(path, options, csrfToken, () => renewCsrf(anyUser));
}

async function send(path, options, csrf, renew) {
  const headers = new Headers(options.headers || {});
  const unsafe = !["GET", "HEAD"].includes((options.method || "GET").toUpperCase());
  if (options.body && !headers.has("Content-Type")) headers.set("Content-Type", "application/json");
  if (csrf && unsafe) headers.set("X-AuthCenter-CSRF", csrf);
  let response;
  try { response = await fetch(path, { ...options, headers, credentials: "same-origin" }); }
  catch {
    const error = new Error("No pudimos conectar con el servidor. Revisa tu conexión e inténtalo de nuevo.");
    error.code = "NETWORK_ERROR";
    error.status = 0;
    throw error;
  }
  const contentType = response.headers.get("content-type") || "";
  const payload = contentType.includes("json") ? await response.json() : null;
  // The double-submit cookie is replaced whenever another tab (the portal, the console) reads the
  // session. The server rejects a stale token before acting, so renew it once and repeat the request.
  if (renew && unsafe && response.status === 400 && payload?.errorCode === "INVALID_CSRF_TOKEN") {
    const renewed = await renew();
    if (renewed) return send(path, options, renewed, null);
  }
  if (!response.ok) {
    const error = new Error(payload?.message || payload?.error?.message || `Request failed (${response.status})`);
    error.code = payload?.errorCode || payload?.error?.code || "REQUEST_FAILED";
    error.status = response.status;
    error.details = payload?.details || [];
    throw error;
  }
  return payload?.data ?? payload;
}

let renewal = null;

// A fresh CSRF token, read with the session; requests that fail together share one renewal. What the
// page asked for was meant for the user it was loaded with: when somebody else signed in from another
// tab, the request must not be repeated on that person's account. Neither is it when the page does not
// know its user: it was loaded without a session, or by an older cached script.
async function renewCsrf(anyUser) {
  renewal ??= send("/ui-api/session", {}, "", null).catch(() => null).finally(() => { renewal = null; });
  const session = await renewal;
  if (!session?.csrfToken) return "";
  if (sessionUserId && session.user?.id === sessionUserId) setCsrf(session.csrfToken, sessionUserId);
  else if (!anyUser) {
    const error = new Error("La sesión cambió en otra pestaña. Recarga la página para continuar.");
    error.code = "SESSION_CHANGED";
    error.status = 409;
    throw error;
  }
  return session.csrfToken;
}

// Resolves a caller-supplied return path and accepts it only when it stays on this origin.
// Backslashes and control characters are rejected because browsers normalize "/\\host" to
// "//host", which would otherwise turn a local-looking path into an open redirect.
export function safeLocalPath(value, origin, fallback) {
  if (typeof value !== "string" || !value.startsWith("/") || value.startsWith("//") || /[\u0000-\u001f\\]/.test(value)) return fallback;
  let resolved;
  try { resolved = new URL(value, origin); } catch { return fallback; }
  return resolved.origin === new URL(origin).origin ? `${resolved.pathname}${resolved.search}${resolved.hash}` : fallback;
}

// The signed-in session ({ user, sessionId, csrfToken }); without one, the browser goes to the login.
export async function requireSessionState() {
  try {
    const session = await api("/ui-api/session");
    setCsrf(session.csrfToken, session.user?.id);
    return session;
  } catch (error) {
    if (error.status === 401) {
      const returnUrl = encodeURIComponent(location.pathname + location.search + location.hash);
      location.replace(`/login?return_url=${returnUrl}`);
      return null;
    }
    throw error;
  }
}

export async function requireSession() {
  return (await requireSessionState())?.user ?? null;
}

export function status(element, message, type = "") {
  element.textContent = message || "";
  element.className = `status ${type}`.trim();
}

/** A name that somebody else chose, in the middle of a sentence: written from right to left, it must not disorder the rest. */
export function isolated(text) {
  const node = document.createElement("bdi");
  node.textContent = text;
  return node;
}

/** The organizations panel, which people sign in to as to one more application. */
export const PANEL_APPLICATION = "AUTHCENTER_ORGANIZATIONS";

/** The application's logo, whose address its company chose. Until it loads, if it ever does, the shield is in its place. */
export function showLogo({ logoUrl, displayName }) {
  const logo = document.querySelector("#brand-logo");
  logo.hidden = true;
  if (!logoUrl) return logo.removeAttribute("src");
  logo.alt = `Logo de ${displayName}`;
  whenSeen(logo, () => { logo.hidden = false; });
  logo.src = logoUrl;
}

/** Once the image has something to see: a drawing without a size loads too, and takes up nothing. */
export function whenSeen(image, show) {
  image.onload = () => { if (image.naturalWidth && image.naturalHeight) show(); };
}

export function formatDate(value) {
  return value ? new Intl.DateTimeFormat(undefined, { dateStyle: "medium", timeStyle: "short" }).format(new Date(value)) : "—";
}

export function textCell(value) {
  const cell = document.createElement("td");
  cell.textContent = value ?? "—";
  return cell;
}

// --- What an unfinished sign-in leaves in the browser ------------------------------------

const PENDING_KEY = "authcenter.pendingSignIn";
export const INVITATION_KEY = "authcenter.invitation";

/** What a link of the emails continues: they open in another tab of this browser, within some minutes. */
export function savePendingSignIn(pending) {
  try { localStorage.setItem(PENDING_KEY, JSON.stringify({ ...pending, expiresAt: Date.now() + 15 * 60 * 1000 })); }
  catch { /* Storage may be disabled: the link then signs in without continuing the request. */ }
}

export function readPendingSignIn() {
  try {
    const pending = JSON.parse(localStorage.getItem(PENDING_KEY) || "null");
    if (pending?.expiresAt > Date.now()) return pending;
  } catch { /* Not readable: the same as nothing. */ }
  clearPendingSignIn();
  return null;
}

export function clearPendingSignIn() {
  try { localStorage.removeItem(PENDING_KEY); } catch { /* Nothing stored. */ }
}

/** Whoever signs out leaves nothing to the next person at this browser. The console does the same (session.tsx). */
export function forgetSignIns() {
  clearPendingSignIn();
  try { sessionStorage.removeItem(INVITATION_KEY); } catch { /* Nothing stored. */ }
}

// Leaves only once there is no session: ended now, or before (401). Otherwise it throws and the page
// stays, since the session may still be open.
export async function signOut() {
  try { await api("/ui-api/session/logout", { method: "POST" }); }
  catch (error) { if (error.status !== 401) throw error; }
  forgetSignIns();
  location.replace("/login");
}

export function appendTheme(applicationCode) {
  const code = encodeURIComponent(applicationCode || "AUTHCENTER");
  const link = document.createElement("link");
  link.rel = "stylesheet";
  link.href = `/api/applications/branding/${code}/theme.css`;
  document.head.append(link);
}

export function fromBase64Url(value) {
  const normalized = value.replace(/-/g, "+").replace(/_/g, "/");
  const bytes = Uint8Array.from(atob(normalized.padEnd(Math.ceil(normalized.length / 4) * 4, "=")), c => c.charCodeAt(0));
  return bytes.buffer;
}

export function normalizeCreationOptions(options) {
  options.challenge = fromBase64Url(options.challenge);
  options.user.id = fromBase64Url(options.user.id);
  for (const item of options.excludeCredentials || []) item.id = fromBase64Url(item.id);
  return options;
}

export function normalizeRequestOptions(options) {
  options.challenge = fromBase64Url(options.challenge);
  for (const item of options.allowCredentials || []) item.id = fromBase64Url(item.id);
  return options;
}

export function serializeCredential(credential) {
  if (typeof credential.toJSON === "function") return JSON.stringify(credential.toJSON());
  const encode = buffer => btoa(String.fromCharCode(...new Uint8Array(buffer))).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "");
  return JSON.stringify({
    id: credential.id,
    rawId: encode(credential.rawId),
    type: credential.type,
    authenticatorAttachment: credential.authenticatorAttachment,
    clientExtensionResults: credential.getClientExtensionResults(),
    response: credential.response.attestationObject ? {
      attestationObject: encode(credential.response.attestationObject),
      clientDataJSON: encode(credential.response.clientDataJSON),
      transports: credential.response.getTransports?.() || []
    } : {
      authenticatorData: encode(credential.response.authenticatorData),
      clientDataJSON: encode(credential.response.clientDataJSON),
      signature: encode(credential.response.signature),
      userHandle: credential.response.userHandle ? encode(credential.response.userHandle) : null
    }
  });
}

// WebAuthn ceremonies with the options AuthCenter returns ({ publicKey } in JSON form).
export async function getPasskey(publicKey) {
  return navigator.credentials.get({ publicKey: normalizeRequestOptions(structuredClone(publicKey)) });
}

export async function createPasskey(publicKey) {
  return navigator.credentials.create({ publicKey: normalizeCreationOptions(structuredClone(publicKey)) });
}

export function passkeyErrorMessage(error, cancelled = "La operación con passkey fue cancelada.") {
  if (error?.name === "NotAllowedError" || error?.name === "AbortError") return cancelled;
  if (error?.name === "InvalidStateError") return "Esta passkey ya está registrada en tu cuenta.";
  if (error?.name === "SecurityError") return "Este sitio no puede usar passkeys desde esta dirección.";
  return error?.message || "No se pudo completar la operación con passkey.";
}

// A base32 secret in groups of four, easier to type into an authenticator app.
export function groupSecret(secret) {
  return (secret || "").replace(/\s+/g, "").match(/.{1,4}/g)?.join(" ") ?? "";
}

export async function copyText(text) {
  try {
    await navigator.clipboard.writeText(text);
    return true;
  } catch {
    return false;
  }
}

export function downloadText(fileName, text) {
  const url = URL.createObjectURL(new Blob([text], { type: "text/plain;charset=utf-8" }));
  const link = document.createElement("a");
  link.href = url;
  link.download = fileName;
  document.body.append(link);
  link.click();
  link.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

// Mirrors the server's password rules so the problem shows before the request is sent.
export const passwordRules = "Usa al menos 8 caracteres, con una mayúscula, una minúscula y un número, y evita las más comunes.";

export function passwordProblem(value) {
  return typeof value === "string" && value.length >= 8 && /[A-Z]/.test(value) && /[a-z]/.test(value) && /[0-9]/.test(value)
    ? null
    : passwordRules;
}
