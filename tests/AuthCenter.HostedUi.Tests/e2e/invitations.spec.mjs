import { randomBytes } from "node:crypto";
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import path from "node:path";
import { DatabaseSync } from "node:sqlite";
import { chromium, expect, test } from "@playwright/test";
import {
  addVirtualAuthenticator, adminToken, authorizeUrl, baseURL, call, changeAccess, choosePassword, createApplication, createExternalApplication, createPerson, enrollSecondFactor, expectAccessible, expectInOrder, expectPortal,
  invite, linkIn, logoutUrl, LONG_NAME, LONG_ORGANIZATION, newEmail, newPassword, openPanel, promote, registerUser, required, routeOnce, routeUntilTold, signInInSecondTab, signInWithPassword,
  signOut, signOutInSecondTab, statusOf, waitForMail
} from "./support.mjs";
import { totp } from "./totp.mjs";

// The page that the email of an invitation opens: who invites and to what, how to say who one is, and
// what accepting gives. Until then nothing changes, whoever opens the link and however many times.

const TESTING = "Aplicación en pruebas. AuthCenter todavía no ha comprobado de quién es.";
const TEAM = "su equipo";
/** What an organization's application says: the same to everybody who asks for it, and true for all of them. */
const LINK_SENT = "Si hay una cuenta con ese correo que puede entrar en esta aplicación, te enviamos un enlace. Ábrelo en este navegador";

let token;
let lenient;
let shop;
let panel;

test.beforeAll(async ({ playwright }) => {
  const request = await playwright.request.newContext({ baseURL });
  token = await adminToken(request);
  lenient = await createApplication(request, token);
  await request.dispose();
  shop = await createExternalApplication(playwright, token, { name: LONG_NAME, organization: LONG_ORGANIZATION, entry: "InviteOnly" });
  panel = await openPanel(playwright, shop);
});

test.afterAll(() => panel?.dispose());

const inviteToShop = email => invite(panel, shop.panel.organizationId, { applicationId: shop.id, email });
const inviteToTeam = (email, role) => invite(panel, shop.panel.organizationId, { email, role, password: shop.panel.password });

/** Whoever reads it is told that it ended, however they got to know. */
const ENDED = "Esta invitación ya no sirve. Puede que te enviaran otra más reciente o que la cancelaran.";

async function cancel(email, applicationId) {
  const { csrfToken } = await required(panel, "GET", "/ui-api/session");
  const organization = `/api/organizations/${shop.panel.organizationId}`;
  const invitations = await required(panel, "GET", `${organization}${applicationId ? `/applications/${applicationId}` : ""}/invitations`);
  const { id } = invitations.find(invitation => invitation.email === email);
  await required(panel, "DELETE", `${organization}/invitations/${id}`, { headers: { "X-AuthCenter-CSRF": csrfToken } });
}

async function expectEnded(page) {
  await expect(heading(page)).toHaveText("Invitación no disponible");
  await expect(heading(page)).toBeFocused();
  await expect(step(page)).toContainText(ENDED);
  await expect(statusOf(page)).toBeEmpty();
}

/** Keeps the answers of the server until it is called, so that what the page says meanwhile can be read. */
async function hold(page, action) {
  let release;
  const released = new Promise(resolve => { release = resolve; });
  await routeOnce(page, `**/ui-api/session/invitation/${action}`, async route => { await released; await route.fallback(); });
  return release;
}

const heading = page => page.getByRole("heading", { level: 1 });
const step = page => page.locator("#invitation-view");
const button = (page, name) => page.getByRole("button", { name, exact: true });
const accept = page => button(page, "Aceptar");

/** Who invites and to what, which is seen in every step before accepting, and nothing of the link in the address. */
async function expectInvited(page, to = shop.name, organization = shop.organization) {
  await expect(heading(page)).toHaveText(`${organization} te invita a ${to}`);
  await expect(heading(page)).toBeVisible();
  await expect(heading(page)).toBeFocused();
  expect(page.url()).toBe(`${baseURL}/invitacion`);
}

/** Not even in what the browser remembers of the tab. */
async function expectNoTokenInHistory(page, link) {
  const session = await page.context().newCDPSession(page);
  const { entries } = await session.send("Page.getNavigationHistory");
  expect(JSON.stringify(entries.map(({ url }) => url))).not.toContain(new URL(link).searchParams.get("token"));
  expect(await page.evaluate(() => JSON.stringify(history.state))).toBe("null");
}

async function expectAccepted(page, app = shop) {
  await expect(heading(page)).toHaveText(`Ya tienes acceso a ${app.name}`);
  await expect(heading(page)).toBeFocused();
  await expect(step(page).getByRole("link")).toHaveText([`Ir a ${new URL(app.redirectUri).host}`]);
}

async function register(page, { fullName = "Eva Invitada", password = newPassword() } = {}) {
  await page.getByLabel("Nombre completo").fill(fullName);
  await page.locator("#register-password").fill(password);
  await page.locator("#register-confirm").fill(password);
  await button(page, "Crear cuenta y continuar").click();
  return password;
}

async function signIn(page, password) {
  await page.locator("#password").fill(password);
  await button(page, "Continuar").click();
}

/** As the server answers when something cannot be prepared from here. */
const answering = (page, action, status, body, route = routeUntilTold) => route(page, `**/ui-api/session/invitation/${action}`, asked => asked.fulfill({ status, json: body }));
const refusing = (page, action, status, errorCode, route) => answering(page, action, status, { success: false, errorCode, message: "In English." }, route);
const refusingOnce = (page, action, status, errorCode) => refusing(page, action, status, errorCode, routeOnce);

/** The answer of describe with these values instead. */
const describing = (page, change, route = routeUntilTold) => route(page, "**/ui-api/session/invitation/describe", async route => {
  const response = await route.fetch();
  const body = await response.json();
  await route.fulfill({ response, json: { ...body, data: { ...body.data, ...change } } });
});

// --- What the link leaves behind -------------------------------------------------------------------

test("the link is not among the visits that the browser lists for whoever comes next", async ({ request }) => {
  const person = await createPerson(request, token);
  const link = await inviteToShop(person.email);
  const profile = await mkdtemp(path.join(tmpdir(), "authcenter-profile-"));
  // The complete browser: the one of the other tests has no history of visits.
  const browser = await chromium.launchPersistentContext(profile, process.env.HOSTED_UI_CHROMIUM ? { executablePath: process.env.HOSTED_UI_CHROMIUM } : { channel: "chromium" });
  try {
    const page = await browser.newPage();
    await page.goto(link);
    await expectInvited(page);
  } finally { await browser.close(); }

  try {
    const history = new DatabaseSync(path.join(profile, "Default", "History"), { readOnly: true });
    // The last page of each chain of redirects, which is the one that chrome://history lists.
    const listed = history.prepare("SELECT urls.url FROM visits JOIN urls ON urls.id = visits.url WHERE visits.transition & 0x20000000").all().map(({ url }) => url);
    history.close();
    expect(listed).toContain(`${baseURL}/invitacion`);
    expect(listed.filter(url => url.includes("token="))).toEqual([]);
  } finally { await rm(profile, { recursive: true, force: true }); }
});

test("whoever signs out leaves nothing of the invitation to the next person", async ({ page, request }) => {
  const person = await createPerson(request, token);
  const link = await inviteToShop(person.email);
  await page.goto(link);
  await signIn(page, person.password);
  await button(page, "Ahora no").click();
  await page.goto("/portal");
  // Asked for from the invitation, for a link that was never opened.
  const save = expiresIn => page.evaluate(ms => localStorage.setItem("authcenter.pendingSignIn", JSON.stringify({ invitation: "unused", expiresAt: Date.now() + ms })), expiresIn);
  const saved = () => page.evaluate(() => localStorage.getItem("authcenter.pendingSignIn"));
  await save(60_000);
  await signOut(page);
  expect(await saved()).toBeNull();
  await page.goto("/invitacion");
  await expect(heading(page)).toHaveText("Enlace incompleto");

  // Nor whoever does it from an application.
  await page.goto(link);
  await signIn(page, person.password);
  await expect(accept(page)).toBeVisible();
  await page.goto(logoutUrl(shop));
  await button(page, "Cerrar también AuthCenter").click();
  await page.waitForURL(url => url.pathname !== "/logout");
  await page.goto("/invitacion");
  await expect(heading(page)).toHaveText("Enlace incompleto");

  // Nor whoever closes every session, or deletes the account.
  const confirm = async () => {
    await page.locator("#reauth-password").fill(person.password);
    await button(page, "Confirmar").click();
  };
  for (const leave of [
    async () => {
      await page.goto("/portal#sessions");
      await page.locator("#revoke-all-sessions").click();
      await confirm();
    },
    async () => {
      await page.goto("/portal#account");
      await page.locator("#delete-password").fill(person.password);
      await page.locator("#delete-confirm").check();
      await page.locator("#delete-form").getByRole("button").last().click();
    }
  ]) {
    await page.goto(link);
    await signIn(page, person.password);
    await expect(accept(page)).toBeVisible();
    await save(60_000);
    await leave();
    await page.waitForURL(url => url.pathname === "/login");
    expect(await saved()).toBeNull();
    await page.goto("/invitacion");
    await expect(heading(page)).toHaveText("Enlace incompleto");
  }

  // Nor what nobody came back for.
  await save(-1);
  await page.goto("/login");
  await expect(button(page, "Continuar")).toBeVisible();
  await expect.poll(saved).toBeNull();
});

// --- Who they are ----------------------------------------------------------------------------------

test("a person with an account signs in and accepts", async ({ page, request }) => {
  const person = await createPerson(request, token);
  const link = await inviteToShop(person.email);

  await page.goto(link);
  await expectInvited(page);
  await expect(page.locator("#page-subtitle")).toHaveText(`Inicia sesión con ${person.email} para verla. Es tu cuenta de AuthCenter: la empresa no verá tu contraseña.`);
  await expect(page.getByText(TESTING)).toBeVisible();
  await expect(page.locator("#email")).toHaveValue(person.email);
  await expect(page.locator("#email")).not.toBeEditable();
  await expect(button(page, "Crear cuenta")).toBeHidden();
  await expectNoTokenInHistory(page, link);
  await expectAccessible(page);

  await page.reload();
  await expectInvited(page);
  await signIn(page, "not the password");
  await expect(statusOf(page)).toHaveText("El correo o la contraseña no son correctos.");
  await signIn(page, person.password);

  await expect(accept(page)).toBeVisible();
  await expectInvited(page);
  await expect(heading(page)).toHaveAccessibleDescription(TESTING);
  await expect(page.getByText(TESTING).filter({ visible: true })).toHaveCount(1);
  await expect(step(page)).toContainText(`${shop.organization} recibirá:`);
  await expect(step(page).getByRole("listitem")).toHaveText(["Tu nombre", `Tu correo, ${person.email}`]);
  await expect(step(page)).toContainText("No recibe tu contraseña ni sabe qué otras aplicaciones usas.");
  await expectAccessible(page);

  await page.reload();
  await expectInvited(page);
  const accepting = [];
  page.on("request", sent => { if (sent.url().endsWith("/invitation/accept")) accepting.push(sent); });
  await accept(page).dblclick();
  await expectAccepted(page);
  expect(accepting).toHaveLength(1);
  await expectAccessible(page);

  // It goes on being theirs, without accepting again.
  await page.reload();
  await expectAccepted(page);
  await page.goto(link);
  await expectAccepted(page);
  expect(accepting).toHaveLength(1);
  await step(page).getByRole("link").click();
  await page.waitForURL(url => url.pathname !== "/invitacion");
  expect(new URL(page.url()).origin).toBe(new URL(shop.redirectUri).origin);
});

test("the second click of whoever clicks twice does not take them to the application", async ({ page, request }) => {
  const person = await createPerson(request, token);
  await page.goto(await inviteToShop(person.email));
  await signIn(page, person.password);
  await accept(page).click();
  await expectAccepted(page);

  // As the browser counts them when the page changed between one and the other.
  await step(page).getByRole("link").evaluate(node => node.dispatchEvent(new MouseEvent("click", { bubbles: true, cancelable: true, detail: 2 })));
  await expectAccepted(page);
  expect(page.url()).toBe(`${baseURL}/invitacion`);
});

test("somebody new creates the account and accepts", async ({ page }) => {
  const email = newEmail("invited");
  await page.goto(await inviteToShop(email));

  await expectInvited(page);
  await expect(page.locator("#page-subtitle")).toHaveText("Para verla, crea tu cuenta de AuthCenter, el servicio que comprueba quién eres al entrar.");
  await expect(page.locator("#register-email")).toHaveValue(email);
  await expect(page.locator("#register-email")).not.toBeEditable();
  await expect(button(page, "Ya tengo cuenta")).toBeHidden();
  await expectAccessible(page);
  await page.reload();
  await expectInvited(page);

  await button(page, "Crear cuenta y continuar").click();
  await expect(statusOf(page)).toHaveText("Escribe tu nombre.");
  await register(page, { password: "Password1" });
  await expect(statusOf(page)).toContainText("Esa contraseña no es segura");
  await expect(page.locator("#register-email")).toHaveValue(email);
  // Nothing changes on the screen until there is something else to see.
  const release = await hold(page, "describe");
  const registered = page.waitForResponse("**/invitation/register");
  const password = await register(page);
  await registered;
  await expect(statusOf(page)).toHaveText("Creando tu cuenta…");
  await expect(page.locator("#page-subtitle")).toContainText("Para verla, crea tu cuenta de AuthCenter");
  await expect(page.getByLabel("Nombre completo")).toHaveValue("Eva Invitada");
  release();

  await expect(step(page).getByRole("listitem")).toHaveText(["Tu nombre", `Tu correo, ${email}`]);
  // Leaving it for later loses nothing.
  await button(page, "Ahora no").click();
  await expect(heading(page)).toHaveText("No aceptaste la invitación");
  await expect(heading(page)).toBeFocused();
  await expectAccessible(page);
  await page.context().clearCookies();
  await button(page, "Volver a la invitación").click();
  await signIn(page, password);
  await accept(page).click();
  await expectAccepted(page);
});

test("whoever has the address takes back an account that nobody confirmed", async ({ page, request }) => {
  const stranger = await registerUser(request, lenient.code);
  await page.goto(await inviteToShop(stranger.email));

  await expectInvited(page);
  const notice = page.getByText("Ya había una cuenta con este correo, pero nadie lo confirmó. Elige una contraseña nueva: la anterior dejará de servir.");
  await expect(notice).toBeVisible();
  await expect(heading(page)).toHaveAccessibleDescription(/la anterior dejará de servir\.$/);
  await expectAccessible(page);
  const password = await register(page);
  await accept(page).click();
  await expectAccepted(page);

  const login = data => call(request, "POST", "/api/auth/login", { data: { email: stranger.email, applicationCode: lenient.code, ...data } });
  expect([(await login({ password: stranger.password })).ok, (await login({ password })).ok]).toEqual([false, true]);
});

/** An unconfirmed account that somebody let into an application where not everybody enters. */
async function createUsedAccount(request) {
  const person = await registerUser(request, lenient.code);
  await letIn(request, person);
  return person;
}

async function letIn(request, person) {
  const { user } = await required(request, "POST", "/api/auth/login", { data: { email: person.email, password: person.password, applicationCode: lenient.code } });
  const closed = await createApplication(request, token, { registrationMode: "Closed" });
  await required(request, "POST", `/api/users/${user.id}/applications/${closed.id}`, { token });
}

test("an unconfirmed account that is in use is recovered from here, and the invitation goes on", async ({ page, request }) => {
  const person = await createUsedAccount(request);
  await page.goto(await inviteToShop(person.email));

  await expectInvited(page);
  await expect(step(page)).toContainText("Ya tienes una cuenta con este correo, pero falta confirmarlo. Elige una contraseña nueva y vuelve a abrir esta invitación.");
  await expect(step(page)).toContainText("Después, revisa en tu portal que las passkeys y las cuentas vinculadas sean tuyas.");
  await expectAccessible(page);
  await button(page, "Enviarme un correo para elegirla").click();
  await expect(statusOf(page)).toHaveText("Te enviamos un correo. Abre su enlace para elegir la contraseña y vuelve aquí.");
  await expect(step(page).getByRole("button")).toHaveText(["Ya la elegí", "Enviar otro correo"]);
  await expect(button(page, "Enviar otro correo")).toBeFocused();
  await button(page, "Ya la elegí").click();
  await expect(statusOf(page)).toHaveText("Todavía no has elegido la contraseña nueva. Abre el enlace del correo.");
  await expect(step(page).getByRole("button")).toHaveText(["Ya la elegí", "Enviar otro correo"]);
  await routeOnce(page, "**/api/auth/forgot-password", route => route.fulfill({ status: 429, json: { message: "In English." } }));
  await button(page, "Enviar otro correo").click();
  await expect(statusOf(page)).toHaveText("Por ahora no podemos enviar más correos. Inténtalo más tarde.");
  await expectAccessible(page);

  // In another tab of the same browser, which has nothing of this one.
  const another = await page.context().newPage();
  await another.goto(linkIn(await waitForMail(person.email, "Password reset")));
  const password = newPassword();
  await choosePassword(another, password);
  await another.getByRole("link", { name: "Volver a la invitación" }).click();
  await expectInvited(another);
  await expect(another.locator("#page-subtitle")).toHaveText(`Inicia sesión con ${person.email} para verla. Es tu cuenta de AuthCenter: la empresa no verá tu contraseña.`);

  await button(page, "Ya la elegí").click();
  await expectInvited(page);
  await signIn(page, password);
  await accept(page).click();
  await expectAccepted(page);
});

test("an account that only its administrator can confirm says so", async ({ page, request }) => {
  await describing(page, { account: "NeedsAdministrator", asksPassword: false });
  await page.goto(await inviteToShop((await registerUser(request, lenient.code)).email));

  await expectInvited(page);
  await expect(step(page)).toHaveText("Ya tienes una cuenta con este correo, pero no podemos confirmarla aquí. Pide ayuda a quien administra tu cuenta de AuthCenter.");
  await expectAccessible(page);
});

test("whoever is signed in to the unconfirmed account accepts without losing anything", async ({ page, request }) => {
  const person = await createUsedAccount(request);
  await signInWithPassword(page, person, `/login?application=${lenient.code}&return_url=/portal`);
  await page.waitForURL(url => url.pathname === "/portal");

  await page.goto(await inviteToShop(person.email));
  await accept(page).click();
  await expectAccepted(page);
});

test("whoever is signed in with another account changes it here", async ({ page, request }) => {
  const [invited, other] = [await createPerson(request, token), await registerUser(request, lenient.code)];
  await signInWithPassword(page, other, `/login?application=${lenient.code}&return_url=/portal`);
  await page.waitForURL(url => url.pathname === "/portal");
  await page.goto(await inviteToShop(invited.email));

  await expectInvited(page);
  await expect(heading(page)).toHaveAccessibleDescription(`Esta invitación es para ${invited.email} y ahora usas ${other.email}.`);
  await expectAccessible(page);
  await button(page, "Cambiar de cuenta").click();
  await expectInvited(page);
  await expectAccessible(page);
  // Whoever clicks twice, on what moves under the second click, does nothing else.
  const release = await hold(page, "describe");
  const passkeys = [];
  page.on("request", sent => { if (sent.url().includes("/passkey/")) passkeys.push(sent.url()); });
  await button(page, "Volver").click();
  await expect(statusOf(page)).toHaveText("Abriendo tu invitación…");
  for (const name of ["Usar una passkey", "Continuar"]) {
    await expect(button(page, name)).toHaveAttribute("aria-disabled", "true");
    await button(page, name).click({ force: true });
  }
  await expect(statusOf(page)).toHaveText("Abriendo tu invitación…");
  expect(passkeys).toEqual([]);
  release();
  await expect(step(page)).toContainText(`y ahora usas ${other.email}.`);
  await button(page, "Cambiar de cuenta").click();
  // They have not lost the session that they had, in case they think better of it.
  expect((await required(page.request, "GET", "/ui-api/session")).user.email).toBe(other.email);
  await button(page, "Continuar").click();
  await expect(statusOf(page)).toHaveText("Introduce tu contraseña.");
  await signIn(page, invited.password);

  await expect(accept(page)).toBeVisible();
  await expectInvited(page);
  expect((await required(page.request, "GET", "/ui-api/session")).user.email).toBe(invited.email);
  await accept(page).click();
  await expectAccepted(page);
});

test("somebody new who is signed in with another account creates the invited one here", async ({ page, request }) => {
  const [email, other] = [newEmail("invited"), await registerUser(request, lenient.code)];
  await signInWithPassword(page, other, `/login?application=${lenient.code}&return_url=/portal`);
  await page.waitForURL(url => url.pathname === "/portal");
  await page.goto(await inviteToShop(email));

  await button(page, "Cambiar de cuenta").click();
  await button(page, "Volver").click();
  await button(page, "Cambiar de cuenta").click();
  await register(page);
  await accept(page).click();
  await expectAccepted(page);
  expect((await required(page.request, "GET", "/ui-api/session")).user.email).toBe(email);
});

// --- As the application admits it --------------------------------------------------------------------

test("an application without passwords asks for none, and is entered with the emailed link", async ({ page, playwright, request }) => {
  const app = await createExternalApplication(playwright, token, { entry: "InviteOnly" });
  const organization = await openPanel(playwright, app);
  try {
    await changeAccess(organization, app, { entry: "InviteOnly", allowEmailLink: true });
    await page.route(url => url.pathname === "/callback", route => route.fulfill({ status: 200, contentType: "text/plain", body: "callback" }));
    const email = newEmail("invited");
    const link = await invite(organization, app.panel.organizationId, { applicationId: app.id, email });

    // Whoever goes straight to the application, and has no account yet, is not left waiting for an email.
    await page.goto(authorizeUrl(app));
    await expect(page.locator("#brand-name")).toHaveText(app.name);
    await expect(page.locator("#password")).toBeHidden();
    await expect(page.locator("#forgot-link")).toBeHidden();
    await expect(page.locator("#register-link")).toBeHidden();
    await expect(button(page, "Usar una passkey")).toBeVisible();
    await page.locator("#email").fill(email);
    await button(page, "Continuar").click();
    await expect(statusOf(page)).toHaveText(`${LINK_SENT} para continuar aquí. Si aún no tienes cuenta, sólo puedes crearla desde el correo de una invitación.`);
    await expectAccessible(page);

    await page.goto(link);
    await expectInvited(page, app.name, app.organization);
    await expect(page.locator("#register-form input:visible")).toHaveCount(2);
    await expect(page.locator("#register-description")).toHaveText("No necesitas contraseña: cada vez que entres te enviaremos un enlace a tu correo.");
    await expectAccessible(page);
    await page.getByLabel("Nombre completo").fill("Eva Invitada");
    await button(page, "Crear cuenta y continuar").click();
    await accept(page).click();
    await expectAccepted(page, app);

    // From then on the link does reach them, and takes them back to the application.
    await page.context().clearCookies();
    await page.goto(authorizeUrl(app));
    await page.locator("#email").fill(email);
    await button(page, "Continuar").click();
    await expect(statusOf(page)).toContainText(LINK_SENT);
    const back = await page.context().newPage();
    await back.route(url => url.pathname === "/callback", route => route.fulfill({ status: 200, contentType: "text/plain", body: "callback" }));
    await back.goto(linkIn(await waitForMail(email, "Magic link")));
    await back.waitForURL(url => url.pathname === "/callback");
    expect(new URL(back.url()).searchParams.get("code")).toBeTruthy();

    // Whoever is invited and has an account needs one step: the link.
    const person = await createPerson(request, token);
    await page.context().clearCookies();
    await page.goto(await invite(organization, app.panel.organizationId, { applicationId: app.id, email: person.email }));
    await expect(page.locator("#password")).toBeHidden();
    await button(page, "Continuar").click();
    await expect(statusOf(page)).toHaveText(`${LINK_SENT} para continuar aquí, o vuelve a abrir la invitación desde su correo.`);
    const another = await page.context().newPage();
    await another.goto(linkIn(await waitForMail(person.email, "Magic link")));
    await accept(another).click();
    await expectAccepted(another, app);

    // If the organization asks for passwords afterwards, whoever created the account without one chooses it by recovering it.
    await changeAccess(organization, app, { entry: "InviteOnly", allowPassword: true });
    await page.context().clearCookies();
    await page.goto(authorizeUrl(app));
    await page.locator("#email").fill(email);
    await button(page, "¿Olvidaste tu contraseña?").click();
    await button(page, "Enviar enlace").click();
    await expect(statusOf(page)).toHaveText("Si hay una cuenta con ese correo que puede usar contraseña, te enviamos un enlace para elegir una nueva. Revisa tu bandeja de entrada.");
    const reset = await page.context().newPage();
    await reset.goto(linkIn(await waitForMail(email, "Password reset")));
    const password = newPassword();
    await choosePassword(reset, password);
    await expect(statusOf(reset)).toHaveText("Tu contraseña quedó guardada. Ya puedes iniciar sesión con ella.");
    await expect(reset.getByRole("link", { name: "Continuar e iniciar sesión" })).toHaveAttribute("href", `/login?interaction_id=${new URL(page.url()).searchParams.get("interaction_id")}`);
    await signIn(page, password);
    await page.waitForURL(url => url.pathname === "/callback");
    expect(new URL(page.url()).searchParams.get("code")).toBeTruthy();
  } finally { await organization.dispose(); }
});

test("somebody new joins the team, with the second factor that the panel asks for", async ({ page }) => {
  const email = newEmail("member");
  await page.goto(await inviteToTeam(email, "Administrator"));
  await expectInvited(page, TEAM);
  await expect(page.getByText(TESTING)).toBeHidden();
  await expectAccessible(page);
  const password = await register(page);
  await expect(page.getByRole("heading", { name: "Activa la verificación en dos pasos" })).toBeVisible();
  await expect(heading(page)).not.toBeInViewport();

  // Whoever stops halfway has the account already.
  await page.locator("#enroll-totp-form").getByRole("button", { name: "Cancelar" }).click();
  await expect(page.locator("#page-subtitle")).toHaveText(`Inicia sesión con ${email} para verla. Es tu cuenta de AuthCenter: la empresa no verá tu contraseña.`);
  await signIn(page, password);
  await enrollSecondFactor(page, /\/invitacion$/);

  await expectInvited(page, TEAM);
  await expect(step(page)).toContainText("Podrás administrar la empresa.");
  await expect(step(page)).toContainText("Tus compañeros verán tu nombre y tu correo.");
  await expectAccessible(page);
  await accept(page).click();
  await expect(heading(page)).toHaveText(`Ya estás en el equipo de ${shop.organization}`);
  await expect(step(page)).toHaveText(`Ir a ${shop.organization}`);
  await expectAccessible(page);
  await step(page).getByRole("link", { name: `Ir a ${shop.organization}` }).click();
  await expect(page).toHaveURL(url => url.pathname === `/empresas/${shop.panel.organizationId}`);
  await expect(page.getByRole("heading", { level: 1, name: shop.organization })).toBeVisible();

  // The panel leaves nothing behind either.
  await button(page, "Cerrar sesión").click();
  await page.waitForURL(url => !url.pathname.startsWith("/empresas/"));
  await page.goto("/invitacion");
  await expect(heading(page)).toHaveText("Enlace incompleto");
});

test("whoever joins the team from another application is told that the panel asks to sign in", async ({ page, request }) => {
  const person = await createPerson(request, token);
  await page.goto(await inviteToShop(person.email));
  await signIn(page, person.password);
  await expect(accept(page)).toBeVisible();

  await page.goto(await inviteToTeam(person.email));
  await accept(page).click();
  await expect(heading(page)).toHaveText(`Ya estás en el equipo de ${shop.organization}`);
  await expect(step(page)).toContainText("Al entrar, te pediremos iniciar sesión otra vez con la verificación en dos pasos.");
  await expectAccessible(page);
  await step(page).getByRole("link").click();
  await expect(page).toHaveURL(url => url.pathname === "/login");
});

test("the emailed sign-in link goes on to the invitation in another tab", async ({ page, request }) => {
  const person = await createPerson(request, token);
  await page.goto(await inviteToTeam(person.email));
  await expectInvited(page, TEAM);
  await button(page, "Envíame un enlace de acceso").click();
  await expect(statusOf(page)).toHaveText("Si el correo tiene acceso a esta aplicación, te enviamos un enlace. Ábrelo en este navegador para continuar aquí, o vuelve a abrir la invitación desde su correo.");

  const another = await page.context().newPage();
  await another.goto(linkIn(await waitForMail(person.email, "Magic link")));
  await expect(another.locator("#join-description")).toContainText(person.email);
  await button(another, "Continuar").click();
  await enrollSecondFactor(another, /\/invitacion$/);

  await expectInvited(another, TEAM);
  await expect(step(another)).toContainText("Podrás ver la empresa, sin cambiar nada.");
  await accept(another).click();
  await expect(heading(another)).toHaveText(`Ya estás en el equipo de ${shop.organization}`);
});

test("an account without a password is told how to get in", async ({ page, request }) => {
  // Those that a company's provider or directory created, which cannot be prepared from here.
  const person = await createPerson(request, token);
  await describing(page, { hasPassword: false });
  await page.goto(await inviteToShop(person.email));
  await expectInvited(page);
  await expect(page.locator("#page-subtitle")).toHaveText(`Inicia sesión con ${person.email} para verla. Tu cuenta no tiene contraseña: usa una passkey, o inicia sesión donde siempre lo haces y vuelve a abrir esta invitación. Si te enviaron un correo para activar tu cuenta, ábrelo primero.`);
  await expect(page.locator("#login-form").getByRole("button").filter({ visible: true })).toHaveText(["Usar una passkey"]);
  await expect(page.locator("#password")).toBeHidden();
  await expectAccessible(page);

  // The panel admits the emailed link.
  await page.goto(await inviteToTeam(person.email));
  await expectInvited(page, TEAM);
  await expect(page.locator("#page-subtitle")).toHaveText(`Inicia sesión con ${person.email} para verla. Tu cuenta no tiene contraseña: pulsa «Continuar» y te enviaremos un enlace.`);
  await expectAccessible(page);
  await button(page, "Continuar").click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");
  await waitForMail(person.email, "Magic link");
});

test("whoever made their account without a password makes one from the invitation, and goes on with it", async ({ page, playwright }) => {
  const app = await createExternalApplication(playwright, token);
  const organization = await openPanel(playwright, app);
  const email = newEmail("invited");
  try {
    await changeAccess(organization, app, { entry: "InviteOnly", allowEmailLink: true });
    await page.goto(await invite(organization, app.panel.organizationId, { applicationId: app.id, email }));
    await page.getByLabel("Nombre completo").fill("Eva Invitada");
    await button(page, "Crear cuenta y continuar").click();
    await accept(page).click();
    await expectAccepted(page, app);
  } finally { await organization.dispose(); }
  await page.context().clearCookies();

  // The panel takes both; the shop, only passwords.
  await page.goto(await inviteToTeam(email));
  await expect(page.locator("#page-subtitle")).toHaveText(`Inicia sesión con ${email} para verla. Tu cuenta no tiene contraseña: pulsa «Continuar» y te enviaremos un enlace, o crea una contraseña con «¿Olvidaste tu contraseña?».`);
  await expect(button(page, "¿Olvidaste tu contraseña?")).toBeVisible();
  await expect(page.locator("#password")).toBeHidden();
  await expectAccessible(page);
  await page.goto(await inviteToShop(email));
  await expectInvited(page);
  await expect(page.locator("#page-subtitle")).toHaveText(`Inicia sesión con ${email} para verla. Tu cuenta no tiene contraseña: entra con una passkey, si la tienes, o crea una contraseña con «¿Olvidaste tu contraseña?».`);
  await expect(page.locator("#login-form").getByRole("button").filter({ visible: true })).toHaveText(["¿Olvidaste tu contraseña?", "Usar una passkey"]);
  await expectAccessible(page);
  await button(page, "¿Olvidaste tu contraseña?").click();
  await button(page, "Enviar enlace").click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace para elegir una nueva.");

  const another = await page.context().newPage();
  await another.goto(linkIn(await waitForMail(email, "Password reset")));
  const password = newPassword();
  await choosePassword(another, password);
  await another.getByRole("link", { name: "Volver a la invitación" }).click();
  await expectInvited(another);
  await signIn(another, password);
  await accept(another).click();
  await expectAccepted(another);
});

test("confirming an address never goes on into an invitation", async ({ page, request }) => {
  const person = await createUsedAccount(request);
  const confirmation = linkIn(await waitForMail(person.email, "Email confirmation"));
  await page.goto(await inviteToShop(person.email));
  // It leaves the invitation for the link that chooses the password, which is the one that goes on into it.
  await button(page, "Enviarme un correo para elegirla").click();
  await expect(statusOf(page)).toHaveText("Te enviamos un correo. Abre su enlace para elegir la contraseña y vuelve aquí.");

  const another = await page.context().newPage();
  await another.goto(confirmation);
  await button(another, "Confirmar correo").click();
  await expect(statusOf(another)).toHaveText("Tu correo quedó confirmado. Ya puedes iniciar sesión.");
  await another.getByRole("link", { name: "Iniciar sesión", exact: true }).click();
  await expect(another).toHaveURL(url => url.pathname === "/login" && url.searchParams.get("application") === lenient.code);
  await expect(another.locator("#login-form")).toBeVisible();
  await expect(heading(another)).not.toContainText("te invita a");
});

test("without knowing how the application is entered, the page offers to try again", async ({ page, request }) => {
  const person = await createPerson(request, token);
  await routeOnce(page, "**/ui-api/session/login-options?*", route => route.fulfill({ status: 503, json: {} }));
  await page.goto(await inviteToShop(person.email));
  await expect(heading(page)).toHaveText("No pudimos abrir tu invitación");
  await button(page, "Volver a intentarlo").click();
  await expectInvited(page);
  await expect(page.locator("#password")).toBeVisible();
});

test("a sign-in that comes back through the login page goes on to the invitation", async ({ page, request }) => {
  const person = await createPerson(request, token);
  await page.goto(await inviteToTeam(person.email));
  await expectInvited(page, TEAM);

  // Where the answer of an organization's identity provider arrives, without one.
  await page.goto("/login?application=AUTHCENTER_ORGANIZATIONS&return_url=%2Finvitacion");
  await expectInvited(page, TEAM);
  await page.goto("/login?application=AUTHCENTER_ORGANIZATIONS&return_url=%2Finvitacion&federation_error=FEDERATION_CANCELLED");
  await expect(statusOf(page)).toHaveText("Cancelaste el inicio de sesión en tu organización.");
  await signIn(page, person.password);
  await button(page.locator("#join-view"), "Continuar").click();
  await enrollSecondFactor(page, /\/invitacion$/);

  await expectInvited(page, TEAM);
  await expect(accept(page)).toBeVisible();
});

/** A link that somebody asked for elsewhere, to sign in to the application. */
async function signInLink(request, { email }, applicationCode) {
  await required(request, "POST", "/api/auth/magic-link/request", { data: { email, applicationCode } });
  return linkIn(await waitForMail(email, "Magic link"));
}

test("the emailed link of another sign-in is not taken by an unfinished invitation", async ({ page, request }) => {
  const mail = await createApplication(request, token, { magicLink: true });
  const [person, other, third] = [await createPerson(request, token), await registerUser(request, mail.code, { fullName: "Otra Persona" }), await createPerson(request, token)];
  await page.goto(await inviteToTeam(person.email));
  await button(page, "Envíame un enlace de acceso").click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");
  const own = linkIn(await waitForMail(person.email, "Magic link"));

  const open = async link => {
    const tab = await page.context().newPage();
    await tab.goto(link);
    return tab;
  };
  // Of another application, and of another person in the same one.
  const portal = await open(await signInLink(request, other, mail.code));
  await expectPortal(portal, other.fullName);
  const joining = await open(await signInLink(request, third, "AUTHCENTER_ORGANIZATIONS"));
  await expect(joining.locator("#join-description")).toContainText(third.email);
  // Nor does the page where another one chooses a password send them there.
  await required(request, "POST", "/api/auth/forgot-password", { data: { email: other.email, applicationCode: mail.code } });
  const reset = await open(linkIn(await waitForMail(other.email, "Password reset")));
  const password = newPassword();
  await choosePassword(reset, password);
  await expect(statusOf(reset)).toContainText("Tu contraseña se cambió.");
  await expect(reset.locator("#next-link")).toHaveText("Iniciar sesión");

  // Its own one still goes on to it.
  const invited = await open(own);
  await expect(invited.locator("#join-description")).toContainText(person.email);
  await invited.locator("#join-view").getByRole("button", { name: "Cancelar" }).click();
  await expect(heading(invited)).toHaveText(`${shop.organization} te invita a ${TEAM}`);
  await expect(invited.locator("#password")).toBeFocused();

  // The same once the invitation is canceled.
  await page.goto("/invitacion");
  await button(page, "Envíame un enlace de acceso").click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");
  await cancel(person.email);
  await page.context().clearCookies();
  await expectPortal(await open(await signInLink(request, other, mail.code)), other.fullName);
});

test("the emailed link is used even if the invitation cannot be read", async ({ page, request }) => {
  const person = await createPerson(request, token);
  await page.goto(await inviteToTeam(person.email));
  const refusals = [
    tab => refusingOnce(tab, "describe", 429, "RATE_LIMITED"),
    tab => routeOnce(tab, "**/ui-api/session/login-options?*", route => route.fulfill({ status: 503, json: {} }))
  ];
  for (const refuse of refusals) {
    await button(page, "Envíame un enlace de acceso").click();
    await expect(statusOf(page)).toContainText("te enviamos un enlace");
    const tab = await page.context().newPage();
    await refuse(tab);
    await tab.goto(linkIn(await waitForMail(person.email, "Magic link")));
    await expect(tab.locator("#join-description")).toContainText(person.email);
    // It was read again for that, so the page says whose it is, also going back from there.
    await expect(heading(tab)).toHaveText(`${shop.organization} te invita a ${TEAM}`);
    await tab.locator("#join-view").getByRole("button", { name: "Cancelar" }).click();
    await expect(heading(tab)).toHaveText(`${shop.organization} te invita a ${TEAM}`);
    await expect(tab.locator("#password")).toBeFocused();
    await expect(tab.locator("#email")).toHaveValue(person.email);
    await page.reload();
  }
});

test("an emailed link that failed is told even if the invitation cannot be read either", async ({ page, request }) => {
  const person = await createPerson(request, token);
  await page.goto(await inviteToTeam(person.email));
  await button(page, "Envíame un enlace de acceso").click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");
  const link = linkIn(await waitForMail(person.email, "Magic link"));
  await required(request, "POST", "/ui-api/session/magic-link", { data: { token: new URL(link).searchParams.get("token") } });

  const tab = await page.context().newPage();
  const answer = await refusing(tab, "describe", 429, "RATE_LIMITED");
  await tab.goto(link);
  await expect(heading(tab)).toHaveText("No pudimos abrir tu invitación");
  await expect(step(tab)).toContainText("Demasiados intentos seguidos. Espera un minuto y vuelve a intentarlo.");
  await expect(statusOf(tab)).toHaveText("Este enlace de acceso ya se usó. Pide uno nuevo.");
  await expectAccessible(tab);
  // Once it is read, there is where to ask for it.
  answer();
  await button(tab, "Volver a intentarlo").click();
  await expectInvited(tab, TEAM);
  await expect(button(tab, "Envíame un enlace de acceso")).toBeVisible();
});

// --- Whose the application is ------------------------------------------------------------------------

test("in production, people read whose the application is, whatever way its names are written", async ({ page, playwright, request }) => {
  const domain = `${randomBytes(4).toString("hex")}.example.test`;
  const bakery = await createExternalApplication(playwright, token, { name: "לחם 24", organization: "מאפיית השיבולת", entry: "InviteOnly", url: `https://${domain}` });
  await promote(playwright, bakery, domain);
  const own = await openPanel(playwright, bakery);
  const person = await createPerson(request, token);
  const link = await invite(own, bakery.panel.organizationId, { applicationId: bakery.id, email: person.email });
  await own.dispose();
  await page.goto(link);
  await expectInvited(page, bakery.name, bakery.organization);
  await expect(heading(page).locator("bdi")).toHaveText([bakery.organization, bakery.name]);
  await expect(page.getByText(TESTING)).toBeHidden();
  await expectAccessible(page);
  await signIn(page, person.password);

  const origin = page.locator("#invitation-text");
  await expect(origin).toHaveText(`AuthCenter comprobó que ${bakery.organization} controla ${domain}.`);
  await expect(heading(page)).toHaveAccessibleDescription(`AuthCenter comprobó que ${bakery.organization} controla ${domain}.`);
  await expectInOrder(origin, ` controla ${domain}.`);
  await expectAccessible(page);

  // As the server answers once the weekly review loses the domain, which takes three weeks.
  await describing(page, { verifiedDomain: null }, routeOnce);
  await page.reload();
  await expect(origin).toHaveText(`AuthCenter ya no puede comprobar que esta dirección sea de ${bakery.organization}: ${domain}.`);
  await expectInOrder(origin, `: ${domain}.`);
  await expectAccessible(page);

  await accept(page).click();
  await expect(step(page).getByRole("link")).toHaveAttribute("href", `https://${domain}/`);
  await expect(step(page).getByRole("link")).toHaveText(`Ir a ${domain}`);
});

// --- What no longer is as it was -----------------------------------------------------------------------

test("an invitation that ended says what to do", async ({ page, request }) => {
  const person = await createPerson(request, token);
  const link = await inviteToShop(person.email);
  const { csrfToken } = await required(panel, "GET", "/ui-api/session");
  const headers = { "X-AuthCenter-CSRF": csrfToken };
  const invitations = `/api/organizations/${shop.panel.organizationId}/applications/${shop.id}/invitations`;
  const { id } = (await required(panel, "GET", invitations)).find(invitation => invitation.email === person.email);
  await page.goto(link);
  await signIn(page, person.password);
  await expect(accept(page)).toBeVisible();

  // Sent again while they read it.
  await required(panel, "POST", `/api/organizations/${shop.panel.organizationId}/invitations/${id}/resend`, { headers });
  await accept(page).click();
  await expect(heading(page)).toHaveText("Invitación no disponible");
  await expect(heading(page)).toHaveAccessibleDescription(ENDED);
  await expect(step(page)).toContainText("Si ya la aceptaste, entra directamente donde te invitaron. Si no puedes entrar, pide otra a quien te invitó.");
  await expectAccessible(page);
  await page.reload();
  await expectEnded(page);

  // The new one works, in the same tab too.
  const again = linkIn(await waitForMail(person.email, "Access governance"));
  await page.goto(again);
  await accept(page).click();
  await expectAccepted(page);
  // And tells nobody else that it was accepted.
  await page.context().clearCookies();
  await page.reload();
  await expectEnded(page);

  await refusing(page, "describe", 410, "INVITATION_EXPIRED");
  await page.reload();
  await expect(step(page)).toHaveText("Esta invitación caducó. Pide otra a quien te invitó.");
  await expectAccessible(page);

  const another = await page.context().newPage();
  await another.goto("/invitacion");
  await expect(heading(another)).toHaveText("Enlace incompleto");
  await expect(step(another)).toHaveText("A este enlace le falta una parte. Abre la invitación con el botón del correo que recibiste.");
  await expectAccessible(another);
});

test("an invitation canceled while they sign in says so, whatever way they do", async ({ page, request }) => {
  const person = await registerUser(request, lenient.code);
  await addVirtualAuthenticator(page);
  await signInWithPassword(page, person, `/login?application=${lenient.code}&return_url=/portal%23security`);
  page.once("dialog", dialog => dialog.accept("Portátil de prueba"));
  await button(page, "Agregar passkey").click();
  await page.locator("#reauth-password").fill(person.password);
  await button(page, "Confirmar").click();
  await expect(statusOf(page)).toHaveText("Passkey registrada.");
  await page.context().clearCookies();
  // Confirmed, or they would be asked to register.
  const confirmed = await createPerson(request, token);

  await page.goto(await inviteToShop(confirmed.email));
  await expectInvited(page);
  await cancel(confirmed.email, shop.id);
  await signIn(page, confirmed.password);
  await expectEnded(page);
  await expectAccessible(page);

  // The passkey of the other account, which the invitation does not let in either.
  await page.goto(await inviteToShop(confirmed.email));
  await expectInvited(page);
  await cancel(confirmed.email, shop.id);
  await page.locator("#email").evaluate((input, value) => { input.value = value; }, person.email);
  await button(page, "Usar una passkey").click();
  await expectEnded(page);
});

const redeeming = page => page.waitForResponse(response => new URL(response.url()).pathname === "/ui-api/session/magic-link");

test("no step of a sign-in goes under an invitation that ended", async ({ page, request }) => {
  const person = await createPerson(request, token);
  // With the password, on a page that was open: the panel would offer to join it.
  await page.goto(await inviteToTeam(person.email));
  await expectInvited(page, TEAM);
  await cancel(person.email);
  const signedIn = page.waitForResponse(response => new URL(response.url()).pathname === "/ui-api/session/login");
  await signIn(page, person.password);
  expect((await (await signedIn).json()).data.requiresJoin).toBe(true);
  await expectEnded(page);
  await expect(page.locator("[data-view]:visible")).toHaveCount(1);

  // With the emailed link, whatever the server asks for next, which depends on what the person has.
  const other = await createPerson(request, token);
  await page.goto(await inviteToTeam(other.email));
  await button(page, "Envíame un enlace de acceso").click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");
  await cancel(other.email);
  const link = linkIn(await waitForMail(other.email, "Magic link"));
  const kept = await page.evaluate(() => Object.entries(localStorage));
  for (const asks of [
    { requiresMfa: true, mfaPendingToken: "pending" }, { requiresMfaEnrollment: true, enrollmentToken: "pending" },
    { requiresPasskeyEnrollment: true, enrollmentToken: "pending" }, { requiresPasswordChange: true, passwordChangeToken: "pending" }
  ]) {
    // What the page kept to go on with is for one link.
    await page.evaluate(items => { for (const [key, value] of items) localStorage.setItem(key, value); }, kept);
    const tab = await page.context().newPage();
    await tab.route("**/ui-api/session/magic-link", route => route.fulfill({ json: { success: true, data: { ...asks, expiresIn: 300 } } }));
    await Promise.all([redeeming(tab), tab.goto(link, { waitUntil: "networkidle" })]);
    await expectEnded(tab);
    await expect(tab.locator("[data-view]:visible"), Object.keys(asks)[0]).toHaveCount(1);
    await tab.close();
  }
});

test("an invitation canceled during the second factor or the emailed link says so", async ({ page, request }) => {
  const person = await createPerson(request, token);
  const strict = await createApplication(request, token, { requireMfa: true });
  await required(request, "POST", `/api/users/${person.id}/applications/${strict.id}`, { token });
  await signInWithPassword(page, person, `/login?application=${strict.code}&return_url=/portal`);
  const secret = await enrollSecondFactor(page, /\/portal$/);
  await page.context().clearCookies();

  await page.goto(await inviteToShop(person.email));
  await signIn(page, person.password);
  await expect(page.getByRole("heading", { name: "Verificación en dos pasos" })).toBeVisible();
  await cancel(person.email, shop.id);
  await page.locator("#mfa-code").fill(await totp(secret));
  await button(page, "Verificar").click();
  await expectEnded(page);

  await page.goto(await inviteToTeam(person.email));
  await button(page, "Envíame un enlace de acceso").click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");
  await cancel(person.email);
  const another = await page.context().newPage();
  // Anybody may join the panel, so the link is good and there would be a step after it: it is looked at once that is over.
  const [redeemed] = await Promise.all([redeeming(another), another.goto(linkIn(await waitForMail(person.email, "Magic link")), { waitUntil: "networkidle" })]);
  expect((await redeemed.json()).data.requiresJoin).toBe(true);
  await expectEnded(another);
  // Nor is another one sent, which would never arrive.
  await button(page, "Envíame un enlace de acceso").click();
  await expectEnded(page);
});

test("an account that appears while the page is open is not registered twice", async ({ page, request }) => {
  const email = newEmail("invited");
  await page.goto(await inviteToShop(email));
  await expectInvited(page);
  const password = newPassword();
  await required(request, "POST", "/api/users", { token, data: { email, password, fullName: "Eva Invitada" } });

  await register(page);
  await expect(statusOf(page)).toHaveText("Ya hay una cuenta con este correo.");
  await expect(page.locator("#page-subtitle")).toHaveText(`Inicia sesión con ${email} para verla. Es tu cuenta de AuthCenter: la empresa no verá tu contraseña.`);
  await signIn(page, password);
  await accept(page).click();
  await expectAccepted(page);

  // Nor taken back if somebody began to use it.
  const person = await registerUser(request, lenient.code);
  await page.context().clearCookies();
  await page.goto(await inviteToShop(person.email));
  await expectInvited(page);
  await letIn(request, person);
  await register(page);
  await expect(step(page)).toContainText("falta confirmarlo");
});

test("a session that changes in another tab is not the one that accepts", async ({ page, request }) => {
  const [person, other] = [await createPerson(request, token), await registerUser(request, lenient.code)];
  await page.goto(await inviteToShop(person.email));
  await signIn(page, person.password);
  await expect(accept(page)).toBeVisible();

  await signOutInSecondTab(page);
  await accept(page).click();
  await expect(statusOf(page)).toHaveText("Tu sesión terminó. Inicia sesión otra vez para aceptar.");
  await signIn(page, person.password);
  await expect(accept(page)).toBeVisible();

  await signInInSecondTab(page, other, lenient.code);
  await accept(page).click();
  await expect(step(page)).toContainText(`Esta invitación es para ${person.email} y ahora usas ${other.email}.`);
});

test("too many attempts say so, and it goes on from where it was", async ({ page, request }) => {
  const [person, limited] = [await createPerson(request, token), "Demasiados intentos seguidos. Espera un minuto y vuelve a intentarlo."];
  await refusingOnce(page, "describe", 429, "RATE_LIMITED");
  await page.goto(await inviteToShop(person.email));
  await expect(heading(page)).toHaveText("No pudimos abrir tu invitación");
  await expect(step(page)).toContainText(limited);
  await expectAccessible(page);
  await button(page, "Volver a intentarlo").click();
  await expectInvited(page);
  await signIn(page, person.password);

  await refusingOnce(page, "accept", 429, "RATE_LIMITED");
  const release = await hold(page, "accept");
  await accept(page).click();
  await expect(statusOf(page)).toHaveText("Aceptando…");
  await expect(accept(page)).toBeFocused();
  release();
  await expect(statusOf(page)).toHaveText(limited);
  await expect(accept(page)).toBeFocused();
  await expectAccessible(page);
  // Nobody has a place for them, for now.
  await refusingOnce(page, "accept", 409, "APPLICATION_TEST_LIMIT_REACHED");
  await accept(page).click();
  await expect(statusOf(page)).toHaveText("Esta aplicación está en pruebas y ya llegó a su límite de personas. Díselo a quien te invitó y vuelve a intentarlo cuando haya sitio.");
  await accept(page).click();
  await expectAccepted(page);

  await page.context().clearCookies();
  await page.goto(await inviteToShop(newEmail("invited")));
  await refusingOnce(page, "register", 429, "RATE_LIMITED");
  await register(page, { fullName: "Eva Invitada" });
  await expect(statusOf(page)).toContainText("Demasiados intentos.");
  await expect(page.getByLabel("Nombre completo")).toHaveValue("Eva Invitada");
  await button(page, "Crear cuenta y continuar").click();
  await expect(accept(page)).toBeVisible();
});

test("opening the link without JavaScript changes nothing", async ({ page, browser, request }) => {
  const person = await createPerson(request, token);
  const link = await inviteToShop(person.email);
  const scanner = await browser.newContext({ javaScriptEnabled: false });
  const opened = await (await scanner.newPage()).goto(link);
  expect([opened.status(), opened.headers()["referrer-policy"]]).toEqual([200, "no-referrer"]);
  await scanner.close();

  await page.goto(link);
  await expectInvited(page);
  await signIn(page, person.password);
  await accept(page).click();
  await expectAccepted(page);
});
