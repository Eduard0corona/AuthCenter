import {
  api, appendTheme, clearPendingSignIn, copyText, createPasskey, downloadText, getPasskey, groupSecret, isolated, PANEL_APPLICATION, passkeyErrorMessage,
  passwordProblem, readPendingSignIn, safeLocalPath, savePendingSignIn, serializeCredential, setCsrf, showLogo, status
} from "./shared.js";
import { createInvitation, INVITATION_PATH, keepInvitation, keptInvitation, PROVIDER_REQUIRED } from "./invitation.js";
import { qrSvg } from "./qr.js";

const message = document.querySelector("#status");
const application = document.querySelector("#application");
const email = document.querySelector("#email");
const password = document.querySelector("#password");
const views = [...document.querySelectorAll("[data-view]")];
const loginForm = document.querySelector("#login-form");
const forgotForm = document.querySelector("#forgot-form");
const mfaForm = document.querySelector("#mfa-form");
const totpForm = document.querySelector("#enroll-totp-form");
const backupView = document.querySelector("#backup-codes-view");
const passkeyEnrollView = document.querySelector("#enroll-passkey-view");
const passwordChangeForm = document.querySelector("#password-change-form");
const joinView = document.querySelector("#join-view");
const consentView = document.querySelector("#consent");
const entryView = document.querySelector("#entry-view");
const registerForm = document.querySelector("#register-form");
const providerView = document.querySelector("#provider-view");
const registerSentView = document.querySelector("#register-sent-view");

const params = new URLSearchParams(location.search);
const magicLinkPage = location.pathname === "/magic-link";
const invitationPage = location.pathname.replace(/\/$/, "") === INVITATION_PATH;
// One-time values leave the address bar at once so that a reload, the history or a shared
// link cannot replay them: an upstream result, its error, or an emailed sign-in token.
const federationResult = params.get("federation_result");
const federationError = params.get("federation_error");
const magicToken = magicLinkPage ? params.get("token") : null;
const magicEmail = magicLinkPage ? params.get("email") : null;
// An invitation lives for days. Replacing only the address would leave its link among the visits that
// the browser lists, for whoever comes next: going to the page without it takes its place there too.
if (invitationPage && params.has("token") && keepInvitation(params.get("token"))) {
  location.replace(INVITATION_PATH);
  await new Promise(() => { /* This page is over. */ });
}
if (federationResult || federationError || magicLinkPage) {
  for (const name of ["federation_result", "federation_error", "token", "email"]) params.delete(name);
  history.replaceState(null, "", `${magicLinkPage ? "/login" : location.pathname}${params.size ? `?${params}` : ""}`);
}

// A SAML sign-in request of an application AuthCenter is the identity provider of continues through
// the same steps as an OpenID Connect authorization, on its own endpoints and without consent.
let samlInteraction = params.has("saml_interaction");
let interactionId = params.get("interaction_id") ?? params.get("saml_interaction");
let returnUrl = params.get("return_url");
if (params.get("application")) application.value = params.get("application");
let mfaPendingToken = "";
let mfaMethod = "totp";
let useBackupCode = false;
let passwordChangeToken = "";
let enrollmentToken = "";
let joinToken = "";
let themeCode = "";
let leaving = false;
let expiryTimer = 0;
let stepTimer = 0;
// Whose session this page acts for.
let signedInId = null;
// The answer to the consent, and who gave it, while it waits for the step-up the client's application requires.
let pendingAnswer = null;

// The sign-in continues where the emailed link was requested, when it is opened in the same browser. A
// link of something else, perhaps of somebody else, is on its own: what was saved goes on waiting for its.
let isPendingOfAnother = false;
{
  // Read whatever the page is, so that one that expired does not stay.
  const pending = readPendingSignIn();
  isPendingOfAnother = magicLinkPage && pending !== null && !isOfLink(pending);
  if (magicLinkPage && pending && !isPendingOfAnother) {
    interactionId = pending.interactionId || null;
    samlInteraction = pending.saml === true && Boolean(interactionId);
    returnUrl = pending.returnUrl || null;
    if (pending.application) application.value = pending.application;
    if (pending.invitation) keepInvitation(pending.invitation.token);
  }
}

function isOfLink(pending) {
  const isSame = (one, other) => Boolean(one && other) && one.toLowerCase() === other.toLowerCase();
  const linked = params.get("application");
  if (pending.invitation) return isSame(pending.application, linked) && isSame(pending.invitation.email, magicEmail);
  // A link names its application, except when its code does not fit in an address.
  return !linked || isSame(pending.application, linked);
}

// Whatever took the sign-in of an invitation to another page, it goes on in the invitation's.
const hasInvitation = invitationPage || (!interactionId && returnUrl === INVITATION_PATH && Boolean(keptInvitation()));
if (hasInvitation) {
  [interactionId, samlInteraction, returnUrl] = [null, false, INVITATION_PATH];
  history.replaceState(null, "", INVITATION_PATH);
}

// Filled by initialize(); the handlers below are registered first and wait for it, so an early
// click or submit is never lost (nor submitted natively).
let interaction = null;
let options = null;
let passwordAllowed = true;
let magicLinkAllowed = false;
let federationAvailable = false;
let selfRegistrationAllowed = false;
let registeredEmail = "";
let isRegistering = false;
// Their provider was not enough to enter an account that nobody confirmed.
let recoversForProvider = false;
// The address whose provider could not be reached: sent again, it goes on with the other ways in.
let addressWithoutProvider = "";
let current = null;
let markReady;
const ready = new Promise(resolve => { markReady = resolve; });

// --- Views -----------------------------------------------------------------------------

function showView(view, focus) {
  for (const item of views) item.hidden = item !== view;
  document.querySelector("#restart").hidden = true;
  clearTimeout(stepTimer);
  (focus ?? view?.querySelector("input:not([type=hidden]):not([hidden]), button"))?.focus();
}

function backToLogin(text, type = "") {
  mfaPendingToken = passwordChangeToken = enrollmentToken = joinToken = "";
  pendingAnswer = null;
  password.value = "";
  for (const form of [mfaForm, totpForm, passwordChangeForm, forgotForm, registerForm]) form.reset?.();
  // The invitation may have something else to show than a sign-in, or not have been read yet.
  if (invitation && !invitation.asksToSignIn()) return void invitation.open(text, type);
  showView(loginForm, passwordAllowed && email.value ? password : email);
  status(message, text, type);
}

// A dead end: nothing on this page can continue the request.
function showBlocked(text) {
  showView(null);
  pendingAnswer = null;
  status(message, text, "error");
  // An authorization request can only be restarted from the application that sent it.
  document.querySelector("#restart").hidden = Boolean(interactionId);
  document.querySelector("#restart-link").href = loginPath();
}

function showUnavailable(text = "Esta solicitud de inicio de sesión expiró o se abrió en otro navegador. Vuelve a la aplicación e inténtalo de nuevo.") {
  showBlocked(text);
}

// An organization's application that is off. It says neither which one nor why, and offers no way out:
// signing in would not help, and the application may be off for what it did with people.
function showApplicationUnavailable() {
  clearTimeout(expiryTimer);
  showBlocked("Esta aplicación no está disponible ahora. Díselo a quien te la compartió.");
  document.querySelector("#restart").hidden = true;
}

// Each step shows how long its single-use token lasts; an expired step goes back to the start.
function expireStepAfter(seconds) {
  clearTimeout(stepTimer);
  if (seconds > 0) stepTimer = setTimeout(() => backToLogin("La verificación expiró. Inicia sesión de nuevo.", "error"), seconds * 1000);
}

function watchInteractionExpiry() {
  if (!interaction?.expiresAt) return;
  const remaining = Date.parse(interaction.expiresAt) - Date.now();
  clearTimeout(expiryTimer);
  expiryTimer = setTimeout(() => {
    if (!leaving) showUnavailable("La solicitud de inicio de sesión expiró. Vuelve a la aplicación para empezar de nuevo.");
  }, Math.max(0, remaining));
}

for (const button of document.querySelectorAll("[data-back]")) {
  button.addEventListener("click", () => backToLogin(""));
}

// --- Password sign-in ------------------------------------------------------------------

loginForm.addEventListener("submit", async event => {
  event.preventDefault();
  await ready;
  if (!email.validity.valid) return status(message, "Introduce un correo válido.", "error");
  // Home realm discovery first: an email of a federated domain signs in at its organization.
  if (normalizedEmail() !== addressWithoutProvider && await federateEmail(email.value)) return;
  if (!passwordAllowed && magicLinkAllowed && (invitation || options?.isExternal)) return requestMagicLink();
  if (!passwordAllowed) {
    return status(message, magicLinkAllowed
      ? "Esta aplicación no usa contraseñas. Pide un enlace de acceso a tu correo."
      : "Esta aplicación usa el inicio de sesión de tu organización y no encontramos uno para este correo.", "error");
  }
  if (!password.value) {
    password.focus();
    return status(message, "Introduce tu contraseña.", "error");
  }
  status(message, "Verificando credenciales…");
  try {
    const result = await api("/ui-api/session/login", {
      method: "POST",
      anyUser: true,
      body: JSON.stringify({ email: email.value, password: password.value, applicationCode: application.value })
    });
    await continueSignIn(result);
  } catch (error) { handleSignInError(error); }
});

passwordChangeForm.addEventListener("submit", async event => {
  event.preventDefault();
  await ready;
  const newPassword = document.querySelector("#new-password").value;
  const problem = passwordProblem(newPassword);
  if (problem) return status(message, problem, "error");
  if (newPassword !== document.querySelector("#confirm-password").value)
    return status(message, "Las contraseñas no coinciden.", "error");
  status(message, "Guardando tu nueva contraseña…");
  try {
    const result = await api("/ui-api/session/forced-change", {
      method: "POST",
      anyUser: true,
      body: JSON.stringify({ forcedChangePendingToken: passwordChangeToken, newPassword })
    });
    passwordChangeToken = "";
    passwordChangeForm.reset();
    await continueSignIn(result);
  } catch (error) { handleSignInError(error); }
});

const STEPS = ["requiresJoin", "requiresPasswordChange", "requiresMfa", "requiresMfaEnrollment", "requiresPasskeyEnrollment"];

// Each interactive step either finishes the sign-in or asks for the next one (joining the
// application, a second factor, enrolling the factor the application requires, or a mandatory
// password change). Pending tokens only live in this page's memory.
async function continueSignIn(result) {
  // What it asks for next goes under the title of the invitation, and joining the panel is only for whom it still invites.
  const asksForMore = STEPS.some(step => result[step]);
  if (asksForMore && invitation && !await invitation.goesOn()) {
    password.value = "";
    return;
  }
  if (result.requiresJoin) return showJoin(result);
  if (result.requiresPasswordChange) {
    passwordChangeToken = result.passwordChangeToken;
    showView(passwordChangeForm);
    expireStepAfter(result.expiresIn);
    return status(message, "Debes reemplazar tu contraseña temporal antes de continuar.");
  }
  if (result.requiresMfa) return showMfa(result);
  if (result.requiresMfaEnrollment) return startTotpEnrollment(result);
  if (result.requiresPasskeyEnrollment) return showPasskeyEnrollment(result);
  useSession(result);
  await finishLogin();
}

// First visit of an existing account to an application it may join. Nothing is granted until the
// person accepts and the rest of the sign-in is complete.
function showJoin(result) {
  joinToken = result.joinToken;
  document.querySelector("#join-description").textContent =
    `Vas a entrar a ${result.applicationName} con tu cuenta ${result.email}. Conocerá tu nombre y tu correo.`;
  const accept = document.querySelector("#join-continue");
  accept.disabled = false;
  showView(joinView, accept);
  expireStepAfter(result.expiresIn);
  status(message, "");
}

document.querySelector("#join-continue").addEventListener("click", async event => {
  const accept = event.currentTarget;
  accept.disabled = true; // The offer works once: a double click must not spend it twice.
  try {
    const result = await api("/ui-api/session/join", { method: "POST", anyUser: true, body: JSON.stringify({ joinToken }) });
    joinToken = "";
    await continueSignIn(result);
  } catch (error) {
    if (refusedWithInvitation(error)) return;
    // The server's answer spent the offer, except when the limit of attempts stopped the request before it.
    if (error.code && error.status !== 429) return backToLogin(signInMessages[error.code] ?? error.message, "error");
    accept.disabled = false;
    handleSignInError(error);
  }
});

// An invitation that ends takes away the entry that it gave: the page says so instead of inviting still.
function refusedWithInvitation({ code }) {
  if (!invitation || !["ACCESS_DENIED", "APP_NOT_FOUND", "APP_INACTIVE"].includes(code)) return false;
  password.value = "";
  invitation.open(signInMessages[code], "error");
  return true;
}

const signInMessages = {
  INVALID_CREDENTIALS: "El correo o la contraseña no son correctos.",
  INVALID_FORCED_CHANGE_TOKEN: "El cambio de contraseña expiró. Inicia sesión de nuevo.",
  EMAIL_CONFIRMATION_REQUIRED: "Confirma tu correo electrónico antes de iniciar sesión. Revisa tu bandeja de entrada.",
  APPROVAL_REQUIRED: "Tu acceso a esta aplicación está pendiente de aprobación.",
  APP_INACTIVE: "La aplicación no está activa.",
  EMAIL_OTP_SEND_FAILED: "No pudimos enviar el código. Inténtalo de nuevo en unos minutos.",
  PASSKEY_LIMIT_REACHED: "Alcanzaste el número máximo de passkeys. Elimina una desde tu portal.",
  INVALID_PASSKEY_ATTESTATION: "No pudimos registrar la passkey. Inténtalo de nuevo.",
  ACCOUNT_LOCKED: "Tu cuenta está bloqueada temporalmente por varios intentos fallidos. Inténtalo más tarde.",
  USER_INACTIVE: "Tu cuenta está inactiva.",
  EMAIL_NOT_CONFIRMED: "Confirma tu correo electrónico antes de iniciar sesión.",
  ACCESS_DENIED: "No tienes acceso a esta aplicación.",
  ACCESS_POLICY_DENIED: "La política de acceso de esta aplicación no permite este inicio de sesión.",
  PASSWORD_LOGIN_DISABLED: "Esta aplicación no permite iniciar sesión con contraseña.",
  PASSKEY_REQUIRED: "Esta aplicación exige una passkey. Usa \"Usar una passkey\" para continuar.",
  INVALID_MFA_CODE: "El código no es válido. Revisa que la hora de tu dispositivo sea correcta e inténtalo de nuevo.",
  INVALID_MFA_TOKEN: "La verificación expiró. Inicia sesión de nuevo.",
  TOKEN_ALREADY_USED: "Este paso ya se usó. Inicia sesión de nuevo.",
  INVALID_JOIN_TOKEN: "La solicitud expiró o ya se usó. Inicia sesión de nuevo.",
  INVALID_ENROLLMENT: "La configuración expiró. Inicia sesión de nuevo.",
  MFA_ALREADY_ENABLED: "La verificación en dos pasos ya está activa en tu cuenta. Inicia sesión de nuevo.",
  CREDENTIALS_CHANGED: "Los datos de acceso de tu cuenta acaban de cambiar. Inicia sesión de nuevo.",
  PASSKEY_CEREMONY_EXPIRED: "La operación con passkey expiró. Inténtalo de nuevo.",
  INVALID_PASSKEY_ASSERTION: "No pudimos verificar tu passkey. Inténtalo de nuevo.",
  INVALID_MAGIC_LINK_TOKEN: "El enlace de acceso no es válido o expiró. Pide uno nuevo.",
  WEAK_PASSWORD: "Esa contraseña no es segura: es muy común, usa tu nombre o tu correo, o no cumple los requisitos. Elige otra.",
  MFA_SETUP_REQUIRED: "Esta aplicación exige verificación en dos pasos.",
  APP_NOT_FOUND: "La aplicación no existe o no está activa.",
  REGISTRATION_CLOSED: "Esta aplicación no permite crear cuentas. Pide acceso a un administrador.",
  EMAIL_DOMAIN_NOT_ALLOWED: "Esta aplicación sólo acepta correos de ciertos dominios.",
  EMAIL_NOT_SUPPORTED: "Ese correo tiene caracteres que no admitimos (tildes, apóstrofos u otros símbolos). Usa otro correo.",
  VALIDATION_FAILED: "Revisa los datos: todos los campos son obligatorios y el correo debe ser válido."
};

// The organization turned passwords off with this page open: it goes on with what there is now.
async function showWithoutPasswords() {
  const text = "Esta aplicación ya no usa contraseñas. Pulsa «Continuar» y te enviaremos un enlace.";
  const typed = registerForm.hidden ? email.value : document.querySelector("#register-email").value;
  options = null;
  password.value = "";
  if (invitation) return invitation.open(text, "error");
  if (interaction) {
    interaction = await loadInteractionContext();
    if (!interaction) return showUnavailable();
  }
  await useApplication();
  email.value = typed;
  backToLogin(text, "error");
}

function handleSignInError(error) {
  if (refusedWithInvitation(error)) return;
  if (error.code === "PASSWORD_LOGIN_DISABLED" && options?.isExternal) return showWithoutPasswords();
  if (error.status === 429) return status(message, "Demasiados intentos. Espera un momento e inténtalo de nuevo.", "error");
  if (["INVALID_MFA_TOKEN", "TOKEN_ALREADY_USED", "INVALID_ENROLLMENT", "INVALID_FORCED_CHANGE_TOKEN", "INVALID_JOIN_TOKEN", "MFA_ALREADY_ENABLED", "CREDENTIALS_CHANGED"].includes(error.code))
    return backToLogin(signInMessages[error.code], "error");
  if (["APP_NOT_FOUND", "APP_INACTIVE"].includes(error.code) && interaction?.isExternal) return showApplicationUnavailable();
  status(message, signInMessages[error.code] ?? error.message, "error");
}

// --- Forgot password and emailed sign-in links -------------------------------------------

document.querySelector("#forgot-link").addEventListener("click", async () => {
  await ready;
  document.querySelector("#forgot-email").value = email.value;
  showView(forgotForm);
  status(message, "");
});

forgotForm.addEventListener("submit", async event => {
  event.preventDefault();
  await ready;
  const address = document.querySelector("#forgot-email");
  if (!address.validity.valid) return status(message, "Introduce un correo válido.", "error");
  try {
    await api("/api/auth/forgot-password", { method: "POST", anyUser: true, body: JSON.stringify({ email: address.value, applicationCode: application.value }) });
    email.value = address.value;
    // There whoever has no password gets their first one, and goes on where they were. Internal applications give none.
    if (invitation || isOfOrganizations() || recoversForProvider) saveSignIn();
    if (recoversForProvider)
      return backToLogin("Si puedes recuperar la cuenta de ese correo, te enviamos un mensaje para que sea sólo tuya. Abre su enlace en este navegador para continuar aquí.", "success");
    backToLogin(isOfOrganizations()
      ? "Si hay una cuenta con ese correo que puede usar contraseña, te enviamos un enlace para elegir una nueva. Revisa tu bandeja de entrada."
      : "Si el correo corresponde a una cuenta con contraseña, te enviamos un enlace para restablecerla. Revisa tu bandeja de entrada.", "success");
  } catch (error) { handleSignInError(error); }
});

/** The application of an organization, or the panel where organizations manage theirs. */
function isOfOrganizations() {
  return options?.isExternal === true || application.value === PANEL_APPLICATION;
}

document.querySelector("#magic-link").addEventListener("click", async () => {
  await ready;
  await requestMagicLink();
});

async function requestMagicLink() {
  if (invitation && !await invitation.isStillOpen()) return;
  if (!email.validity.valid || !email.value) {
    email.focus();
    return status(message, "Introduce tu correo para enviarte un enlace de acceso.", "error");
  }
  try {
    await api("/api/auth/magic-link/request", { method: "POST", anyUser: true, body: JSON.stringify({ email: email.value, applicationCode: application.value }) });
    saveSignIn();
    const next = invitation ? "continuar aquí, o vuelve a abrir la invitación desde su correo." : "continuar aquí.";
    // An organization's also reaches whoever is only invited, and never somebody without an account: the
    // same is said to everybody, since the page may not tell which they are.
    const whom = options?.isExternal ? "Si hay una cuenta con ese correo que puede entrar en esta aplicación" : "Si el correo tiene acceso a esta aplicación";
    const newcomers = options?.isExternal && !invitation && !selfRegistrationAllowed ? " Si aún no tienes cuenta, sólo puedes crearla desde el correo de una invitación." : "";
    status(message, `${whom}, te enviamos un enlace. Ábrelo en este navegador para ${next}${newcomers}`, "success");
  } catch (error) { handleSignInError(error); }
}

async function redeemMagicLink(token) {
  if (!token) return showBlocked("El enlace de acceso está incompleto. Pide uno nuevo.");
  status(message, "Verificando tu enlace de acceso…");
  try {
    const result = await api("/ui-api/session/magic-link", { method: "POST", anyUser: true, body: JSON.stringify({ token }) });
    endPendingSignIn();
    await continueSignIn(result);
  } catch (error) {
    endPendingSignIn();
    if (refusedWithInvitation(error)) return;
    if (["INVALID_MAGIC_LINK_TOKEN", "TOKEN_ALREADY_USED", "APP_NOT_FOUND"].includes(error.code))
      return backToLogin(error.code === "TOKEN_ALREADY_USED" ? "Este enlace de acceso ya se usó. Pide uno nuevo." : signInMessages.INVALID_MAGIC_LINK_TOKEN, "error");
    handleSignInError(error);
  }
}

// Remembers, in this browser only, which request the emailed link should continue.
function saveSignIn() {
  savePendingSignIn({
    interactionId,
    saml: samlInteraction,
    application: application.value,
    returnUrl: interactionId ? null : returnUrl,
    // The tab that the link opens does not have it.
    invitation: invitation ? { token: keptInvitation(), email: invitation.email() } : null
  });
}

function endPendingSignIn() {
  if (!isPendingOfAnother) clearPendingSignIn();
}

// --- Creating an account ------------------------------------------------------------------

document.querySelector("#register-link").addEventListener("click", async () => {
  await ready;
  registerForm.reset();
  document.querySelector("#register-email").value = email.value;
  const name = options?.applicationName;
  document.querySelector("#register-description").textContent = name
    ? `Con esta cuenta entrarás a ${name}.`
    : "Con esta cuenta entrarás a la aplicación.";
  showView(registerForm);
  status(message, "");
});

registerForm.addEventListener("submit", async event => {
  event.preventDefault();
  await ready;
  if (isRegistering) return;
  const fullName = document.querySelector("#register-name").value.trim();
  const address = document.querySelector("#register-email");
  const newPassword = document.querySelector("#register-password").value;
  const asksPassword = document.querySelector("#register-password").required;
  if (!fullName) {
    document.querySelector("#register-name").focus();
    return status(message, "Escribe tu nombre.", "error");
  }
  if (!address.value || !address.validity.valid) {
    address.focus();
    return status(message, "Introduce un correo válido.", "error");
  }
  const problem = asksPassword ? passwordProblem(newPassword) : null;
  if (problem) return status(message, problem, "error");
  if (asksPassword && newPassword !== document.querySelector("#register-confirm").value)
    return status(message, "Las contraseñas no coinciden.", "error");
  status(message, "Creando tu cuenta…");
  isRegistering = true;
  try {
    const result = invitation ? await invitation.register(fullName, newPassword) : await api("/ui-api/session/register", {
      method: "POST",
      anyUser: true,
      body: JSON.stringify({ fullName, email: address.value, password: newPassword, applicationCode: application.value })
    });
    if (!result) return;
    email.value = address.value;
    if (invitation) {
      await continueSignIn(result);
      return invitation.registered();
    }
    registerForm.reset();
    if (result.confirmationRequired) return showRegistrationSent(email.value);
    if (result.approvalRequired)
      return backToLogin("Creamos tu cuenta. Un administrador debe aprobar tu acceso a esta aplicación antes de que puedas entrar.", "success");
    await continueSignIn(result);
  } catch (error) {
    if (error.code === "ORGANIZATION_PROVIDER_REQUIRED") await showProviderOf(address.value);
    else handleSignInError(error);
  } finally { isRegistering = false; }
});

// The same answer whether the address is new or already has an account: the email tells which.
function showRegistrationSent(address) {
  registeredEmail = address;
  saveSignIn();
  document.querySelector("#register-sent-description").textContent =
    `Te enviamos un mensaje a ${address}. Ábrelo en este navegador para confirmar tu correo y continuar. Si ya tenías una cuenta, el mensaje te dice cómo entrar.`;
  showView(registerSentView, document.querySelector("#register-resend"));
  status(message, "");
}

document.querySelector("#register-resend").addEventListener("click", async () => {
  await ready;
  try {
    await api("/api/auth/resend-email-confirmation", {
      method: "POST",
      anyUser: true,
      body: JSON.stringify({ email: registeredEmail, applicationCode: application.value })
    });
    // There it is another email: whoever registers again with the same address may not be whoever did it first.
    status(message, isOfOrganizations() ? "Si tu correo aún no está confirmado, te enviamos otro mensaje para confirmarlo." : "Si tu correo aún no está confirmado, te lo enviamos otra vez.", "success");
  } catch (error) { handleSignInError(error); }
});

// --- Second factor ---------------------------------------------------------------------

function showMfa(result) {
  mfaPendingToken = result.mfaPendingToken;
  mfaMethod = result.mfaMethod === "email" ? "email" : "totp";
  setBackupMode(false);
  showView(mfaForm, document.querySelector("#mfa-code"));
  expireStepAfter(result.expiresIn);
  status(message, "Completa la verificación adicional.");
  // An email factor gets its code right away; the button sends another one.
  if (mfaMethod === "email") sendEmailCode();
}

function setBackupMode(enabled) {
  useBackupCode = enabled;
  const code = document.querySelector("#mfa-code");
  code.value = "";
  code.inputMode = enabled ? "text" : "numeric";
  code.autocomplete = enabled ? "off" : "one-time-code";
  document.querySelector("#mfa-label").textContent = enabled ? "Código de respaldo" : "Código de verificación";
  document.querySelector("#mfa-description").textContent = enabled
    ? "Escribe uno de los códigos de respaldo que guardaste al activar la verificación."
    : mfaMethod === "email"
      ? "Te enviamos un código de 6 dígitos a tu correo. Escríbelo para continuar."
      : "Introduce el código de 6 dígitos de tu app de autenticación.";
  document.querySelector("#mfa-use-backup").textContent = enabled
    ? (mfaMethod === "email" ? "Usar el código del correo" : "Usar la app de autenticación")
    : "Usar un código de respaldo";
  document.querySelector("#mfa-send-email").hidden = enabled || mfaMethod !== "email";
}

document.querySelector("#mfa-use-backup").addEventListener("click", () => {
  setBackupMode(!useBackupCode);
  document.querySelector("#mfa-code").focus();
});

document.querySelector("#mfa-send-email").addEventListener("click", () => sendEmailCode(true));

async function sendEmailCode(again = false) {
  try {
    await api("/ui-api/session/mfa/email-otp", { method: "POST", anyUser: true, body: JSON.stringify({ mfaPendingToken }) });
    status(message, again ? "Te enviamos un código nuevo." : "Te enviamos un código a tu correo.", "success");
  } catch (error) { handleSignInError(error); }
}

mfaForm.addEventListener("submit", async event => {
  event.preventDefault();
  await ready;
  const code = document.querySelector("#mfa-code").value.trim();
  if (!code) return status(message, "Escribe el código.", "error");
  try {
    const result = await api("/ui-api/session/mfa", {
      method: "POST",
      anyUser: true,
      body: JSON.stringify({
        mfaPendingToken,
        totpCode: !useBackupCode && mfaMethod === "totp" ? code : null,
        emailOtpCode: !useBackupCode && mfaMethod === "email" ? code : null,
        backupCode: useBackupCode ? code : null,
        trustDevice: false
      })
    });
    mfaPendingToken = "";
    await continueSignIn(result);
  } catch (error) { handleSignInError(error); }
});

// --- Enrolling the factor the application requires ---------------------------------------

async function startTotpEnrollment(result) {
  enrollmentToken = result.enrollmentToken;
  status(message, "Preparando la verificación en dos pasos…");
  let setup;
  try {
    setup = await api("/ui-api/session/mfa/enrollment/start", { method: "POST", anyUser: true, body: JSON.stringify({ enrollmentToken }) });
  } catch (error) { return handleSignInError(error); }
  const qr = document.querySelector("#totp-qr");
  qr.replaceChildren(qrSvg(setup.totpUri, "Código QR para configurar tu app de autenticación"));
  document.querySelector("#totp-secret").textContent = groupSecret(setup.secretBase32);
  document.querySelector("#totp-open").href = setup.totpUri;
  document.querySelector("#totp-copy").onclick = async () =>
    status(message, await copyText(setup.secretBase32) ? "Clave copiada." : "Copia la clave manualmente.", "success");
  showView(totpForm, document.querySelector("#totp-code"));
  expireStepAfter(result.expiresIn);
  status(message, "Esta aplicación exige verificación en dos pasos. Configúrala para continuar.");
}

totpForm.addEventListener("submit", async event => {
  event.preventDefault();
  await ready;
  const code = document.querySelector("#totp-code").value.trim();
  if (!/^\d{6}$/.test(code)) return status(message, "Escribe el código de 6 dígitos que muestra la app.", "error");
  try {
    const result = await api("/ui-api/session/mfa/enrollment/complete", { method: "POST", anyUser: true, body: JSON.stringify({ enrollmentToken, totpCode: code }) });
    enrollmentToken = "";
    if (result.requiresJoin) {
      document.querySelector("#totp-code").value = "";
      return showJoin(result);
    }
    useSession(result);
    showBackupCodes(result.backupCodes);
  } catch (error) {
    document.querySelector("#totp-code").value = "";
    handleSignInError(error);
  }
});

function showBackupCodes(codes) {
  const list = document.querySelector("#backup-codes-list");
  list.replaceChildren(...codes.map(code => { const item = document.createElement("li"); item.textContent = code; return item; }));
  const text = codes.join("\n");
  document.querySelector("#backup-copy").onclick = async () =>
    status(message, await copyText(text) ? "Códigos copiados." : "Copia los códigos manualmente.", "success");
  document.querySelector("#backup-download").onclick = () => downloadText("codigos-de-respaldo.txt", `${text}\n`);
  const saved = document.querySelector("#backup-saved");
  const next = document.querySelector("#backup-continue");
  saved.checked = false;
  next.disabled = true;
  saved.onchange = () => { next.disabled = !saved.checked; };
  next.onclick = () => finishLogin();
  showView(backupView, saved);
  status(message, "Verificación en dos pasos activada.", "success");
}

function showPasskeyEnrollment(result) {
  enrollmentToken = result.enrollmentToken;
  document.querySelector("#enroll-passkey-description").textContent =
    "Esta aplicación exige una passkey, resistente al phishing. Créala con el desbloqueo de este dispositivo o una llave de seguridad.";
  const create = document.querySelector("#enroll-passkey-create");
  create.textContent = "Crear passkey";
  create.onclick = enrollPasskey;
  showView(passkeyEnrollView, create);
  expireStepAfter(result.expiresIn);
  status(message, "");
}

async function enrollPasskey() {
  if (!window.PublicKeyCredential) return status(message, "Este navegador no admite passkeys. Usa otro navegador o dispositivo.", "error");
  try {
    status(message, "Sigue las indicaciones de tu dispositivo…");
    const options = await api("/ui-api/session/passkey/enrollment/options", { method: "POST", anyUser: true, body: JSON.stringify({ enrollmentToken }) });
    const credential = await createPasskey(options.publicKey);
    await api("/ui-api/session/passkey/enrollment/complete", {
      method: "POST",
      anyUser: true,
      body: JSON.stringify({ enrollmentToken, credentialJson: serializeCredential(credential), name: "Passkey" })
    });
    enrollmentToken = "";
    clearTimeout(stepTimer);
    // The new passkey is also the sign-in the application asked for.
    document.querySelector("#enroll-passkey-description").textContent = "Passkey creada. Úsala ahora para completar el inicio de sesión.";
    const create = document.querySelector("#enroll-passkey-create");
    create.textContent = "Continuar con mi passkey";
    create.onclick = () => signInWithPasskey();
    create.focus();
    status(message, "Passkey registrada.", "success");
  } catch (error) {
    if (error.code) return handleSignInError(error);
    status(message, passkeyErrorMessage(error), "error");
  }
}

// --- Passkey sign-in -------------------------------------------------------------------

document.querySelector("#passkey").addEventListener("click", async () => {
  await ready;
  await signInWithPasskey();
});

// The email is optional: without it the browser offers the passkeys it holds for this site.
async function signInWithPasskey() {
  if (!window.PublicKeyCredential) return status(message, "Este navegador no admite passkeys.", "error");
  if (email.value && !email.validity.valid) return status(message, "Introduce un correo válido o déjalo vacío.", "error");
  try {
    status(message, "Esperando tu passkey…");
    const challenge = await api("/ui-api/session/passkey/options", {
      method: "POST", anyUser: true, body: JSON.stringify({ email: email.value || null, applicationCode: application.value })
    });
    const credential = await getPasskey(challenge.publicKey);
    const result = await api("/ui-api/session/passkey/complete", {
      method: "POST",
      anyUser: true,
      body: JSON.stringify({ interactionId: challenge.interactionId, credentialJson: serializeCredential(credential) })
    });
    await continueSignIn(result);
  } catch (error) {
    if (error.code) return handleSignInError(error);
    status(message, passkeyErrorMessage(error), "error");
  }
}

// --- Sessions --------------------------------------------------------------------------

function useSession({ user, csrfToken }) {
  signedInId = user.id;
  setCsrf(csrfToken, user.id);
}

async function currentSession() {
  try {
    const session = await api("/ui-api/session");
    useSession(session);
    return session;
  } catch { return null; /* An anonymous visit is expected. */ }
}

async function resumeExistingSession() {
  if (!current) return false;
  if (!email.value && current.user.email) email.value = current.user.email;
  // Authorization requests are checked against the client's application by the server. A direct
  // visit only reuses a session issued for the requested application; otherwise the user signs
  // in to it, which continues the same single sign-on session. What a direct visit ends in is never
  // for a session that an organization opened: it would only come back here.
  if (!interactionId && (current.organizationOnly || !current.user.applications.includes(application.value))) return false;
  await finishLogin();
  return true;
}

// --- Enterprise federation ---------------------------------------------------------------

// Federation requested by the client: idp names the provider, domain_hint lets home realm
// discovery pick it. Returns true when there is a provider, and so nothing else to do here: the
// browser is on its way to it, or the page says why not.
async function federateFromHints() {
  if (interaction?.identityProvider) return startFederation(interaction.identityProvider);
  if (interaction?.domainHint) return federate({ domain: interaction.domainHint });
  return false;
}

async function federateEmail(value) {
  if (!federationAvailable) return false;
  return federate({ email: value });
}

async function federate(hint, options) {
  const provider = await discover(hint);
  return provider ? startFederation(provider, options) : false;
}

const normalizedEmail = () => email.value.trim().toLowerCase();

async function discover(hint) {
  try {
    const route = await api("/ui-api/session/federation/discover", {
      method: "POST",
      anyUser: true,
      body: JSON.stringify({ ...hint, ...targetOfSignIn() })
    });
    return route.federated ? route.provider : null;
  } catch (error) {
    if (error.status === 429) status(message, "Demasiados intentos. Espera un momento e inténtalo de nuevo.", "error");
    return null;
  }
}

async function startFederation(provider, { isOnlyWay = false } = {}) {
  status(message, `Redirigiendo a ${provider.name}…`);
  try {
    const result = await api("/ui-api/session/federation/start", {
      method: "POST",
      anyUser: true,
      body: JSON.stringify({
        providerId: provider.id,
        ...targetOfSignIn(),
        returnUrl: federationReturnUrl(),
        loginHint: email.value || undefined
      })
    });
    leaving = true;
    location.assign(result.redirectUrl);
  } catch (error) {
    if (error.status === 429) status(message, "Demasiados intentos. Espera un momento e inténtalo de nuevo.", "error");
    else {
      // Of a request that ended, or is of another browser, there is nothing to go on with.
      const canGoOn = !isOnlyWay && !["INVALID_INTERACTION", "INTERACTION_BINDING_MISMATCH"].includes(error.code);
      const otherWay = canGoOn ? otherWayIn() : "";
      // Without another way, each time tries the provider again.
      if (otherWay) addressWithoutProvider = normalizedEmail();
      await showFederationError(error.code, error.message, otherWay);
    }
  }
  return true;
}

// It may still be the only one for them, which is not known until they sign in.
function otherWayIn() {
  if (passwordAllowed) return " Mientras tanto, puedes probar con tu contraseña.";
  return magicLinkAllowed ? " Mientras tanto, puedes pedir un enlace de acceso a tu correo." : "";
}

// The application of the sign-in: the authorization request's, or the one of a direct visit. A
// SAML request names its application through the context the page already loaded.
function targetOfSignIn() {
  return interactionId && !samlInteraction ? { interactionId } : { applicationCode: application.value };
}

function interactionPath(suffix = "") {
  return `${samlInteraction ? "/saml/idp/interactions" : "/oauth/interactions"}/${encodeURIComponent(interactionId)}${suffix}`;
}

// Where an upstream identity provider sends the browser back: the SAML request continues here.
function federationReturnUrl() {
  if (samlInteraction) return `/login?saml_interaction=${encodeURIComponent(interactionId)}`;
  return interactionId ? undefined : returnUrl || undefined;
}

// Back from the identity provider: this browser redeems the result, and the application's
// policy and second factor apply exactly as after a password.
async function completeFederation(handle) {
  status(message, "Completando el inicio de sesión con tu organización…");
  try {
    const result = await api("/ui-api/session/federation/complete", {
      method: "POST",
      body: JSON.stringify({ handle })
    });
    await continueSignIn(result);
  } catch (error) { await showFederationError(error.code, error.message); }
}

const federationMessages = {
  FEDERATION_STATE_INVALID: "El inicio de sesión con tu organización expiró o ya se usó. Vuelve a intentarlo.",
  FEDERATION_RESULT_INVALID: "El inicio de sesión con tu organización expiró o ya se usó. Vuelve a intentarlo.",
  INTERACTION_BINDING_MISMATCH: "Este inicio de sesión se inició en otro navegador. Vuelve a la aplicación e inténtalo de nuevo.",
  FEDERATION_CANCELLED: "Cancelaste el inicio de sesión en tu organización.",
  FEDERATION_EMAIL_NOT_VERIFIED: "Tu organización no confirmó tu correo electrónico, así que no podemos vincular tu cuenta.",
  ACCOUNT_LINKING_REQUIRED: "Ya existe una cuenta con este correo. Si es tuya, inicia sesión con ella y vincula tu organización desde tu portal. Si ahí no aparece, o no la creaste tú, usa «¿Olvidaste tu contraseña?» para que sea sólo tuya, y vuelve a entrar con tu organización.",
  REGISTRATION_CLOSED: "Esta aplicación no permite crear cuentas. Pide acceso a un administrador.",
  JIT_PROVISIONING_DISABLED: "Tu cuenta aún no está habilitada en esta aplicación. Solicita acceso a tu administrador.",
  ACCESS_DENIED: "No tienes acceso a esta aplicación.",
  USER_INACTIVE: "Tu cuenta está inactiva.",
  ACCESS_POLICY_DENIED: "La política de acceso de esta aplicación no permite este inicio de sesión.",
  PASSKEY_REQUIRED: "Esta aplicación exige una passkey. Usa \"Usar una passkey\" para continuar.",
  FEDERATION_PROVIDER_NOT_FOUND: "El proveedor de identidad de tu organización no está disponible para esta aplicación.",
  FEDERATION_CALLBACK_NOT_HOSTED: "El proveedor de identidad de tu organización no está disponible en este momento.",
  OIDC_DISCOVERY_FAILED: "El proveedor de identidad de tu organización no está disponible en este momento.",
  SAML_NOT_CONFIGURED: "El proveedor de identidad de tu organización no está disponible en este momento.",
  INVALID_INTERACTION: "Esta solicitud de inicio de sesión expiró o se abrió en otro navegador. Vuelve a la aplicación e inténtalo de nuevo.",
  JIT_PROVISIONING_FAILED: "No pudimos crear tu cuenta con los datos que envió tu empresa. Avisa a quien administra su acceso.",
  ORGANIZATION_PROVIDER_REQUIRED: PROVIDER_REQUIRED,
  ORGANIZATION_EMAIL_NOT_ALLOWED: "La cuenta que elegiste no es de tu empresa. Prueba con la del trabajo.",
  ORGANIZATION_EMAIL_MISSING: "El acceso de tu empresa no nos dio tu correo. Avisa a quien lo administra.",
  ORGANIZATION_GOOGLE_ACCOUNT_REQUIRED: "Entra con la cuenta de Google de tu empresa, no con una personal.",
  ORGANIZATION_SECOND_FACTOR_REQUIRED: "Esta aplicación pide un segundo factor y el acceso de tu empresa no lo incluye. Avisa a quien lo administra."
};

// Where the provider is the only way in, the page offers it again. What else there is to do is only said on the sign-in form.
async function showFederationError(code, fallback, otherWay = "") {
  const text = federationMessages[code]
    ?? (fallback && !/^(OIDC|SAML|INVALID_SAML|INVALID_OIDC|FEDERATION_UPSTREAM)/.test(code ?? "") ? fallback : "Tu organización no pudo completar el inicio de sesión. Si continúa, contacta a soporte.");
  // The button of the passkey is only on the sign-in form.
  const textForProvider = code === "PASSKEY_REQUIRED" ? "Esta aplicación exige una passkey y el acceso de tu empresa no la incluye. Avisa a quien lo administra." : text;
  if (invitation?.needsProvider()) return invitation.showProvider(textForProvider, "error");
  if (refusedWithInvitation({ code })) return;
  // What that one tells them to do is on the sign-in form.
  const provider = code === "ACCOUNT_LINKING_REQUIRED" ? null : (await loadInteraction())?.requiredProvider;
  if (provider) return showProvider(provider, { text: textForProvider, type: "error" });
  backToLogin(text + otherWay, "error");
  if (code !== "ACCOUNT_LINKING_REQUIRED") return;
  // An application that only takes the provider does not offer it otherwise.
  recoversForProvider = true;
  document.querySelector("#forgot-link").hidden = loginForm.querySelector(".link-row").hidden = false;
}

// --- The organizations that take no other way in -------------------------------------------

// What they signed in with is good for the rest of their account, so going to the provider is theirs to
// decide. By itself the page would go to it and back for ever when it answers with somebody else.
function showProvider(provider, { enter = () => startFederation(provider), text = "", type = "" } = {}) {
  const go = document.querySelector("#provider-continue");
  go.replaceChildren(providerLabel(provider.name));
  go.onclick = enter;
  showView(providerView, document.querySelector("#provider-title"));
  status(message, text, type);
}

/** The name is the organization's: only ever written as text. In one element, or the button lays out each piece apart. */
function providerLabel(name) {
  const label = document.createElement("span");
  label.append("Entrar con el acceso de ", isolated(name));
  return label;
}

document.querySelector("#provider-other").addEventListener("click", () => {
  email.value = "";
  backToLogin("");
});

// The address was refused before there was anybody: only its provider says whose it is.
async function showProviderOf(address) {
  registerForm.reset();
  email.value = address;
  const provider = await discover({ email: address });
  // From the form the same address goes to the provider too.
  if (!provider) return backToLogin(PROVIDER_REQUIRED, "error");
  showProvider(provider, { enter: () => enterWithProvider(address) });
}

// Unlike on the sign-in form, whoever was told to do this has nothing else to go on with.
async function enterWithProvider(address) {
  status(message, "");
  if (await federate({ email: address }, { isOnlyWay: true }) || message.textContent) return;
  await showFederationError("FEDERATION_PROVIDER_NOT_FOUND");
}

// The portal is the person's own account, which the provider of no organization opens.
function opensTheirAccount() {
  return !interactionId && options?.isExternal === true && safeLocalPath(returnUrl, location.origin, "/portal").split(/[?#]/)[0] === "/portal";
}

function explainTheirAccount() {
  const ways = [passwordAllowed && "tu contraseña", magicLinkAllowed && "un enlace a tu correo", window.PublicKeyCredential && "una passkey"].filter(Boolean);
  const first = passwordAllowed ? " Si no tienes contraseña, créala con «¿Olvidaste tu contraseña?»." : "";
  // They have an account, and with the address of the organization this would end in its provider.
  document.querySelector("#register-prompt").hidden = true;
  status(message, `El acceso de tu empresa no abre tu cuenta de AuthCenter: entra con ${new Intl.ListFormat("es", { type: "disjunction" }).format(ways)}.${first}`);
}

// --- Finishing: consent, step-up and the redirect back to the application ------------------

async function finishLogin() {
  clearTimeout(stepTimer);
  endPendingSignIn();
  if (invitation) return invitation.signedIn();
  if (!interactionId) {
    leaving = true;
    return location.replace(safeLocalPath(returnUrl, location.origin, "/portal"));
  }
  // The step-up may have been a whole sign-in, and of somebody else: they were not asked yet.
  const answer = pendingAnswer;
  pendingAnswer = null;
  return answer?.personId === signedInId ? completeConsent(answer.consent, answer.personId) : showConsent();
}

// The client's application asked for a stronger sign-in than the current session: verify a
// second factor (or enroll the one it requires) without signing in again, then complete the
// same request.
async function startStepUp() {
  showView(null);
  let result;
  try {
    result = await api(interactionPath("/step-up"), { method: "POST" });
  } catch (error) {
    if (error.code === "PASSKEY_REQUIRED") {
      showView(loginForm, document.querySelector("#passkey"));
      return status(message, "Esta aplicación exige una passkey. Usa \"Usar una passkey\" para continuar.");
    }
    if (error.code === "ACCESS_DENIED")
      return showBlocked("La política de acceso de esta aplicación no permite este inicio de sesión.");
    return handleInteractionError(error);
  }
  if (!result.stepUpRequired) return finishLogin();
  status(message, "Esta aplicación requiere una verificación adicional.");
  await continueSignIn(result);
}

async function loadInteractionContext() {
  try { return await api(interactionPath("/context")); }
  catch { return null; }
}

async function loadLoginOptions() {
  try { return await api(`/ui-api/session/login-options?applicationCode=${encodeURIComponent(application.value || "AUTHCENTER")}`); }
  catch { return null; }
}

/** What the server says of the request to whoever is signed in. Null if it says nothing. */
async function loadInteraction() {
  if (!interactionId || samlInteraction || !signedInId) return null;
  try { return await api(interactionPath()); }
  catch { return null; }
}

async function requireFreshSignIn(details) {
  const provider = (details ?? await loadInteraction())?.requiredProvider;
  if (provider) return showProvider(provider);
  backToLogin("Por seguridad, vuelve a iniciar sesión para continuar.");
}

function handleInteractionError(error) {
  if (error.code === "LOGIN_REQUIRED") return requireFreshSignIn();
  if (error.code === "ORGANIZATION_SECOND_FACTOR_REQUIRED") return backToLogin(federationMessages[error.code], "error");
  if (error.code === "INVALID_CLIENT" && interaction?.isExternal) return showApplicationUnavailable();
  if (["INVALID_INTERACTION", "INTERACTION_BINDING_MISMATCH", "INVALID_CLIENT"].includes(error.code)) return showUnavailable();
  status(message, error.message, "error");
}

async function showConsent() {
  // SAML applications are registered by an administrator: there is no consent to ask for.
  if (samlInteraction) return completeConsent(true);
  let details;
  try { details = await api(interactionPath()); }
  catch (error) { return handleInteractionError(error); }
  if (details.requiresReauthentication) return requireFreshSignIn(details);
  // Nobody was asked. An organization's application needs that known, in case there is something to ask by then.
  if (!details.requiresConsent) return completeConsent(details.external ? undefined : true);
  if (details.external) return showEntry(details);
  showView(consentView, document.querySelector("#consent-allow"));
  status(message, "");
  document.querySelector("#consent-description").textContent = `${details.clientDisplayName} solicita acceso a ${details.applicationName}.`;
  const scopes = document.querySelector("#consent-scopes");
  scopes.replaceChildren(...details.scopes.map(scope => {
    const badge = document.createElement("span"); badge.className = "badge"; badge.textContent = scope; return badge;
  }));
  document.querySelector("#consent-allow").onclick = () => completeConsent(true);
  document.querySelector("#consent-deny").onclick = () => completeConsent(false);
}

// Whom the entry page asked: the account whose address it shows.
let entryPersonId = null;

// What the organization behind the application would get, before it gets anything. Its names are only
// ever written as text. The title takes the focus: a key still pressed from signing in must not accept.
function showEntry({ external, scopes }) {
  entryPersonId = external.personId;
  const origin = document.querySelector("#entry-origin");
  origin.replaceChildren(...originOf(external));
  origin.classList.toggle("notice", !external.verifiedDomain);
  if (external.blockedCode) return showEntryProblem(external.blockedCode);
  const data = dataOf({ scopes, email: external.email });
  document.querySelector("#entry-organization").textContent = data.length
    ? `${external.organizationName} recibirá:`
    : `${external.organizationName} no recibirá tu nombre ni tu correo.`;
  document.querySelector("#entry-data").replaceChildren(...data.map(text => {
    const item = document.createElement("li"); item.textContent = text; return item;
  }));
  const account = document.querySelector("#entry-account");
  account.textContent = `Entras con tu cuenta ${external.email}.`;
  account.hidden = scopes.includes("email");
  showEntryPart("#entry-request");
}

/** What an application gets of the person with these scopes. */
function dataOf({ scopes, email: address }) {
  return [...(scopes.includes("profile") ? ["Tu nombre"] : []), ...(scopes.includes("email") ? [`Tu correo, ${address}`] : [])];
}

/** What AuthCenter knows of whose the application is, in pieces: a name written from right to left must not disorder what follows it. */
function originOf({ organizationName, inTesting, verifiedDomain, redirectHost }) {
  if (inTesting) return [document.querySelector("#testing-notice").textContent];
  const [organization, address] = [organizationName, verifiedDomain ?? redirectHost].map(isolated);
  return verifiedDomain
    ? ["AuthCenter comprobó que ", organization, " controla ", address, "."]
    : ["AuthCenter ya no puede comprobar que esta dirección sea de ", organization, ": ", address, "."];
}

const entryProblems = {
  APPLICATION_TEST_LIMIT_REACHED: "Esta aplicación está en pruebas y ya llegó a su límite de personas. Díselo a quien te la compartió.",
  EMAIL_NOT_CONFIRMED: "Confirma tu correo para entrar: abre el enlace del mensaje que te enviamos."
};

function showEntryProblem(code) {
  document.querySelector("#entry-problem-text").textContent = entryProblems[code];
  showEntryPart("#entry-problem");
}

function showEntryPart(part) {
  for (const id of ["#entry-request", "#entry-problem"]) document.querySelector(id).hidden = id !== part;
  const title = document.querySelector("#entry-title");
  // Read with the title, which takes the focus: nothing else announces the refusal, nor whose the application is.
  title.setAttribute("aria-describedby", part === "#entry-problem" ? "entry-origin entry-problem-text" : "entry-origin");
  title.textContent = `Entrar a ${interaction.applicationName}`;
  showView(entryView, title);
  status(message, "");
}

for (const [id, consent] of [["#entry-accept", true], ["#entry-decline", false], ["#entry-return", false]]) {
  document.querySelector(id).addEventListener("click", async () => {
    const buttons = [...entryView.querySelectorAll("button")];
    for (const button of buttons) button.disabled = true;
    await completeConsent(consent, entryPersonId);
    if (!leaving) for (const button of buttons) button.disabled = false;
  });
}

async function completeConsent(consent, personId = signedInId) {
  try {
    const result = samlInteraction
      ? await api(interactionPath("/complete"), { method: "POST" })
      : await api("/oauth/authorize/complete", {
        method: "POST",
        headers: { "X-AuthCenter-UI": "1" },
        body: JSON.stringify({ interactionId, consent, personId })
      });
    leaving = true;
    location.assign(result.redirectUrl);
  } catch (error) {
    if (entryProblems[error.code]) return showEntryProblem(error.code);
    if (error.code === "CONSENT_REQUIRED") return showConsent();
    if (error.code !== "STEP_UP_REQUIRED") return handleInteractionError(error);
    pendingAnswer = { consent, personId };
    await startStepUp();
  }
}

function loginPath() {
  const query = new URLSearchParams();
  if (application.value && application.value !== "AUTHCENTER") query.set("application", application.value);
  if (returnUrl) query.set("return_url", returnUrl);
  return `/login${query.size ? `?${query}` : ""}`;
}

async function loadBranding() {
  const code = application.value.trim() || "AUTHCENTER";
  if (code !== themeCode) { appendTheme(code); themeCode = code; }
  try {
    const branding = await api(`/api/applications/branding/${encodeURIComponent(code)}`);
    document.querySelector("#brand-name").textContent = branding.displayName;
    document.title = `Iniciar sesión · ${branding.displayName}`;
    showLogo(branding);
    const legal = document.querySelector("#legal");
    legal.replaceChildren(...[[branding.privacyUrl, "Privacidad"], [branding.termsUrl, "Términos"], [branding.supportUrl, "Soporte"]]
      .filter(([url]) => url).map(([url, label]) => { const link = document.createElement("a"); link.href = url; link.rel = "noopener noreferrer"; link.textContent = label; return link; }));
  } catch { document.querySelector("#brand-name").textContent = "AuthCenter"; }
}

// The sign-in to an application as it admits it. False if that could not be read.
async function useApplication(code = application.value) {
  if (options && code === application.value) return true;
  application.value = code;
  options = interaction ?? await loadLoginOptions();
  await loadBranding();
  if (interaction?.loginHint) email.value = interaction.loginHint;
  magicLinkAllowed = options?.allowMagicLink === true;
  federationAvailable = options?.federationAvailable === true && !opensTheirAccount();
  selfRegistrationAllowed = options?.allowSelfRegistration === true;
  showPassword();
  document.querySelector("#magic-link").hidden = !magicLinkAllowed;
  document.querySelector("#federation-hint").hidden = !federationAvailable;
  document.querySelector("#register-prompt").hidden = !selfRegistrationAllowed || hasInvitation;
  if (options?.isExternal) document.querySelector("#page-subtitle").textContent = "Usa tu cuenta de AuthCenter. La aplicación nunca verá tu contraseña.";
  document.querySelector("#testing-notice").hidden = options?.inTesting !== true;
  document.querySelector("#passkey").hidden = !window.PublicKeyCredential;
  return options !== null;
}

// An application that only allows federated sign-in keeps the email step for home realm discovery
// but never asks for a password; neither is an account asked for one that it does not have.
// Answers whether there is something else to continue with than a passkey.
function showPassword(accountHasOne = true, mayGetOne = false) {
  passwordAllowed = (options?.allowPasswordLogin ?? true) && accountHasOne;
  document.querySelector("#password-field").hidden = !passwordAllowed;
  password.required = passwordAllowed;
  const recovers = passwordAllowed || mayGetOne;
  document.querySelector("#forgot-link").hidden = !recovers;
  const canContinue = accountHasOne || magicLinkAllowed || federationAvailable;
  for (const part of loginForm.querySelectorAll("[type=submit], .divider")) part.hidden = !canContinue;
  loginForm.querySelector(".link-row").hidden = !canContinue && !recovers;
  return canContinue;
}

// The page of an invitation, when that is what this one is for.
const invitation = hasInvitation
  ? createInvitation({ loginForm, registerForm, showView, showPassword, useApplication, currentSession, saveSignIn, originOf, dataOf, providerLabel, enterWithProvider, canSendLink: () => magicLinkAllowed })
  : null;

// An authorization request names its application: the page signs the user in to that
// application (its policies, branding and hint) instead of asking the user for a code.
async function initialize() {
  if (invitation) {
    const comesBack = magicLinkPage || Boolean(federationResult || federationError);
    const account = comesBack ? await invitation.comeBack() : await invitation.open();
    markReady();
    // What they bring works once: it is used whatever became of the invitation, or could be read of it.
    if (magicLinkPage) return redeemMagicLink(magicToken);
    if (federationResult) {
      invitation.waitForProvider();
      return completeFederation(federationResult);
    }
    // Otherwise the page already says what there is instead of a sign-in.
    if (federationError && account === "Ready") await showFederationError(federationError);
    return;
  }
  if (params.has("application_unavailable")) {
    showApplicationUnavailable();
    markReady();
    return loadBranding();
  }
  interaction = interactionId ? await loadInteractionContext() : null;
  if (magicLinkPage && interactionId && !interaction) interactionId = null;
  await useApplication(interaction?.applicationCode || application.value);
  watchInteractionExpiry();
  current = await currentSession();
  markReady();

  if (interactionId && !interaction) showUnavailable();
  else if (magicLinkPage) await redeemMagicLink(magicToken);
  else if (federationResult) await completeFederation(federationResult);
  else if (federationError) await showFederationError(federationError);
  else if (interaction?.requiresFreshLogin) {
    if (!await federateFromHints()) status(message, `Confirma tu identidad para continuar en ${interaction.applicationName}.`);
  }
  else if (!await resumeExistingSession()) {
    if (current?.organizationOnly && opensTheirAccount()) explainTheirAccount();
    await federateFromHints();
  }
}

await initialize();
