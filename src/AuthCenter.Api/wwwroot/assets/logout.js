import { api, safeLocalPath, setCsrf, status } from "./shared.js";

// Asks what an application's sign-out request leaves to the user, as OpenID Connect RP-Initiated
// Logout requires: the whole of it when AuthCenter could not verify it on its own (no ID token of this
// session), and always whether AuthCenter ends too when the application belongs to an organization.
const message = document.querySelector("#status");
const description = document.querySelector("#logout-description");
const actions = document.querySelector("#logout-actions");
const confirmButton = document.querySelector("#logout-confirm");
const cancelButton = document.querySelector("#logout-cancel");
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
  status(message, "Esta solicitud de cierre de sesión expiró o se abrió en otro navegador.", "error");
} else {
  if (!signedIn) description.textContent = "No tienes una sesión activa en AuthCenter.";
  confirmButton.textContent = signedIn ? "Cerrar sesión" : "Continuar";
  if (external) showExternal();
  actions.hidden = false;
}

// The name is the organization's: only ever written as text.
function showExternal() {
  document.querySelector("#page-title").textContent = `${pending.signedOutOfApplication ? "Saliste" : "Salir"} de ${pending.applicationName}`;
  cancelButton.hidden = !signedIn;
  if (!signedIn) return;
  description.textContent = "¿Quieres cerrar también tu sesión de AuthCenter? Saldrás de las demás aplicaciones en las que entraste con ella.";
  confirmButton.textContent = "Cerrar también AuthCenter";
}

async function answer(name, progress) {
  // The request takes one answer: a second click must not spend it, or say that it failed.
  confirmButton.disabled = cancelButton.disabled = true;
  status(message, progress);
  try {
    const result = await api(`/oauth/logout/${encodeURIComponent(logoutId)}/${name}`, { method: "POST" });
    // The server only returns the registered post-logout URI or a local page.
    location.replace(result.redirectUrl);
  } catch (error) {
    confirmButton.disabled = cancelButton.disabled = false;
    if (error.code !== "INVALID_LOGOUT_REQUEST") return status(message, error.message, "error");
    actions.hidden = true;
    status(message, "Esta solicitud de cierre de sesión expiró o ya la respondiste.", "error");
  }
}

confirmButton.addEventListener("click", () => answer("confirm", "Cerrando sesión…"));

cancelButton.addEventListener("click", () => {
  if (external) return answer("keep", "Un momento…");
  location.replace(safeLocalPath("/portal", location.origin, "/portal"));
});
