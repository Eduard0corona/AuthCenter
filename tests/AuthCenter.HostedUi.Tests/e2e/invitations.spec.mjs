import { randomBytes } from "node:crypto";
import { expect, test } from "@playwright/test";
import {
  adminToken, baseURL, call, createApplication, createExternalApplication, createPerson, enrollSecondFactor, expectAccessible, expectInOrder, fillCredentials,
  invite, linkIn, LONG_NAME, LONG_ORGANIZATION, newEmail, newPassword, openPanel, promote, registerUser, required, signInInSecondTab, signInWithPassword,
  signOutInSecondTab, statusOf, waitForMail
} from "./support.mjs";

// The page that the email of an invitation opens: who invites and to what, how to say who one is, and
// what accepting gives. Until then nothing changes, whoever opens the link and however many times.

const TESTING = "Aplicación en pruebas. AuthCenter todavía no ha comprobado de quién es.";
const TEAM = "su equipo";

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
const answering = (page, action, status, body, options) => page.route(`**/ui-api/session/invitation/${action}`, route => route.fulfill({ status, json: body }), options);
const refusing = (page, action, status, errorCode, options) => answering(page, action, status, { success: false, errorCode, message: "In English." }, options);

/** The answer of describe with these values instead. */
const describing = (page, change, options) => page.route("**/ui-api/session/invitation/describe", async route => {
  const response = await route.fetch();
  const body = await response.json();
  await route.fulfill({ response, json: { ...body, data: { ...body.data, ...change } } });
}, options);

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
  const password = await register(page);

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
  await expectAccessible(page);

  // In another tab of the same browser, which has nothing of this one.
  const another = await page.context().newPage();
  await another.goto(linkIn(await waitForMail(person.email, "Password reset")));
  const password = newPassword();
  await another.locator("#new-password").fill(password);
  await another.locator("#confirm-password").fill(password);
  await button(another, "Guardar contraseña").click();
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
  await page.waitForURL("**/portal");

  await page.goto(await inviteToShop(person.email));
  await accept(page).click();
  await expectAccepted(page);
});

test("whoever is signed in with another account changes it here", async ({ page, request }) => {
  const [invited, other] = [await createPerson(request, token), await registerUser(request, lenient.code)];
  await signInWithPassword(page, other, `/login?application=${lenient.code}&return_url=/portal`);
  await page.waitForURL("**/portal");
  await page.goto(await inviteToShop(invited.email));

  await expectInvited(page);
  await expect(heading(page)).toHaveAccessibleDescription(`Esta invitación es para ${invited.email} y ahora usas ${other.email}.`);
  await expectAccessible(page);
  await button(page, "Cambiar de cuenta").click();
  await expectInvited(page);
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
  await page.waitForURL("**/portal");
  await page.goto(await inviteToShop(email));

  await button(page, "Cambiar de cuenta").click();
  await register(page);
  await accept(page).click();
  await expectAccepted(page);
  expect((await required(page.request, "GET", "/ui-api/session")).user.email).toBe(email);
});

// --- As the application admits it --------------------------------------------------------------------

test("an application without passwords asks for none, and is entered with the emailed link", async ({ page, request }) => {
  // An organization cannot turn them off yet, so the server is asked with one and the page is told that there are none.
  const passwords = [];
  await page.route("**/ui-api/session/login-options?*", async route => {
    const response = await route.fetch();
    const body = await response.json();
    await route.fulfill({ response, json: { ...body, data: { ...body.data, allowPasswordLogin: false, allowMagicLink: true } } });
  });
  await describing(page, { asksPassword: false });
  await page.route("**/ui-api/session/invitation/register", route => {
    const data = route.request().postDataJSON();
    passwords.push(data.password);
    return route.continue({ postData: { ...data, password: newPassword() } });
  });
  await page.goto(await inviteToShop(newEmail("invited")));

  await expect(page.locator("#register-form input:visible")).toHaveCount(2);
  await expect(page.locator("#register-description")).toHaveText("No necesitas contraseña: cada vez que entres te enviaremos un enlace a tu correo.");
  await expectAccessible(page);
  await page.getByLabel("Nombre completo").fill("Eva Invitada");
  await button(page, "Crear cuenta y continuar").click();
  await accept(page).click();
  await expectAccepted(page);
  expect(passwords).toEqual([null]);

  // Whoever has an account needs one step: the link.
  const asked = [];
  await page.route("**/api/auth/magic-link/request", route => { asked.push(route.request().postDataJSON().email); return route.fulfill({ json: { success: true } }); });
  const person = await createPerson(request, token);
  await page.context().clearCookies();
  await page.goto(await inviteToShop(person.email));
  await expect(page.locator("#password")).toBeHidden();
  await button(page, "Continuar").click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");
  expect(asked).toEqual([person.email]);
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
  await expectAccessible(page);
  await step(page).getByRole("link", { name: `Ir a ${shop.organization}` }).click();
  await expect(page).toHaveURL(url => url.pathname === `/empresas/${shop.panel.organizationId}`);
  await expect(page.getByRole("heading", { level: 1, name: shop.organization })).toBeVisible();
});

test("the emailed sign-in link goes on to the invitation in another tab", async ({ page, request }) => {
  const person = await createPerson(request, token);
  await page.goto(await inviteToTeam(person.email));
  await expectInvited(page, TEAM);
  await button(page, "Envíame un enlace de acceso").click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");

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

test("a sign-in that comes back through the login page goes on to the invitation", async ({ page, request }) => {
  const person = await createPerson(request, token);
  await page.goto(await inviteToTeam(person.email));
  await expectInvited(page, TEAM);

  // Where the answer of an organization's identity provider arrives.
  await page.goto("/login?application=AUTHCENTER_ORGANIZATIONS&return_url=%2Finvitacion");
  await fillCredentials(page, person);
  await button(page.locator("#join-view"), "Continuar").click();
  await enrollSecondFactor(page, /\/invitacion$/);

  await expectInvited(page, TEAM);
  await expect(accept(page)).toBeVisible();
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
  await describing(page, { verifiedDomain: null }, { times: 1 });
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
  const ended = "Esta invitación ya no sirve. Puede que te enviaran otra más reciente o que la cancelaran.";
  await expect(heading(page)).toHaveText("Invitación no disponible");
  await expect(heading(page)).toHaveAccessibleDescription(ended);
  await expect(step(page)).toContainText("Si ya la aceptaste, no la necesitas: entra directamente donde te invitaron.");
  await expectAccessible(page);
  await page.reload();
  await expect(step(page)).toContainText(ended);

  // The new one works, in the same tab too.
  const again = linkIn(await waitForMail(person.email, "Access governance"));
  await page.goto(again);
  await accept(page).click();
  await expectAccepted(page);
  // And tells nobody else that it was accepted.
  await page.context().clearCookies();
  await page.reload();
  await expect(step(page)).toContainText(ended);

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
  await refusing(page, "describe", 429, "RATE_LIMITED", { times: 1 });
  await page.goto(await inviteToShop(person.email));
  await expect(heading(page)).toHaveText("No pudimos abrir tu invitación");
  await expect(step(page)).toContainText(limited);
  await expectAccessible(page);
  await button(page, "Volver a intentarlo").click();
  await expectInvited(page);
  await signIn(page, person.password);

  await refusing(page, "accept", 429, "RATE_LIMITED", { times: 1 });
  await accept(page).click();
  await expect(statusOf(page)).toHaveText(limited);
  await expect(accept(page)).toBeFocused();
  await expectAccessible(page);
  // Nobody has a place for them, for now.
  await refusing(page, "accept", 409, "APPLICATION_TEST_LIMIT_REACHED", { times: 1 });
  await accept(page).click();
  await expect(statusOf(page)).toHaveText("Esta aplicación está en pruebas y ya llegó a su límite de personas. Díselo a quien te invitó y vuelve a intentarlo cuando haya sitio.");
  await accept(page).click();
  await expectAccepted(page);

  await page.context().clearCookies();
  await page.goto(await inviteToShop(newEmail("invited")));
  await refusing(page, "register", 429, "RATE_LIMITED", { times: 1 });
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
