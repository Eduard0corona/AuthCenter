import { INVITATION_PATH, keepInvitation } from "./invitation.js";
import { api, appendTheme, isolated, PANEL_APPLICATION, passwordProblem, readPendingSignIn, setCsrf, showLogo, status } from "./shared.js";

// Pages opened from the links AuthCenter emails: set a password (reset or invitation) and
// confirm an email address or an email change. The single-use token leaves the address bar
// before anything else happens, and every action needs an explicit click so that link
// scanners opening the page do not consume it. The link proves the inbox, but anybody could have
// created an account with its address: confirming also asks for the password, unless whoever opens
// it is signed in to the account.
const message = document.querySelector("#status");
const params = new URLSearchParams(location.search);
const token = params.get("token") || "";
const emailAddress = params.get("email") || "";
const userId = params.get("userId") || "";
const applicationCode = /^[A-Za-z0-9_.-]{1,50}$/.test(params.get("application") || "") ? params.get("application") : "";
const page = location.pathname;
history.replaceState(null, "", page);

const pages = {
  "/reset-password": {
    title: "Crea una contraseña nueva",
    subtitle: "Elige una contraseña que no uses en otros sitios. Se cerrarán tus sesiones abiertas.",
    submit: "Guardar contraseña",
    done: "Tu contraseña se cambió. Ya puedes iniciar sesión con ella.",
    kind: "password"
  },
  "/accept-invitation": {
    title: "Activa tu cuenta",
    subtitle: "Te invitaron a usar una aplicación. Define tu contraseña para empezar.",
    submit: "Activar cuenta",
    done: "Tu cuenta está lista. Ya puedes iniciar sesión.",
    kind: "password"
  },
  "/confirm-email": {
    title: "Confirma tu correo",
    subtitle: "Confirma que esta dirección es tuya para terminar de configurar tu cuenta.",
    detail: `Confirmar la dirección ${emailAddress}.`,
    submit: "Confirmar correo",
    proof: "Escribe la contraseña que elegiste al crear la cuenta.",
    wrongPassword: "Esa no es la contraseña de esta cuenta. Escríbela otra vez o elige una nueva.",
    done: "Tu correo quedó confirmado. Ya puedes iniciar sesión.",
    kind: "confirm-email"
  },
  "/confirm-email-change": {
    title: "Confirma tu nuevo correo",
    subtitle: "Tu cuenta empezará a usar esta dirección para iniciar sesión y recibir avisos.",
    detail: `Usar ${emailAddress} como el correo de tu cuenta.`,
    submit: "Confirmar cambio",
    proof: "Escribe la contraseña de tu cuenta. Si entras sin contraseña, inicia sesión en este navegador y abre otra vez el enlace.",
    warning: "Si no pediste este cambio, cierra esta página: alguien intentó usar tu correo en su cuenta.",
    wrongPassword: "Esa no es la contraseña de tu cuenta. Escríbela otra vez.",
    done: "Tu cuenta ahora usa el correo nuevo. Úsalo para iniciar sesión.",
    kind: "email-change"
  }
};
const config = pages[page];
const passwordForm = document.querySelector("#password-form");
const confirmForm = document.querySelector("#confirm-form");
const proof = document.querySelector("#proof");
const currentPassword = document.querySelector("#current-password");
const passwordDetail = document.querySelector("#password-detail");

let isSending = false;
let markReady;
const ready = new Promise(resolve => { markReady = resolve; });

// The emailed link's token says which account changes, whoever is signed in in this browser.
onSubmit(passwordForm, async () => {
  const newPassword = document.querySelector("#new-password").value;
  const problem = passwordProblem(newPassword);
  if (problem) return status(message, problem, "error");
  if (newPassword !== document.querySelector("#confirm-password").value) return status(message, "Las contraseñas no coinciden.", "error");
  status(message, "Guardando…");
  try {
    if (config.kind === "confirm-email") return await confirmEmail({ newPassword });
    await api("/api/auth/reset-password", { method: "POST", anyUser: true, body: JSON.stringify({ email: emailAddress, token, newPassword }) });
    closeForms();
    const invitation = page === "/reset-password" ? pendingInvitationPath() : null;
    if (invitation) finish(config.done, "success", invitation, "Volver a la invitación");
    else if (page === "/reset-password" && entry) goBackToApplication(entry);
    else finish(config.done, "success");
  } catch (error) { fail(error); }
});

onSubmit(confirmForm, async () => {
  showPasswordProblem("");
  const password = proof.hidden ? undefined : currentPassword.value;
  if (password === "") return showPasswordProblem("Escribe tu contraseña.");
  status(message, "Confirmando…");
  try {
    if (config.kind === "confirm-email") return await confirmEmail({ password });
    await api("/api/auth/email-change/confirm", { method: "POST", anyUser: true, body: JSON.stringify({ userId, newEmail: emailAddress, token, password }) });
    closeForms();
    finish(config.done, "success");
  } catch (error) { fail(error); }
});

// One at a time: the link works once, and the answer to a second submit would say that it is not valid.
function onSubmit(form, send) {
  form.addEventListener("submit", async event => {
    event.preventDefault();
    if (isSending) return;
    isSending = true;
    try {
      await ready;
      await send();
    } finally { isSending = false; }
  });
}

/** Nobody needs what they typed any more: hidden, it would still be in the page for whoever comes next. */
function closeForms() {
  for (const form of [passwordForm, confirmForm]) {
    form.reset();
    form.hidden = true;
  }
}

/** With the password of the account, a new one that takes it, or nothing when its session is open. */
async function confirmEmail({ password, newPassword }) {
  await api("/api/auth/confirm-email", { method: "POST", anyUser: true, body: JSON.stringify({ email: emailAddress, token, password, newPassword }) });
  closeForms();
  const path = pendingSignInPath();
  const typed = newPassword ?? password;
  status(message, "Tu correo quedó confirmado.", "success");
  if (path && typed && await signIn(typed)) return location.replace(path);
  finish(config.done, "success", path);
}

/** To the application whose sign-in was under way. Whatever else it asks for is asked where it always is. */
async function signIn(password) {
  try {
    const applicationCode = readPendingSignIn()?.application;
    const result = await api("/ui-api/session/login", { method: "POST", anyUser: true, body: JSON.stringify({ email: emailAddress, password, applicationCode }) });
    return Boolean(result.user);
  } catch { return false; }
}

// --- Whose account it is -------------------------------------------------------------------

function askForPassword(text = "", type = "") {
  document.querySelector("#proof-hint").textContent = config.proof;
  const warning = document.querySelector("#proof-warning");
  warning.textContent = config.warning ?? "";
  warning.hidden = !config.warning;
  document.querySelector("#choose-password").hidden = config.kind !== "confirm-email";
  passwordForm.hidden = true;
  proof.hidden = confirmForm.hidden = false;
  status(message, text, type);
  currentPassword.focus();
}

function showPasswordProblem(text) {
  const problem = document.querySelector("#current-password-problem");
  problem.textContent = text;
  problem.hidden = !text;
  if (!text) return currentPassword.removeAttribute("aria-invalid");
  status(message, "");
  currentPassword.setAttribute("aria-invalid", "true");
  currentPassword.focus();
}

// The same link serves, without another email.
function askForNewPassword(paragraphs, canGoBack) {
  passwordDetail.replaceChildren(...paragraphs.map(text => { const item = document.createElement("p"); item.textContent = text; return item; }));
  passwordDetail.hidden = false;
  document.querySelector("#account-email").value = emailAddress;
  document.querySelector("#password-submit").textContent = "Guardar y confirmar correo";
  document.querySelector("#back-to-proof").hidden = !canGoBack;
  currentPassword.value = "";
  showPasswordProblem("");
  confirmForm.hidden = true;
  passwordForm.hidden = false;
  status(message, "");
  const field = document.querySelector("#new-password");
  field.setAttribute("aria-describedby", "password-detail");
  field.focus();
}

document.querySelector("#choose-password").addEventListener("click", () =>
  askForNewPassword([
    "Elige una contraseña y la cuenta será sólo tuya. Si alguien la creó con tu correo, dejará de poder entrar.",
    "Si la creaste tú y entras con otro servicio o con una passkey, inicia sesión primero: al elegir una contraseña dejarán de servir."
  ], true));
document.querySelector("#back-to-proof").addEventListener("click", () => {
  passwordForm.reset();
  askForPassword();
});

// The server asks for it when nothing was typed, because the session of the account ended, or when
// what was typed cannot serve: the account has no password. Only the link lets anybody know.
function askForProof() {
  if (proof.hidden) return askForPassword("Tu sesión terminó.", "error");
  if (config.kind === "confirm-email") {
    return askForNewPassword([
      "Esta cuenta no tiene contraseña. Si la creaste tú y entras con otro servicio o con una passkey, inicia sesión en este navegador y abre otra vez el enlace del correo.",
      "Si no, elige una y la cuenta será sólo tuya: si alguien la creó con tu correo, dejará de poder entrar."
    ], false);
  }
  closeForms();
  finish("Tu cuenta no tiene contraseña. Inicia sesión en este navegador y abre otra vez el enlace del correo.", "error");
}

function fail(error) {
  if (error.code === "INVALID_PASSWORD") return showPasswordProblem(config.wrongPassword);
  if (error.code === "ACCOUNT_PROOF_REQUIRED") return askForProof();
  if (error.code === "ACCOUNT_LOCKED") return status(message, "Tu cuenta está bloqueada temporalmente por varios intentos fallidos. Inténtalo más tarde.", "error");
  // Their limit lasts for up to an hour.
  if (error.status === 429 && config.kind !== "password") return status(message, "Demasiados intentos. Inténtalo más tarde: el enlace del correo sigue sirviendo.", "error");
  if (error.status === 429) return status(message, "Demasiados intentos. Espera un momento e inténtalo de nuevo.", "error");
  if (error.code === "WEAK_PASSWORD") return status(message, "Esa contraseña no es segura: es muy común, usa tu nombre o tu correo, o no cumple los requisitos. Elige otra.", "error");
  if (error.code === "VALIDATION_FAILED" && config.kind === "password") return status(message, passwordProblem(""), "error");
  closeForms();
  finish("El enlace no es válido, expiró o ya se usó. Pide uno nuevo.", "error");
}

// Whoever chose a password in the middle of a sign-in, or for the application of an organization, goes on where they were.
function goBackToApplication({ applicationName, allowPasswordLogin, allowMagicLink, federationAvailable }) {
  const pending = readPendingSignIn();
  const path = pending?.application === applicationCode ? pendingSignInPath() : null;
  if (allowPasswordLogin) {
    const home = applicationCode === PANEL_APPLICATION ? `/login?application=${PANEL_APPLICATION}&return_url=${encodeURIComponent("/empresas/")}` : null;
    return finish("Tu contraseña quedó guardada. Ya puedes iniciar sesión con ella.", "success", path ?? home, path ? undefined : "Iniciar sesión");
  }
  // They were asked for one only to prove that the address is theirs.
  finish("", "success", path, "Continuar");
  message.append("Tu contraseña quedó guardada y tu correo, confirmado. Para entrar en ", isolated(applicationName),
    ` no la necesitas: ${path ? "continúa" : "vuelve a abrirla"}${allowMagicLink ? " y pide otra vez el enlace" : federationAvailable ? " y entra con tu organización" : ""}.`);
  // Signing in from here would leave them out of the application, which this page cannot open.
  document.querySelector("#next").hidden = path === null;
}

function finish(text, type, nextPath = null, nextLabel = "Continuar e iniciar sesión") {
  status(message, text, type);
  const next = document.querySelector("#next");
  const link = document.querySelector("#next-link");
  link.href = nextPath ?? (applicationCode && applicationCode !== "AUTHCENTER" ? `/login?application=${encodeURIComponent(applicationCode)}` : "/login");
  link.textContent = nextPath ? nextLabel : "Iniciar sesión";
  next.hidden = false;
}

// Whoever changed the password because the page of an invitation asked for it goes back there.
function pendingInvitationPath() {
  const invitation = readPendingSignIn()?.invitation;
  if (invitation?.email?.toLowerCase() !== emailAddress.toLowerCase()) return null;
  keepInvitation(invitation.token);
  return INVITATION_PATH;
}

// A new account confirmed in the browser that created it continues the sign-in that was under way
// there (the hosted login saved it), within the minutes that request lasts.
function pendingSignInPath() {
  const pending = readPendingSignIn();
  // Nobody confirms an address on the way to an invitation: its link already did.
  if (!pending || pending.invitation) return null;
  if (pending.interactionId)
    return `/login?${pending.saml ? "saml_interaction" : "interaction_id"}=${encodeURIComponent(pending.interactionId)}`;
  if (!pending.returnUrl) return null;
  const query = new URLSearchParams();
  if (pending.application && pending.application !== "AUTHCENTER") query.set("application", pending.application);
  query.set("return_url", pending.returnUrl);
  return `/login?${query}`;
}

// How the application that the link names is entered, when they go back to it.
let entry = null;

async function loadEntry() {
  if (!applicationCode || page !== "/reset-password") return;
  try {
    const options = await api(`/ui-api/session/login-options?applicationCode=${encodeURIComponent(applicationCode)}`);
    // From an internal one, its emailed link or the provider of an organization also end here for whoever had not confirmed the address.
    const cameFromSignIn = readPendingSignIn()?.application === applicationCode || !options.allowPasswordLogin;
    if (options.isExternal || applicationCode === PANEL_APPLICATION || cameFromSignIn) entry = options;
  } catch { /* The page goes on as for any other application. */ }
}

async function loadBranding() {
  const code = applicationCode || "AUTHCENTER";
  appendTheme(code);
  try {
    const branding = await api(`/api/applications/branding/${encodeURIComponent(code)}`);
    document.querySelector("#brand-name").textContent = branding.displayName;
    showLogo(branding);
    const legal = document.querySelector("#legal");
    legal.replaceChildren(...[[branding.privacyUrl, "Privacidad"], [branding.termsUrl, "Términos"], [branding.supportUrl, "Soporte"]]
      .filter(([url]) => url).map(([url, label]) => { const link = document.createElement("a"); link.href = url; link.rel = "noopener noreferrer"; link.textContent = label; return link; }));
  } catch { /* The default brand stays. */ }
}

async function initialize() {
  await Promise.all([loadBranding(), loadEntry()]);
  // A browser that already holds a session must send its CSRF token even on these pages.
  let isTheirs = false;
  try {
    const session = await api("/ui-api/session");
    setCsrf(session.csrfToken, session.user.id);
    const isSame = (one, other) => one?.toLowerCase() === other.toLowerCase();
    isTheirs = config?.kind === "email-change" ? isSame(session.user.id, userId) : isSame(session.user.email, emailAddress);
  } catch { /* Not signed in. */ }

  if (!config || !token || !emailAddress || (config.kind === "email-change" && !userId)) {
    document.querySelector("#page-title").textContent = "Enlace incompleto";
    finish("El enlace está incompleto o ya no es válido. Pide uno nuevo desde la página de inicio de sesión.", "error");
  } else {
    document.querySelector("#page-title").textContent = config.title;
    document.querySelector("#page-subtitle").textContent = config.subtitle;
    document.title = `${config.title} · AuthCenter`;
    if (config.kind === "password") {
      document.querySelector("#account-email").value = emailAddress;
      document.querySelector("#password-submit").textContent = config.submit;
      passwordForm.hidden = false;
      document.querySelector("#new-password").focus();
    } else {
      document.querySelector("#confirm-detail").textContent = config.detail;
      document.querySelector("#confirm-submit").textContent = config.submit;
      if (isTheirs) {
        confirmForm.hidden = false;
        document.querySelector("#confirm-submit").focus();
      } else askForPassword();
    }
  }
  markReady();
}

await initialize();
