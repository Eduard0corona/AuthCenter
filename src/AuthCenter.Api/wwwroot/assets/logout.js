import { api, forgetSignIns, isolated, safeLocalPath, setCsrf, status } from "./shared.js";

// Asks what an application's sign-out request leaves to the user, as OpenID Connect RP-Initiated
// Logout requires: the whole of it when AuthCenter could not verify it on its own (no ID token of this
// session), and always whether AuthCenter ends too when the application belongs to an organization.
const message = document.querySelector("#status");
const description = document.querySelector("#logout-description");
const destination = document.querySelector("#logout-destination");
const actions = document.querySelector("#logout-actions");
const confirmButton = document.querySelector("#logout-confirm");
const cancelButton = document.querySelector("#logout-cancel");
const accountLink = document.querySelector("#logout-account");
const logoutId = new URLSearchParams(location.search).get("logout_id");

let pending = null;
try { pending = logoutId ? await api(`/oauth/logout/${encodeURIComponent(logoutId)}`) : null; }
catch { pending = null; }
const external = Boolean(pending?.organizationName);

let signedIn = false;
try {
  const session = await api("/ui-api/session");
  setCsrf(session.csrfToken, session.user.id);
  signedIn = true;
  const who = session.user.email || session.user.name || "tu cuenta";
  const origin = pending?.clientDisplayName ? ` La solicitud viene de ${pending.clientDisplayName}.` : "";
  description.textContent = `¿Quieres cerrar la sesión de ${who} en AuthCenter?${origin}`;
} catch { /* No session: there is nothing to end. */ }

if (!pending) {
  showSpent("Esta solicitud de cierre de sesión expiró o se abrió en otro navegador.");
} else {
  if (!signedIn) description.textContent = "No tienes una sesión activa en AuthCenter.";
  confirmButton.textContent = signedIn ? "Cerrar sesión" : "Continuar";
  if (external) showExternal();
  if (pending.uncheckedHost) {
    destination.replaceChildren("Después irás a ", isolated(pending.uncheckedHost), ". AuthCenter no ha comprobado de quién es ese sitio.");
    destination.hidden = false;
  }
  actions.hidden = false;
}

// The name is the organization's: only ever written as text.
function showExternal() {
  const title = `${pending.signedOutOfApplication ? "Saliste" : "Salir"} de ${pending.applicationName}`;
  document.querySelector("#page-title").textContent = title;
  document.title = `${title} · AuthCenter`;
  cancelButton.hidden = !signedIn;
  if (!signedIn) return;
  description.textContent = "¿Quieres cerrar también tu sesión de AuthCenter? Saldrás de las demás aplicaciones en las que entraste con ella.";
  confirmButton.textContent = "Cerrar también AuthCenter";
}

// Nothing is left to answer, so nothing is asked.
function showSpent(text) {
  actions.hidden = destination.hidden = true;
  accountLink.hidden = false;
  description.textContent = "Puedes volver a la aplicación o ir a tu cuenta.";
  status(message, text, "error");
}

// The other errors of the API are in English.
const knownErrors = ["NETWORK_ERROR", "SESSION_CHANGED"];

async function answer(button, name, progress) {
  // The request takes one answer: a second click must not spend it, or say that it failed.
  confirmButton.disabled = cancelButton.disabled = true;
  status(message, progress);
  try {
    const result = await api(`/oauth/logout/${encodeURIComponent(logoutId)}/${name}`, { method: "POST" });
    if (name === "confirm") forgetSignIns();
    // The server only returns the registered post-logout URI or a local page.
    location.replace(result.redirectUrl);
  } catch (error) {
    confirmButton.disabled = cancelButton.disabled = false;
    if (error.code === "INVALID_LOGOUT_REQUEST") {
      showSpent("Esta solicitud de cierre de sesión expiró o ya la respondiste.");
      accountLink.querySelector("a").focus();
      return;
    }
    status(message, knownErrors.includes(error.code) ? error.message : "No pudimos completar la salida. Inténtalo de nuevo.", "error");
    // Disabled, it had lost it.
    button.focus();
  }
}

confirmButton.addEventListener("click", () => answer(confirmButton, "confirm", "Cerrando sesión…"));

cancelButton.addEventListener("click", () => {
  if (external) return answer(cancelButton, "keep", "Un momento…");
  location.replace(safeLocalPath("/portal", location.origin, "/portal"));
});
