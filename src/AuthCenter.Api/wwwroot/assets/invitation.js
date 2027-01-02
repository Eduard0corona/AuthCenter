import { api, INVITATION_KEY, isolated, status } from "./shared.js";

// The step of the hosted sign-in that the email of an invitation opens. Opening it changes nothing:
// mail scanners do it too. The names of the organization and of its application are only ever written
// as text, and isolated: one written from right to left must not disorder what is around it.

export const INVITATION_PATH = "/invitacion";
let kept = null;

/**
 * The token leaves the address bar, so this tab remembers it: a reload, or coming back from the identity
 * provider of an organization, goes on with the same invitation. False if only this page could keep it.
 */
export function keepInvitation(token) {
  kept = token;
  try { sessionStorage.setItem(INVITATION_KEY, token); return true; }
  catch { return false; /* Storage may be disabled: after a reload they open the email again. */ }
}

export function keptInvitation() {
  try { return kept ?? sessionStorage.getItem(INVITATION_KEY); } catch { return kept; }
}

/** What whoever has to come with the provider of their organization is told. */
export const PROVIDER_REQUIRED = "Tu empresa pide entrar con su propio acceso.";

const ended = {
  INVITATION_EXPIRED: ["Esta invitación caducó. Pide otra a quien te invitó."],
  INVITATION_NOT_AVAILABLE: [
    "Esta invitación ya no sirve. Puede que te enviaran otra más reciente o que la cancelaran.",
    "Si ya la aceptaste, entra directamente donde te invitaron. Si no puedes entrar, pide otra a quien te invitó."
  ]
};

const refusals = {
  APPLICATION_TEST_LIMIT_REACHED: "Esta aplicación está en pruebas y ya llegó a su límite de personas. Díselo a quien te invitó y vuelve a intentarlo cuando haya sitio.",
  MEMBER_LIMIT_REACHED: "El equipo ya llegó a su límite de personas. Díselo a quien te invitó y vuelve a intentarlo cuando haya sitio."
};

// Whoever has to say who they are again before anything else.
const SESSION_LOST = ["SESSION_CHANGED", "INVALID_CSRF_TOKEN", "INVITATION_FOR_ANOTHER_ACCOUNT"];

function failureText(error) {
  if (error.status === 429) return "Demasiados intentos seguidos. Espera un minuto y vuelve a intentarlo.";
  return refusals[error.code] ?? (error.code === "NETWORK_ERROR" ? error.message : "No pudimos hacerlo. Espera un momento y vuelve a intentarlo.");
}

/** What the invitation needs of the sign-in is in <c>page</c>: its forms and views stay in login.js. */
export function createInvitation(page) {
  const message = document.querySelector("#status");
  const heading = document.querySelector("#page-title");
  const subtitle = document.querySelector("#page-subtitle");
  const view = document.querySelector("#invitation-view");
  const content = document.querySelector(".auth-content");
  const backRow = document.querySelector("#invitation-back");
  let offer = null;
  let session = null;
  // The state of the account that has to sign in, while that is what the page asks for.
  let asked = null;
  let isChangingAccount = false;
  let isRecoverySent = false;
  let isBusy = false;

  // --- What the page shows ---------------------------------------------------------------

  function setHeading(title, below = []) {
    heading.replaceChildren(...title);
    subtitle.replaceChildren(...below);
    subtitle.hidden = below.length === 0;
    document.title = `${heading.textContent} · AuthCenter`;
  }

  // The title takes the focus, and is read with what explains it: nothing else announces the change, and
  // a key still pressed from the step before must not accept.
  function focusHeading(...describedBy) {
    heading.tabIndex = -1;
    heading.setAttribute("aria-describedby", describedBy.join(" "));
    return heading;
  }

  function show(title, content, actions = []) {
    setHeading(title);
    view.replaceChildren(...content);
    if (content.length) content[0].id = "invitation-text";
    if (actions.length) {
      const row = document.createElement("div");
      row.className = "actions";
      row.append(...actions);
      view.append(row);
    }
    page.showView(view, focusHeading("invitation-text"));
    backRow.hidden = true;
    status(message, "");
  }

  function paragraph(content, className = "") {
    const node = document.createElement("p");
    node.className = className;
    node.append(...[content].flat());
    return node;
  }

  // While one of the buttons of the step runs, nothing else on the page does, which moves under the second
  // click of whoever clicks twice. They are not disabled: that would lose the focus.
  for (const type of ["click", "submit"]) {
    content.addEventListener(type, event => {
      if (!isBusy) return;
      event.preventDefault();
      event.stopPropagation();
    }, true);
  }

  /** It says what is going on while it runs. */
  function button(label, run, { className = "", progress = "" } = {}) {
    const node = document.createElement("button");
    node.type = "button";
    node.className = className;
    node.textContent = label;
    node.addEventListener("click", async () => {
      const others = [...content.querySelectorAll("button, a[href]")];
      isBusy = true;
      for (const item of others) item.setAttribute("aria-disabled", "true");
      status(message, progress);
      try { await run(); }
      finally {
        isBusy = false;
        for (const item of others) item.removeAttribute("aria-disabled");
      }
    });
    return node;
  }

  function link(href, name) {
    const node = document.createElement("a");
    node.className = "button";
    node.href = href;
    node.rel = "noreferrer";
    // It may appear under the second click of whoever clicked twice to accept.
    node.addEventListener("click", event => { if (event.detail > 1) event.preventDefault(); });
    const label = document.createElement("span");
    label.append("Ir a ", isolated(name));
    node.append(label);
    return node;
  }

  const whoInvites = () => [isolated(offer.organizationName), " te invita a ", offer.applicationName === null ? "su equipo" : isolated(offer.applicationName)];

  // --- Opening it ------------------------------------------------------------------------

  /**
   * Shows what the invitation is now for whoever is signed in now. The text is for whoever has to sign in,
   * and then it answers what they have to sign in to: the state of the account.
   */
  async function open(text = "", type = "") {
    asked = null;
    if (!keptInvitation()) {
      await page.useApplication();
      show(["Enlace incompleto"], [paragraph("A este enlace le falta una parte. Abre la invitación con el botón del correo que recibiste.")]);
      return null;
    }
    session = await page.currentSession();
    try { offer = await ask("describe", { anyUser: true }); }
    catch (error) {
      await page.useApplication();
      if (ended[error.code]) showEnded(error.code);
      else showFailure(error, text, type);
      return null;
    }
    const isRead = await page.useApplication(offer.applicationCode);
    if (offer.isAccepted) showAccepted(offer.accepted);
    else if (offer.isSignedIn) showOffer();
    else if (session && !isChangingAccount && !isOnlyOfOrganization()) showAnotherAccount();
    // Without them the page would offer ways of signing in that may not be those of the application.
    else if (!isRead) showFailure({}, text, type);
    else showAccount(text, type);
    return asked;
  }

  // The account is the invited one, but it was the provider of an organization that opened the session, which is no good here.
  function isOnlyOfOrganization() {
    return session.organizationOnly && session.user.email?.toLowerCase() === offer.email.toLowerCase();
  }

  /** Before asking for an email that the server would not send, and would not say so. */
  async function isStillOpen() {
    try { await ask("describe", { anyUser: true }); }
    catch (error) {
      if (!ended[error.code]) return true;
      showEnded(error.code);
      return false;
    }
    return true;
  }

  /** Before the next step of a sign-in: false if the page says, instead, what became of the invitation. */
  async function goesOn() {
    // Without anybody to sign in, it ended or could not be read: then it is read again, whole, for its title.
    return asked || needsProvider() ? isStillOpen() : await open() !== null;
  }

  /** Whoever is signed in here with their own account only goes to the provider because accepting asks for it. */
  function needsProvider() {
    return offer?.isSignedIn === true && !session?.organizationOnly;
  }

  /** Until the session that the provider opens is there, the one from before would be refused again. */
  function waitForProvider() {
    if (needsProvider()) show(whoInvites(), [paragraph("Abriendo tu invitación…")]);
  }

  function ask(action, { anyUser = false, ...body } = {}) {
    return api(`/ui-api/session/invitation/${action}`, { method: "POST", anyUser, body: JSON.stringify({ token: keptInvitation(), ...body }) });
  }

  const OPENING = { progress: "Abriendo tu invitación…" };

  /** The text is what became of what they had just done, which is not what this says. */
  function showFailure(error, text, type) {
    show(["No pudimos abrir tu invitación"], [paragraph(failureText(error))], [button("Volver a intentarlo", () => open(), OPENING)]);
    status(message, text, type);
  }

  function showEnded(code) {
    show(["Invitación no disponible"], ended[code].map(text => paragraph(text)));
  }

  // --- Who they are ----------------------------------------------------------------------

  // Of the page and not of the form: it goes with whatever there is to do to change of account.
  backRow.append(button("Volver", () => {
    isChangingAccount = false;
    return open();
  }, { className: "secondary", ...OPENING }));

  function showAnotherAccount() {
    show(whoInvites(), [
      paragraph(["Esta invitación es para ", isolated(offer.email), " y ahora usas ", isolated(session.user.email), "."]),
      paragraph("¿Prefieres usar esta cuenta? Pide a quien te invitó que te envíe otra invitación a ese correo.", "muted")
    ], [button("Cambiar de cuenta", () => {
      // The session of now ends when the other one begins, so whoever thinks better of it loses nothing.
      isChangingAccount = true;
      showAccount();
    })]);
  }

  function showAccount(text = "", type = "") {
    asked = offer.account;
    showWhatTheyNeed(text, type);
    backRow.hidden = !(isChangingAccount && session);
  }

  function showWhatTheyNeed(text, type) {
    if (offer.account === "NeedsRecovery") return showRecovery();
    if (offer.account === "NeedsAdministrator") {
      return show(whoInvites(), [paragraph("Ya tienes una cuenta con este correo, pero no podemos confirmarla aquí. Pide ayuda a quien administra tu cuenta de AuthCenter.")]);
    }
    for (const id of ["#email", "#register-email", "#forgot-email"]) {
      const address = document.querySelector(id);
      address.value = offer.email;
      address.readOnly = true;
    }
    if (offer.account === "Ready") {
      showSignIn();
      page.showView(page.loginForm, focusHeading("page-subtitle"));
    } else showRegistration();
    status(message, text, type);
  }

  function showSignIn() {
    const canContinue = page.showPassword(offer.hasPassword, offer.canGetPassword);
    const how = offer.hasPassword ? "Es tu cuenta de AuthCenter: la empresa no verá tu contraseña." : `Tu cuenta no tiene contraseña: ${howWithoutPassword(canContinue)}`;
    setHeading(whoInvites(), ["Inicia sesión con ", isolated(offer.email), ` para verla. ${how}`]);
  }

  function howWithoutPassword(canContinue) {
    if (offer.canGetPassword)
      return `${page.canSendLink() ? "pulsa «Continuar» y te enviaremos un enlace" : "entra con una passkey, si la tienes"}, o crea una contraseña con «¿Olvidaste tu contraseña?».`;
    if (page.canSendLink()) return "pulsa «Continuar» y te enviaremos un enlace.";
    if (canContinue) return "pulsa «Continuar» para entrar con tu organización, o usa una passkey.";
    return "usa una passkey, o inicia sesión donde siempre lo haces y vuelve a abrir esta invitación. Si te enviaron un correo para activar tu cuenta, ábrelo primero.";
  }

  function showRegistration() {
    const isTakenBack = offer.account === "Unconfirmed";
    setHeading(whoInvites(), ["Para verla, crea tu cuenta de AuthCenter, el servicio que comprueba quién eres al entrar."]);
    const form = page.registerForm;
    form.classList.add("titled");
    form.querySelector("h2").hidden = true;
    const description = form.querySelector("#register-description");
    description.className = isTakenBack ? "notice" : "muted";
    description.textContent = isTakenBack
      ? "Ya había una cuenta con este correo, pero nadie lo confirmó. Elige una contraseña nueva: la anterior dejará de servir."
      : offer.asksPassword ? "" : "No necesitas contraseña: cada vez que entres te enviaremos un enlace a tu correo.";
    description.hidden = !description.textContent;
    for (const id of ["#register-password", "#register-confirm"]) {
      const field = form.querySelector(id);
      field.required = offer.asksPassword;
      field.closest("label").hidden = !offer.asksPassword;
    }
    form.querySelector("#register-password-hint").hidden = !offer.asksPassword;
    form.querySelector("[data-back]").hidden = true;
    form.querySelector("[type=submit]").textContent = "Crear cuenta y continuar";
    page.showView(form, focusHeading("page-subtitle", ...(description.hidden ? [] : ["register-description"])));
  }

  /** The sign-in goes on with the answer. Null if there is nothing to go on with, and then the page says why. */
  async function register(fullName, password) {
    let result;
    try { result = await ask("register", { anyUser: true, fullName, password: offer.asksPassword ? password : null }); }
    catch (error) {
      if (error.code === "ACCOUNT_EXISTS") await open("Ya hay una cuenta con este correo.");
      else if (error.code === "ACCOUNT_NEEDS_RECOVERY") await open();
      else if (error.code === "ORGANIZATION_PROVIDER_REQUIRED") showProvider();
      else if (ended[error.code]) showEnded(error.code);
      else throw error;
      return null;
    }
    return result;
  }

  /** The step after registering is on the screen. The account is there, even if they stop halfway through it. */
  function registered() {
    if (!page.registerForm.hidden) return;
    page.registerForm.reset();
    if (!view.hidden) return;
    [offer.account, offer.hasPassword] = ["Ready", offer.asksPassword];
    asked = offer.account;
    showSignIn();
  }

  function showRecovery() {
    const send = button(isRecoverySent ? "Enviar otro correo" : "Enviarme un correo para elegirla", async () => {
      try {
        await api("/api/auth/forgot-password", { method: "POST", anyUser: true, body: JSON.stringify({ email: offer.email, applicationCode: offer.applicationCode }) });
        page.saveSignIn();
        isRecoverySent = true;
        send.textContent = "Enviar otro correo";
        send.className = "secondary";
        if (!again.isConnected) send.before(again);
        status(message, "Te enviamos un correo. Abre su enlace para elegir la contraseña y vuelve aquí.", "success");
      } catch (error) {
        // Their limit lasts for up to an hour.
        status(message, error.status === 429 ? "Por ahora no podemos enviar más correos. Inténtalo más tarde." : failureText(error), "error");
      }
    }, { className: isRecoverySent ? "secondary" : "", progress: "Enviando el correo…" });
    const again = button("Ya la elegí", async () => {
      if (await open() === "NeedsRecovery") status(message, "Todavía no has elegido la contraseña nueva. Abre el enlace del correo.", "error");
    }, { progress: "Comprobándolo…" });
    show(whoInvites(), [
      paragraph("Ya tienes una cuenta con este correo, pero falta confirmarlo. Elige una contraseña nueva y vuelve a abrir esta invitación.")
    ], [...(isRecoverySent ? [again] : []), send]);
  }

  // --- Accepting it ----------------------------------------------------------------------

  function showOffer() {
    const isToTeam = offer.applicationName === null;
    const accept = button("Aceptar", async () => {
      try { return showAccepted(await ask("accept")); }
      catch (error) {
        if (ended[error.code]) return showEnded(error.code);
        if (error.code === "ORGANIZATION_PROVIDER_REQUIRED") return showProvider();
        if (error.status === 401 || SESSION_LOST.includes(error.code)) return open("Tu sesión terminó. Inicia sesión otra vez para aceptar.", "error");
        status(message, failureText(error), "error");
      }
    }, { progress: "Aceptando…" });
    const decline = button("Ahora no", () => show(
      ["No aceptaste la invitación"],
      [paragraph("No cambió nada. Si cambias de idea, abre otra vez el correo antes de que caduque.")],
      [button("Volver a la invitación", () => open(), { className: "secondary", ...OPENING })]
    ), { className: "secondary" });
    show(whoInvites(), isToTeam ? whatTheTeamDoes() : whatTheApplicationGets(), [accept, decline]);
  }

  /** They come back here with the session that the provider opens, and that one accepts it. */
  function showProvider(text = "", type = "") {
    const go = button("", () => page.enterWithProvider(offer.email));
    go.append(page.providerLabel(offer.organizationName));
    show(whoInvites(), [paragraph(PROVIDER_REQUIRED)], [go, button("Volver", () => open(), { className: "secondary", ...OPENING })]);
    status(message, text, type);
  }

  function whatTheApplicationGets() {
    const origin = paragraph(page.originOf(offer), offer.verifiedDomain ? "" : "notice");
    const received = document.createElement("div");
    const list = document.createElement("ul");
    list.className = "received";
    list.append(...page.dataOf(offer).map(text => { const item = document.createElement("li"); item.textContent = text; return item; }));
    received.append(paragraph([isolated(offer.organizationName), " recibirá:"]), list);
    return [origin, received, paragraph("No recibe tu contraseña ni sabe qué otras aplicaciones usas.", "muted")];
  }

  function whatTheTeamDoes() {
    return [
      paragraph(offer.memberRole === "Administrator" ? "Podrás administrar la empresa." : "Podrás ver la empresa, sin cambiar nada."),
      paragraph("El equipo lleva en AuthCenter las aplicaciones de la empresa y quién entra en ellas. Tus compañeros verán tu nombre y tu correo.", "muted"),
      paragraph(["Aceptas con tu cuenta ", isolated(offer.email), "."])
    ];
  }

  // Without a full stop: many names of companies end in one.
  function showAccepted({ applicationUrl, organizationId }) {
    if (organizationId) {
      // The panel only takes a sign-in of its own.
      const signsInAgain = !session?.user.applications.includes(offer.applicationCode);
      return show(["Ya estás en el equipo de ", isolated(offer.organizationName)],
        signsInAgain ? [paragraph("Al entrar, te pediremos iniciar sesión otra vez con la verificación en dos pasos.")] : [],
        [link(`/empresas/${organizationId}`, offer.organizationName)]);
    }
    // An address that the organization chose: it is shown, and only the person opens it.
    const address = /^https?:\/\//i.test(applicationUrl ?? "") ? new URL(applicationUrl) : null;
    show(["Ya tienes acceso a ", isolated(offer.applicationName)], [], address ? [link(address.href, address.host)] : []);
  }

  show(["Invitación"], [paragraph("Abriendo tu invitación…")]);
  return {
    open,
    register,
    registered,
    isStillOpen,
    goesOn,
    asksToSignIn: () => asked === "Ready",
    email: () => offer.email,
    showProvider,
    needsProvider,
    waitForProvider,
    /** From another page, with a sign-in that is about to end: perhaps not of whoever is signed in now. */
    comeBack() {
      isChangingAccount = true;
      return open();
    },
    /** Somebody signed in from here: perhaps with the invited account, perhaps with another one. */
    signedIn() {
      isChangingAccount = false;
      return open();
    }
  };
}
