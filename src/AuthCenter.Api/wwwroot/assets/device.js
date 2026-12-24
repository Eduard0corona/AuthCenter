import { api, createPasskey, formatDate, fromBase64Url, getPasskey, passkeyErrorMessage, serializeCredential, status } from "./shared.js";
import { describeAgent } from "./agent.js";

// The phone's page: links it with the code from the portal and answers the sign-ins that wait for
// it. The phone is known by its own cookie, so it works whoever is signed in on this browser.
const message = document.querySelector("#status");
const views = document.querySelectorAll("[data-view]");
const codeInput = document.querySelector("#pairing-code");
const nameInput = document.querySelector("#phone-name");
const numberInput = document.querySelector("#request-number");
const element = id => document.querySelector(`#${id}`);

// iPadOS introduces itself as a Mac.
const apple = /iPhone|iPad|iPod/.test(navigator.userAgent) || (/Macintosh/.test(navigator.userAgent) && navigator.maxTouchPoints > 1);
const installed = navigator.standalone === true || matchMedia("(display-mode: standalone)").matches;
const canNotify = "serviceWorker" in navigator && "PushManager" in window && "Notification" in window;
const canUsePasskeys = "PublicKeyCredential" in window;

const errorMessages = {
  INVALID_PAIRING_CODE: "El código no es válido o ya expiró. Genera otro en tu portal.",
  PHONE_ALREADY_LINKED: "Este teléfono está vinculado a otra cuenta. Desvincúlalo primero.",
  PHONE_LIMIT_REACHED: "Tu cuenta ya tiene el máximo de teléfonos. Desvincula uno en tu portal.",
  INVALID_PUSH_SUBSCRIPTION: "Este navegador recibe sus notificaciones de un servicio que AuthCenter no admite. Usa Chrome, Edge, Firefox o Safari.",
  INVALID_PHONE_NAME: "Escribe un nombre de hasta 100 caracteres para este teléfono.",
  INVALID_PASSKEY_ASSERTION: "No pudimos confirmar que eres tú. Inténtalo de nuevo con el desbloqueo de tu teléfono.",
  PASSKEY_CEREMONY_EXPIRED: "La confirmación tardó demasiado. Inténtalo de nuevo.",
  PASSKEY_NOT_ENROLLED: "Tu cuenta ya no tiene una passkey. Desvincula este teléfono y vuelve a vincularlo.",
  PHONE_REQUEST_EXPIRED: "Ese inicio de sesión ya no espera una respuesta. Si sigues en la otra pantalla, envía la solicitud otra vez.",
  PHONE_NOT_LINKED: "Este teléfono ya no está vinculado.",
  MFA_NOT_ENABLED: "Activa primero la verificación en dos pasos en tu portal.",
  PHONE_APPROVAL_NOT_CONFIGURED: "Este servidor no tiene activada la aprobación desde el teléfono.",
  RATE_LIMIT_EXCEEDED: "Demasiados intentos. Espera un minuto e inténtalo de nuevo."
};

let state = { linked: false };
let pairingCode = "";
let request = null;
let expiry = 0;
let working = false;
let reads = 0;
let resubscribed = false;

function show(id, { focus = true } = {}) {
  const view = element(id);
  if (!view.hidden) return;
  for (const other of views) other.hidden = other !== view;
  if (focus) view.querySelector("h2").focus();
}

function errorText(error) {
  return errorMessages[error.code] ?? (error instanceof DOMException ? passkeyErrorMessage(error) : error.message);
}

// The code travels in the fragment, which never reaches the server, and leaves the address bar at
// once. In an iPhone it is shown again, to be typed in the page opened from the home screen.
function readCode() {
  const code = new URLSearchParams(location.hash.slice(1)).get("code");
  if (!code) return;
  history.replaceState(null, "", location.pathname);
  pairingCode = code.toUpperCase().replace(/[^A-Z0-9]/g, "").slice(0, 8);
  codeInput.value = element("install-code").textContent = pairingCode.replace(/^(.{4})(?=.)/, "$1-");
}

function render(options) {
  clearTimeout(expiry);
  if (state.request) {
    showRequest(state.request, options);
    return;
  }
  request = null;
  if (state.linked && !pairingCode) {
    element("idle-account").textContent = state.email || "tu cuenta";
    element("notifications-off").hidden = state.notificationsEnabled;
    element("enable-notifications").hidden = !canNotify || !state.vapidPublicKey;
    show("idle-view", options);
  } else if (!state.vapidPublicKey) {
    unsupported(errorMessages.PHONE_APPROVAL_NOT_CONFIGURED, options);
  } else if (apple && !installed) {
    element("install-code-step").hidden = !pairingCode;
    show("install-view", options);
  } else if (!canNotify || !canUsePasskeys) {
    unsupported("Este navegador no puede recibir notificaciones o usar passkeys. Abre esta página en la versión más reciente de Chrome, Edge, Firefox o Safari.", options);
  } else {
    nameInput.value ||= describeAgent(navigator.userAgent, "Mi teléfono");
    show("link-view", options);
  }
}

function unsupported(reason, options) {
  element("unsupported-reason").textContent = reason;
  show("unsupported-view", options);
}

function showRequest(pending, options) {
  expiry = setTimeout(() => { if (!working) refresh(); }, (pending.expiresIn + 1) * 1000);
  // Reading the same request again must not erase the number that is being typed.
  if (request?.id === pending.id) return;
  request = pending;
  element("request-application").textContent = pending.applicationName;
  element("request-agent").textContent = describeAgent(pending.userAgent, "Navegador desconocido");
  element("request-ip").textContent = pending.ipAddress || "Desconocida";
  element("request-time").textContent = formatDate(/(?:[zZ]|[+-]\d{2}:?\d{2})$/.test(pending.createdAt) ? pending.createdAt : `${pending.createdAt}Z`);
  numberInput.value = "";
  status(message, "");
  show("request-view", options);
}

async function refresh(options) {
  if (working) return;
  const read = ++reads;
  try {
    const answer = await api("/ui-api/device");
    // An answer that comes late must not cover what the user did meanwhile.
    if (working || read !== reads) return;
    state = answer;
    render(options);
  } catch (error) {
    if (!working && read === reads) status(message, errorText(error), "error");
    return;
  }
  if (state.linked && !resubscribed && canNotify && state.vapidPublicKey && Notification.permission === "granted") {
    resubscribed = true;
    try { if (!state.notificationsEnabled || !await subscriptionWorks()) await enableNotifications(); }
    catch { /* The button to turn them on stays in sight. */ }
  }
}

// The server only learns that a subscription ended when the push service says so. The browser may have
// dropped it, or made it for a key the server no longer signs with.
async function subscriptionWorks() {
  const registration = await navigator.serviceWorker.getRegistration("/device");
  const key = (await registration?.pushManager.getSubscription())?.options.applicationServerKey;
  const current = new Uint8Array(fromBase64Url(state.vapidPublicKey));
  const used = new Uint8Array(key ?? 0);
  return used.length === current.length && used.every((value, index) => value === current[index]);
}

// One action at a time, with its buttons disabled; the page is read again when it fails, because
// most failures mean the server knows something the page does not.
async function run(progress, action) {
  if (working) return;
  working = true;
  reads++;
  const buttons = [...document.querySelectorAll("button:not(:disabled)")];
  for (const button of buttons) button.disabled = true;
  status(message, progress);
  let failure = null;
  try { await action(); } catch (error) { failure = error; }
  for (const button of buttons) button.disabled = false;
  working = false;
  if (!failure) return;
  if (failure.code === "PHONE_ALREADY_LINKED") pairingCode = codeInput.value = "";
  if (failure.code) await refresh();
  status(message, errorText(failure), "error");
}

// The browser's subscription in the form AuthCenter stores. A previous one is dropped first: the
// server asks again only when it stopped working.
async function subscribe() {
  const registration = await navigator.serviceWorker.register("/device-sw.js", { scope: "/device" });
  await activated(registration);
  await (await registration.pushManager.getSubscription())?.unsubscribe();
  const subscription = await registration.pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: fromBase64Url(state.vapidPublicKey) });
  const { endpoint, keys } = subscription.toJSON();
  return { endpoint, p256dh: keys.p256dh, auth: keys.auth };
}

function activated(registration) {
  const worker = registration.installing ?? registration.waiting;
  if (registration.active || !worker) return Promise.resolve();
  return new Promise(resolve => worker.addEventListener("statechange", () => { if (registration.active) resolve(); }));
}

async function enableNotifications() {
  await api("/ui-api/device/subscription", { method: "PUT", anyUser: true, body: JSON.stringify(await subscribe()) });
  state.notificationsEnabled = true;
  element("notifications-off").hidden = true;
}

function requirePermission(permission) {
  if (permission !== "granted")
    throw new Error("Sin permiso para notificaciones no podemos avisarte. Permítelas en los ajustes de tu navegador para este sitio e inténtalo de nuevo.");
}

const post = (path, body) => api(`/ui-api/device/${path}`, { method: "POST", anyUser: true, body: JSON.stringify(body) });

async function link(permission) {
  requirePermission(await permission);
  const code = codeInput.value;
  let useExistingPasskey = false;
  let options = await post("pairing/options", { code, useExistingPasskey });
  const subscription = await subscribe();
  let credential;
  try { credential = await createPasskey(options.publicKey); }
  catch (error) {
    // The phone already holds a passkey of this account: that one confirms it.
    if (error.name !== "InvalidStateError") throw error;
    useExistingPasskey = true;
    options = await post("pairing/options", { code, useExistingPasskey });
    credential = await getPasskey(options.publicKey);
  }
  await post("pairing/complete", { code, useExistingPasskey, credentialJson: serializeCredential(credential), name: nameInput.value.trim(), subscription });
  pairingCode = codeInput.value = "";
}

element("link-view").addEventListener("submit", async event => {
  event.preventDefault();
  if (!codeInput.value.trim() || !nameInput.value.trim()) {
    status(message, "Escribe el código de vinculación y un nombre para este teléfono.", "error");
    return (codeInput.value.trim() ? nameInput : codeInput).focus();
  }
  // Browsers only ask for this permission in the tap itself, before anything is awaited.
  const permission = Notification.requestPermission();
  let linked = false;
  await run("Vinculando este teléfono…", async () => { await link(permission); linked = true; });
  if (!linked) return;
  await refresh();
  status(message, "Teléfono vinculado. La próxima vez que inicies sesión te avisaremos aquí.", "success");
});

element("request-view").addEventListener("submit", async event => {
  event.preventDefault();
  const number = Number(numberInput.value);
  if (!/^\d{2}$/.test(numberInput.value.trim())) {
    status(message, "Escribe el número de dos cifras que ves en la otra pantalla.", "error");
    return numberInput.focus();
  }
  const requestId = request.id;
  await run("Confirma que eres tú…", async () => {
    try {
      const options = await post("approval/options", { requestId });
      const credential = await getPasskey(options.publicKey);
      await post("approval/approve", { requestId, number, interactionId: options.interactionId, credentialJson: serializeCredential(credential) });
    } catch (error) {
      if (error.code !== "WRONG_NUMBER") throw error;
      return wrongNumber(requestId);
    }
    finish("Inicio de sesión aprobado", "Ya puedes volver a la otra pantalla.");
  });
});

async function wrongNumber(requestId) {
  state = await api("/ui-api/device");
  numberInput.value = "";
  if (state.request?.id === requestId) {
    status(message, "Ese número no coincide con el de la otra pantalla. Te queda un intento.", "error");
    return numberInput.focus();
  }
  render();
  status(message, "El número no coincidió y cancelamos la solicitud. Envíala otra vez desde la otra pantalla.", "error");
}

element("deny").addEventListener("click", () => run("Rechazando…", async () => {
  await post("approval/deny", { requestId: request.id });
  finish("Rechazaste el inicio de sesión", "Alguien conoce tu contraseña. Cámbiala cuanto antes; durante 15 minutos no te enviaremos más solicitudes.", { password: true });
}));

function finish(title, description, { password = false } = {}) {
  clearTimeout(expiry);
  request = null;
  element("done-title").textContent = title;
  element("done-description").textContent = description;
  element("done-password").hidden = !password;
  status(message, "");
  show("done-view");
}

element("done-close").addEventListener("click", () => refresh());

element("enable-notifications").addEventListener("click", () => {
  const permission = Notification.requestPermission();
  run("Activando notificaciones…", async () => {
    requirePermission(await permission);
    await enableNotifications();
    status(message, "Notificaciones activadas.", "success");
  });
});

element("check").addEventListener("click", async () => {
  status(message, "Buscando…");
  await refresh();
  if (message.textContent === "Buscando…") status(message, "No hay inicios de sesión esperando tu respuesta.");
});

element("unlink").addEventListener("click", async () => {
  if (!confirm("Este teléfono dejará de aprobar tus inicios de sesión. Su passkey seguirá sirviendo para entrar: elimínala en el portal, en Passkeys, si ya no la quieres. ¿Desvincularlo?")) return;
  let unlinked = false;
  await run("Desvinculando…", async () => {
    await api("/ui-api/device", { method: "DELETE", anyUser: true });
    unlinked = true;
    const registration = await navigator.serviceWorker?.getRegistration("/device");
    await (await registration?.pushManager?.getSubscription())?.unsubscribe();
  });
  if (!unlinked) return;
  await refresh();
  status(message, "Teléfono desvinculado.", "success");
});

document.addEventListener("visibilitychange", () => { if (document.visibilityState === "visible") refresh(); });
navigator.serviceWorker?.addEventListener("message", () => refresh());
window.addEventListener("hashchange", () => { readCode(); render(); });

readCode();
await refresh({ focus: false });
