import { execFileSync } from "node:child_process";
import { randomBytes } from "node:crypto";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { createServer } from "node:https";
import { tmpdir } from "node:os";
import path from "node:path";
import { expect, test } from "@playwright/test";
import {
  addVirtualAuthenticator, adminToken, authorizationRequest, authorizeUrl, baseURL, call, changeAccess, changeAppearance, changeInConsole, choosePassword, confirmWithPassword, createApplication, createClient, createExternalApplication, createPerson,
  enterExternalApplication, exchangeForIdToken, expectAccessible, expectInOrder, expectPortal, fillCredentials, invite, linkIn, logoutUrl, LONG_NAME, LONG_ORGANIZATION, newEmail, newPassword, openInConsole, openPanel, promote, registerUser, required, routeOnce, routeUntilTold, signInWithPassword, signOutInSecondTab, statusOf, waitForMail
} from "./support.mjs";

// Entering the application of an organization: the hosted login says whose it is and what it would
// get, and nothing happens until the person accepts.

const TESTING = "Aplicación en pruebas. AuthCenter todavía no ha comprobado de quién es.";
// The address of a new application, https://app. before it and / after it, has at most 200 characters.
const LONG_DOMAIN = `${[63, 63, 54].map(length => "w".repeat(length)).join(".")}.test`;

let token;
let shop;

test.beforeAll(async ({ playwright }) => {
  const request = await playwright.request.newContext({ baseURL });
  token = await adminToken(request);
  await request.dispose();
  shop = await createExternalApplication(playwright, token);
});

test.beforeEach(async ({ page }) => {
  // The application itself: only what it receives matters here.
  await page.route(url => ["/callback", "/e2e-callback"].includes(url.pathname), route => route.fulfill({ status: 200, contentType: "text/plain", body: "callback" }));
});

const entry = page => page.locator("#entry-view");
const title = (page, name) => page.getByRole("heading", { name: `Entrar a ${name}`, exact: true });

const origin = page => page.locator("#entry-title + p");

/** Whose the application is: right after the title, which keeps the focus and says it too. */
async function expectOrigin(page, name, text) {
  await expect(title(page, name)).toBeFocused();
  await expect(title(page, name)).toHaveAccessibleDescription(text);
  await expect(origin(page)).toBeVisible();
  await expect(origin(page)).toHaveText(text);
  await expect(page.getByText(TESTING).filter({ visible: true })).toHaveCount(text === TESTING ? 1 : 0);
}

/** As the server answers once the weekly review loses the domain, which takes three weeks. */
async function loseDomain(page, domain) {
  await page.route(/\/oauth\/interactions\/[^/]+$/, async route => {
    const response = await route.fetch();
    const { data, ...body } = await response.json();
    expect(data.external.verifiedDomain).toBe(domain);
    await route.fulfill({ response, json: { ...body, data: { ...data, external: { ...data.external, verifiedDomain: null } } } });
  });
}

/** What the application received, once the browser is back at it. */
async function answerOf(page, { redirectUri }) {
  await page.waitForURL(url => url.pathname === new URL(redirectUri).pathname);
  return new URL(page.url()).searchParams;
}

test("a person with an account accepts and enters", async ({ page, request }) => {
  const person = await createPerson(request, token);

  await signInWithPassword(page, person, authorizeUrl(shop));

  await expect(title(page, shop.name)).toBeFocused();
  await expect(entry(page)).toContainText(`${shop.organization} recibirá:`);
  await expect(entry(page).getByRole("listitem")).toHaveText(["Tu nombre", `Tu correo, ${person.email}`]);
  await expect(entry(page)).toContainText("No recibe tu contraseña ni sabe qué otras aplicaciones usas.");
  await expectOrigin(page, shop.name, TESTING);
  // Which account it is, said once.
  await expect(page.getByText("Entras con tu cuenta")).toBeHidden();
  await expect(page.locator("#consent")).toBeHidden();
  await expectAccessible(page);
  await page.getByRole("button", { name: "Aceptar y entrar" }).click();
  expect((await answerOf(page, shop)).get("code")).toBeTruthy();

  // The second time there is nothing to ask.
  await page.goto(authorizeUrl(shop));
  expect((await answerOf(page, shop)).get("code")).toBeTruthy();
});

test("a new person signs up from the application and enters", async ({ page }) => {
  const email = newEmail("customer");
  const password = newPassword();
  await page.goto(authorizeUrl(shop));
  await expect(page.getByText(TESTING)).toBeVisible();
  await expect(page.locator("#page-subtitle")).toHaveText("Usa tu cuenta de AuthCenter. La aplicación nunca verá tu contraseña.");
  await expectAccessible(page);

  await page.getByRole("button", { name: "Crear cuenta" }).click();
  await expect(page.locator("#register-description")).toHaveText(`Con esta cuenta entrarás a ${shop.name}.`);
  await page.getByLabel("Nombre completo").fill("Eva Clienta");
  await page.locator("#register-email").fill(email);
  await page.locator("#register-password").fill(password);
  await page.locator("#register-confirm").fill(password);
  await page.getByRole("button", { name: "Crear cuenta", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Revisa tu correo" })).toBeVisible();
  await page.goto(linkIn(await waitForMail(email, "Email confirmation")));
  await confirmWithPassword(page, password);

  await expect(entry(page).getByRole("listitem")).toHaveText(["Tu nombre", `Tu correo, ${email}`]);
  await page.getByRole("button", { name: "Aceptar y entrar" }).click();
  expect((await answerOf(page, shop)).get("code")).toBeTruthy();
});

test("in production, people read which domain AuthCenter checked instead of the notice", async ({ page, browser, playwright, request }) => {
  const app = await createExternalApplication(playwright, token, { name: LONG_NAME, organization: LONG_ORGANIZATION, url: `https://app.${LONG_DOMAIN}` });
  const person = await createPerson(request, token);
  const visitor = await (await browser.newContext()).newPage();
  await visitor.goto(authorizeUrl(app));
  await expect(visitor.getByText(TESTING)).toBeVisible();
  await signInWithPassword(page, person, authorizeUrl(app));
  await expectOrigin(page, app.name, TESTING);
  await expectAccessible(page);

  await promote(playwright, app, LONG_DOMAIN);

  await visitor.goto(authorizeUrl(app));
  await expect(visitor.locator("#page-subtitle")).toHaveText("Usa tu cuenta de AuthCenter. La aplicación nunca verá tu contraseña.");
  await expect(visitor.getByText(TESTING)).toBeHidden();
  await visitor.context().close();
  await page.goto(authorizeUrl(app));
  await expectOrigin(page, app.name, `AuthCenter comprobó que ${LONG_ORGANIZATION} controla ${LONG_DOMAIN}.`);
  await expectAccessible(page);
  await page.getByRole("button", { name: "Aceptar y entrar" }).click();
  expect((await answerOf(page, app)).get("code")).toBeTruthy();
});

test("in production without its domain, people read where they go back to, and enter", async ({ page, playwright, request }) => {
  const app = await createExternalApplication(playwright, token, { name: LONG_NAME, organization: LONG_ORGANIZATION, url: `https://app.${LONG_DOMAIN}` });
  await promote(playwright, app, LONG_DOMAIN);
  await loseDomain(page, LONG_DOMAIN);

  await signInWithPassword(page, await createPerson(request, token), authorizeUrl(app));

  await expectOrigin(page, app.name, `AuthCenter ya no puede comprobar que esta dirección sea de ${LONG_ORGANIZATION}: app.${LONG_DOMAIN}.`);
  await expectAccessible(page);
  await page.getByRole("button", { name: "Aceptar y entrar" }).click();
  expect((await answerOf(page, app)).get("code")).toBeTruthy();
});

test("a name written from right to left does not disorder the address after it", async ({ page, playwright, request }) => {
  const app = await createExternalApplication(playwright, token, { organization: "מאפיית השיבולת", url: "https://123.example.test" });
  await promote(playwright, app, "123.example.test");
  await signInWithPassword(page, await createPerson(request, token), authorizeUrl(app));
  await expectOrigin(page, app.name, `AuthCenter comprobó que ${app.organization} controla 123.example.test.`);
  await expectInOrder(origin(page), " controla 123.example.test.");

  await loseDomain(page, "123.example.test");
  await page.goto(authorizeUrl(app));
  await expectOrigin(page, app.name, `AuthCenter ya no puede comprobar que esta dirección sea de ${app.organization}: 123.example.test.`);
  await expectInOrder(origin(page), ": 123.example.test.");
});

test("somebody declines and goes back to the application", async ({ page, request }) => {
  const person = await createPerson(request, token);
  await signInWithPassword(page, person, authorizeUrl(shop));

  await page.getByRole("button", { name: "No entrar" }).click();
  expect((await answerOf(page, shop)).get("error")).toBe("access_denied");

  // They may change their mind.
  await page.goto(authorizeUrl(shop));
  await expect(title(page, shop.name)).toBeVisible();
});

test("a full application explains it and offers the way back", async ({ page, playwright, request }) => {
  const full = await createExternalApplication(playwright, token, { name: LONG_NAME, organization: LONG_ORGANIZATION });
  const people = await Promise.all(Array.from({ length: full.maxPeople }, () => createPerson(request, token)));
  const person = await createPerson(request, token);
  for (const some of [people.slice(1, 13), people.slice(13)]) await Promise.all(some.map(one => enterExternalApplication(playwright, one, full)));

  // There is one place left when the page opens, and none when they accept.
  await signInWithPassword(page, person, authorizeUrl(full));
  await expect(title(page, full.name)).toBeVisible();
  await expect(entry(page)).toContainText(`${full.organization} recibirá:`);
  await expectAccessible(page);
  await enterExternalApplication(playwright, people[0], full);
  await page.getByRole("button", { name: "Aceptar y entrar" }).click();

  const explained = "Esta aplicación está en pruebas y ya llegó a su límite de personas. Díselo a quien te la compartió.";
  await expect(entry(page)).toContainText(explained);
  // The title takes the focus and says why with it, so a screen reader does too.
  await expect(title(page, full.name)).toBeFocused();
  await expect(title(page, full.name)).toHaveAccessibleDescription(`${TESTING} ${explained}`);
  await expect(origin(page)).toBeVisible();
  await expect(entry(page).getByRole("button")).toHaveText(["Volver a la aplicación"]);
  await expectAccessible(page);
  await page.getByRole("button", { name: "Volver a la aplicación" }).click();
  expect((await answerOf(page, full)).get("error")).toBe("access_denied");

  // From now on it is the first thing they are told.
  await page.goto(authorizeUrl(full));
  await expect(entry(page)).toContainText(explained);
  await expect(page.getByRole("button", { name: "Aceptar y entrar" })).toBeHidden();
});

test("somebody who has not confirmed their email is told what to do", async ({ page, request }) => {
  const lenient = await createApplication(request, token);
  const person = await registerUser(request, lenient.code);
  await signInWithPassword(page, person, `/login?application=${lenient.code}&return_url=/portal`);
  await expectPortal(page);

  await page.goto(authorizeUrl(shop));

  await expect(title(page, shop.name)).toBeVisible();
  await expect(title(page, shop.name)).toHaveAccessibleDescription(`${TESTING} Confirma tu correo para entrar: abre el enlace del mensaje que te enviamos.`);
  await expect(origin(page)).toBeVisible();
  await expect(entry(page).getByRole("button")).toHaveText(["Volver a la aplicación"]);
  await expectAccessible(page);
});

test("the application that wants no data says so", async ({ page, request }) => {
  const person = await createPerson(request, token);

  await signInWithPassword(page, person, authorizeUrl(shop).replace("openid+profile+email", "openid"));

  await expect(entry(page)).toContainText(`${shop.organization} no recibirá tu nombre ni tu correo.`);
  await expect(entry(page).getByRole("listitem")).toHaveCount(0);
  await expect(page.getByText(`Entras con tu cuenta ${person.email}.`)).toBeVisible();
  await expect(page.getByRole("button", { name: "Aceptar y entrar" })).toBeVisible();
  await expectAccessible(page);

  await page.goto(authorizeUrl(shop).replace("openid+profile+email", "openid+profile"));
  await expect(entry(page).getByRole("listitem")).toHaveText(["Tu nombre"]);
  await expect(page.getByText(`Entras con tu cuenta ${person.email}.`)).toBeVisible();
});

test("what one person accepts is not taken from another who signs in for the step-up", async ({ page, request }) => {
  const [first, second] = [await createPerson(request, token), await createPerson(request, token)];
  const withPasskey = () => `${authorizeUrl(shop)}&acr_values=urn%3Aauthcenter%3Aacr%3Aphr`;
  const answers = [];
  page.on("request", sent => { if (sent.url().endsWith("/oauth/authorize/complete")) answers.push(sent.postDataJSON()); });
  await addVirtualAuthenticator(page);

  // Without a passkey the step-up creates one, and the answer of the same person holds.
  await signInWithPassword(page, first, withPasskey());
  await page.getByRole("button", { name: "Aceptar y entrar" }).click();
  await page.getByRole("button", { name: "Crear passkey" }).click();
  await page.getByRole("button", { name: "Continuar con mi passkey" }).click();
  expect((await answerOf(page, shop)).get("code")).toBeTruthy();

  // Now they have one, so another request, from a session without it, asks for it on the sign-in form.
  await page.context().clearCookies();
  answers.length = 0;
  await signInWithPassword(page, first, `${withPasskey()}&prompt=consent`);
  await page.getByRole("button", { name: "Aceptar y entrar" }).click();
  await expect(statusOf(page)).toContainText("Esta aplicación exige una passkey.");
  await page.locator("#email").fill(second.email);
  await page.locator("#password").fill(second.password);
  await page.getByRole("button", { name: "Continuar", exact: true }).click();

  await expect(entry(page).getByRole("listitem")).toHaveText(["Tu nombre", `Tu correo, ${second.email}`]);
  // The page did not even send the answer of the first person for the second.
  expect(answers).toHaveLength(1);
  expect((await (await page.request.get("/oauth/consents")).json()).data).toEqual([]);
  await page.goto(`${authorizeUrl(shop)}&prompt=none`);
  expect((await answerOf(page, shop)).get("error")).toBe("consent_required");
});

test("what the person never answered is asked, not taken for accepted", async ({ page, request }) => {
  const person = await createPerson(request, token);
  // As if there had been nothing to ask when the page looked: the consent was withdrawn right after.
  await routeOnce(page, /\/oauth\/interactions\/[^/]+$/, async route => {
    const response = await route.fetch();
    const body = await response.json();
    await route.fulfill({ response, json: { ...body, data: { ...body.data, requiresConsent: false } } });
  });

  await signInWithPassword(page, person, authorizeUrl(shop));

  await expect(title(page, shop.name)).toBeVisible();
  await expect(page.getByRole("button", { name: "Aceptar y entrar" })).toBeEnabled();
});

test("somebody leaves from the portal and is asked again", async ({ page, playwright, request }) => {
  const app = await createExternalApplication(playwright, token, { name: LONG_NAME, organization: LONG_ORGANIZATION });
  const own = await createApplication(request, token);
  const client = await createClient(request, token, own.id, { autoConsent: false });
  const person = await createPerson(request, token);
  await required(request, "POST", `/api/users/${person.id}/applications/${own.id}`, { token });
  await signInWithPassword(page, person, authorizeUrl(client));
  await page.getByRole("button", { name: "Permitir" }).click();
  await answerOf(page, client);
  await page.goto(authorizeUrl(app));
  await page.getByRole("button", { name: "Aceptar y entrar" }).click();
  await answerOf(page, app);

  await page.goto("/portal#consents");
  const external = page.locator("#consents-list .item", { hasText: app.name });
  const internal = page.locator("#consents-list .item", { hasText: "Cliente E2E" });
  await expect(page.locator("#consents .muted").first()).toHaveText("Las aplicaciones a las que diste permiso para usar tu cuenta. Si se lo quitas, dejan de tener tu sesión y te lo volverán a pedir.");
  await expect(external.locator(".detail")).toContainText(`${app.organization} · Recibe tu nombre y tu correo · desde `);
  await expect(external.getByRole("button")).toHaveText(["Salir de la aplicación"]);
  // Which one it leaves, for whoever goes from button to button.
  await expect(external.getByRole("button")).toHaveAccessibleName(`Salir de la aplicación ${app.name}`);
  await expect(internal.locator(".detail")).toHaveText(/^Aplicación \w+ · email, openid, profile · desde /);
  await expect(internal.getByRole("button")).toHaveText(["Revocar"]);
  await expectAccessible(page);

  // They are told what it means, and may think better of it.
  const questions = [];
  page.once("dialog", dialog => { questions.push(dialog.message()); return dialog.dismiss(); });
  await external.getByRole("button", { name: "Salir de la aplicación" }).click();
  expect(questions).toEqual([`¿Salir de ${app.name}? ${app.organization} dejará de verte en su lista. Conserva los datos que ya recibió.`]);
  await expect(external).toBeVisible();
  await expect(statusOf(page)).toBeEmpty();

  page.once("dialog", dialog => dialog.accept());
  await external.getByRole("button", { name: "Salir de la aplicación" }).click();
  await expect(statusOf(page)).toHaveText(`Saliste de ${app.name}.`);
  await expect(external).toHaveCount(0);
  await expect(page.locator("#consents-title")).toBeFocused();
  await expect(page.locator("#applications-list")).not.toContainText(app.name);
  await expectAccessible(page);

  // An application of AuthCenter's own is revoked as always, without a question, and they stay in it.
  await internal.getByRole("button", { name: "Revocar" }).click();
  await expect(statusOf(page)).toHaveText("Consentimiento revocado.");
  await expect(page.locator("#consents-title")).toBeFocused();
  await expect(page.locator("#applications-list")).toContainText(own.code);

  // Their session goes on, and the application they left has to ask them again.
  await page.goto(authorizeUrl(app));
  await expect(title(page, app.name)).toBeVisible();
  await page.getByRole("button", { name: "Aceptar y entrar" }).click();
  expect((await answerOf(page, app)).get("code")).toBeTruthy();
});

test("the portal says what each application gets, and that one was already left in another tab", async ({ page, playwright, request }) => {
  const person = await createPerson(request, token);
  const apps = [];
  for (const [scope, gets] of [["openid", "No recibe tu nombre ni tu correo"], ["openid+profile", "Recibe tu nombre"], ["openid+email", "Recibe tu correo"]]) {
    const app = await createExternalApplication(playwright, token);
    const url = authorizeUrl(app).replace("openid+profile+email", scope);
    if (apps.length) await page.goto(url);
    else await signInWithPassword(page, person, url);
    await page.getByRole("button", { name: "Aceptar y entrar" }).click();
    await answerOf(page, app);
    apps.push({ ...app, gets });
  }
  const item = (tab, app) => tab.locator("#consents-list .item", { hasText: app.name });
  const leave = async (tab, app) => {
    tab.once("dialog", dialog => dialog.accept());
    await item(tab, app).getByRole("button", { name: "Salir de la aplicación" }).click();
  };

  await page.goto("/portal#consents");
  for (const app of apps) await expect(item(page, app).locator(".detail")).toContainText(`${app.organization} · ${app.gets} · desde `);
  const another = await page.context().newPage();
  await another.goto("/portal#consents");
  await leave(another, apps[0]);
  await expect(statusOf(another)).toHaveText(`Saliste de ${apps[0].name}.`);

  await leave(page, apps[0]);
  await expect(statusOf(page)).toHaveText("Esa aplicación ya no está en tu lista.");
  await expect(item(page, apps[0])).toHaveCount(0);
  await expect(item(page, apps[1])).toBeVisible();
  await expect(page.locator("#consents-title")).toBeFocused();
});

// --- An application that is off --------------------------------------------------------------------

const UNAVAILABLE = "Esta aplicación no está disponible ahora. Díselo a quien te la compartió.";

async function suspend(browser, { organization }) {
  const context = await browser.newContext();
  await changeInConsole(await openInConsole(await context.newPage(), organization), "Suspender", "Suspender", { reason: "Revisamos una denuncia." });
  await context.close();
}

/** The person is told, by nobody in particular, and there is nothing to do here nor in the application. */
async function expectUnavailable(page) {
  await expect(statusOf(page)).toHaveText(UNAVAILABLE);
  await expect(page.locator("[data-view]:visible")).toHaveCount(0);
  await expect(page.locator("main").getByRole("button")).toHaveCount(0);
  await expect(page.getByRole("link", { name: "Volver a iniciar sesión" })).toBeHidden();
  expect(new URL(page.url()).origin).toBe(baseURL);
}

test("somebody who goes to an application whose organization is suspended is told, signed in or not", async ({ page, browser, playwright, request }) => {
  const app = await createExternalApplication(playwright, token);
  const person = await createPerson(request, token);
  await enterExternalApplication(playwright, person, app);
  await suspend(browser, app);

  await page.goto(authorizeUrl(app));
  await expect(page).toHaveURL("/login?application_unavailable=1");
  await expectUnavailable(page);
  await expect(page.locator("body")).not.toContainText(app.name);
  await expect(page.locator("body")).not.toContainText(app.organization);
  await expectAccessible(page);

  await signInWithPassword(page, person, authorizeUrl(shop));
  await expect(title(page, shop.name)).toBeVisible();
  await page.goto(authorizeUrl(app));
  await expectUnavailable(page);
});

test("the pages left open when the application is turned off say so", async ({ page, browser, playwright, request }) => {
  const app = await createExternalApplication(playwright, token);
  const person = await createPerson(request, token);
  await page.clock.install();
  const accepting = page;
  await signInWithPassword(accepting, person, authorizeUrl(app));
  await expect(title(accepting, app.name)).toBeVisible();
  const declining = await page.context().newPage();
  await declining.goto(authorizeUrl(app));
  await expect(title(declining, app.name)).toBeVisible();
  const visitor = await browser.newContext();
  const [signingIn, signingUp] = [await visitor.newPage(), await visitor.newPage()];
  for (const tab of [signingIn, signingUp]) {
    await tab.goto(authorizeUrl(app));
    await expect(tab.getByText(TESTING)).toBeVisible();
  }
  await signingUp.getByRole("button", { name: "Crear cuenta" }).click();

  await suspend(browser, app);

  await accepting.getByRole("button", { name: "Aceptar y entrar" }).click();
  await expectUnavailable(accepting);
  await expectAccessible(accepting);
  await declining.getByRole("button", { name: "No entrar" }).click();
  await expectUnavailable(declining);
  // The request would have expired by now, but going back to try again would not help.
  await page.context().clock.fastForward("11:00");
  await expectUnavailable(accepting);

  await fillCredentials(signingIn, person);
  await expectUnavailable(signingIn);
  const password = newPassword();
  for (const [field, value] of [["name", "Eva Clienta"], ["email", newEmail()], ["password", password], ["confirm", password]]) await signingUp.locator(`#register-${field}`).fill(value);
  await signingUp.getByRole("button", { name: "Crear cuenta", exact: true }).click();
  await expectUnavailable(signingUp);
  await visitor.close();
});

test("an internal application that is turned off keeps its messages", async ({ page, browser, request }) => {
  const own = await createApplication(request, token);
  const client = await createClient(request, token, own.id, { autoConsent: false });
  const person = await createPerson(request, token);
  await required(request, "POST", `/api/users/${person.id}/applications/${own.id}`, { token });
  // Their session is of another application, so it goes on without this one.
  await signInWithPassword(page, person, authorizeUrl(shop));
  await expect(title(page, shop.name)).toBeVisible();
  await page.goto(authorizeUrl(client));
  await expect(page.getByRole("button", { name: "Permitir" })).toBeVisible();
  const signingIn = await (await browser.newContext()).newPage();
  await signingIn.goto(authorizeUrl(client));

  await required(request, "PATCH", `/api/applications/${own.id}/deactivate`, { token });

  await page.getByRole("button", { name: "Permitir" }).click();
  await expect(statusOf(page)).toHaveText("Esta solicitud de inicio de sesión expiró o se abrió en otro navegador. Vuelve a la aplicación e inténtalo de nuevo.");
  await fillCredentials(signingIn, person);
  await expect(statusOf(signingIn)).toHaveText("La aplicación no existe o no está activa.");
  await signingIn.context().close();
  expect((await page.goto(authorizeUrl(client))).status()).toBe(400);
});

// --- Signing out -----------------------------------------------------------------------------------

const ABOUT_THE_REST = "¿Quieres cerrar también tu sesión de AuthCenter? Saldrás de las demás aplicaciones en las que entraste con ella.";
const logoutPage = page => page.locator(".auth-content");
const isSignedIn = async page => (await call(page.request, "GET", "/ui-api/session")).ok;

/** Signs in, accepts and gives the application its ID token. */
async function enterWithIdToken(page, request, person, app) {
  const { url, verifier } = authorizationRequest(app);
  await signInWithPassword(page, person, url);
  await page.getByRole("button", { name: "Aceptar y entrar" }).click();
  return exchangeForIdToken(request, app, (await answerOf(page, app)).get("code"), verifier);
}

test("somebody signs out of the application and stays in AuthCenter", async ({ page, playwright, request }) => {
  const app = await createExternalApplication(playwright, token, { name: LONG_NAME, organization: LONG_ORGANIZATION });
  const idToken = await enterWithIdToken(page, request, await createPerson(request, token), app);

  await page.goto(logoutUrl(app, idToken));

  await expect(page.getByRole("heading", { name: `Saliste de ${app.name}`, exact: true })).toBeVisible();
  await expect(page).toHaveTitle(`Saliste de ${app.name} · AuthCenter`);
  await expect(page.locator("#logout-description")).toHaveText(ABOUT_THE_REST);
  await expect(logoutPage(page).getByRole("button")).toHaveText(["Cerrar también AuthCenter", "Seguir conectado"]);
  await expect(page.getByRole("link", { name: "Ir a tu cuenta" })).toBeHidden();
  await expect(statusOf(page)).toBeEmpty();
  await expectAccessible(page);
  await page.getByRole("button", { name: "Seguir conectado" }).click();
  await page.waitForURL(`${app.postLogoutRedirectUri}?state=bye`);

  // The way back asks for nothing.
  expect(await isSignedIn(page)).toBe(true);
  await page.goto(authorizeUrl(app));
  expect((await answerOf(page, app)).get("code")).toBeTruthy();
});

test("somebody signs out of the application and of AuthCenter, when a link could have sent them", async ({ page, request }) => {
  await signInWithPassword(page, await createPerson(request, token), authorizeUrl(shop));
  await page.getByRole("button", { name: "Aceptar y entrar" }).click();
  await answerOf(page, shop);

  await page.goto(logoutUrl(shop));
  const asked = page.url();
  const another = await page.context().newPage();
  await another.goto(asked);

  // They have not left it yet.
  await expect(page.getByRole("heading", { name: `Salir de ${shop.name}`, exact: true })).toBeVisible();
  await expect(page.locator("#logout-description")).toHaveText(ABOUT_THE_REST);
  await expectAccessible(page);
  await page.getByRole("button", { name: "Cerrar también AuthCenter" }).click();
  await page.waitForURL(`${shop.postLogoutRedirectUri}?state=bye`);
  expect(await isSignedIn(page)).toBe(false);

  // It was answered: neither the other tab nor coming back to the page answers again.
  await another.getByRole("button", { name: "Seguir conectado" }).click();
  await expect(statusOf(another)).toHaveText("Esta solicitud de cierre de sesión expiró o ya la respondiste.");
  await expect(another.getByRole("link", { name: "Ir a tu cuenta" })).toBeFocused();
  await page.goto(asked);
  await expect(statusOf(page)).toHaveText("Esta solicitud de cierre de sesión expiró o se abrió en otro navegador.");
  for (const tab of [another, page]) {
    // Nothing is asked any more.
    await expect(logoutPage(tab)).not.toContainText("¿");
    await expect(logoutPage(tab).getByRole("button")).toHaveCount(0);
    await expect(tab.getByRole("link", { name: "Ir a tu cuenta" })).toHaveAttribute("href", "/portal");
    await expectAccessible(tab);
  }
});

test("an answer that fails is said in Spanish and can be given again", async ({ page, request }) => {
  const idToken = await enterWithIdToken(page, request, await createPerson(request, token), shop);
  await page.goto(logoutUrl(shop, idToken));
  const answers = /\/oauth\/logout\/[^/]+\/(confirm|keep)$/;
  const fail = await routeUntilTold(page, answers, route => route.fulfill({ status: 500, json: { success: false, errorCode: "INTERNAL_ERROR", message: "An unexpected error occurred." } }));

  for (const name of ["Cerrar también AuthCenter", "Seguir conectado"]) {
    await page.getByRole("button", { name }).click();
    await expect(statusOf(page)).toHaveText("No pudimos completar la salida. Inténtalo de nuevo.");
    await expect(page.getByRole("button", { name })).toBeFocused();
  }
  fail();

  // What is known about the connection is said as everywhere else.
  const cut = await routeUntilTold(page, answers, route => route.abort());
  await page.getByRole("button", { name: "Seguir conectado" }).click();
  await expect(statusOf(page)).toHaveText("No pudimos conectar con el servidor. Revisa tu conexión e inténtalo de nuevo.");
  cut();
  await page.getByRole("button", { name: "Seguir conectado" }).click();
  await page.waitForURL(`${shop.postLogoutRedirectUri}?state=bye`);
});

test("without a session there is only the way back to the application", async ({ page, request }) => {
  const idToken = await enterWithIdToken(page, request, await createPerson(request, token), shop);
  await page.goto(logoutUrl(shop, idToken));
  await expect(page.locator("#logout-description")).toHaveText(ABOUT_THE_REST);
  await signOutInSecondTab(page);

  await page.reload();

  await expect(page.getByRole("heading", { name: `Saliste de ${shop.name}`, exact: true })).toBeVisible();
  await expect(page.locator("#logout-description")).toHaveText("No tienes una sesión activa en AuthCenter.");
  await expect(logoutPage(page).getByRole("button")).toHaveText(["Continuar"]);
  await expectAccessible(page);
  await page.getByRole("button", { name: "Continuar" }).click();
  await page.waitForURL(`${shop.postLogoutRedirectUri}?state=bye`);
});

// --- Where it goes, when AuthCenter does not answer for it ---

const UNKNOWN = "AuthCenter no ha comprobado de quién es ese sitio";

/** An application in testing somewhere else, whose pages only show what they receive. */
async function applicationElsewhere(page, playwright, host = `${randomBytes(4).toString("hex")}.example.test`) {
  const app = await createExternalApplication(playwright, token, { url: `https://${host}` });
  const received = [];
  await page.route(url => url.hostname === host, route => {
    received.push(route.request());
    return route.fulfill({ status: 200, contentType: "text/plain", body: "application" });
  });
  return { ...app, host, received };
}

/** A link that anybody can write: it asks for something that the application cannot have. */
const failingLink = (app, extra = {}) => `${authorizeUrl(app).replace(/scope=[^&]*/, "scope=admin")}&${new URLSearchParams(extra)}`;

test("without a session, whoever signs out of an application elsewhere reads where it goes", async ({ page, playwright }) => {
  const app = await applicationElsewhere(page, playwright);
  await page.goto(logoutUrl(app));

  await expect(page.getByRole("heading", { name: `Salir de ${app.name}`, exact: true })).toBeVisible();
  await expect(page.locator("#logout-destination")).toHaveText(`Después irás a ${app.host}. ${UNKNOWN}.`);
  expect(app.received).toHaveLength(0);
  await expectAccessible(page);
  await page.getByRole("button", { name: "Continuar" }).click();
  await page.waitForURL(`${app.postLogoutRedirectUri}?state=bye`);
});

test("at this computer nothing is said of where it goes", async ({ page, request }) => {
  await page.goto(logoutUrl(shop));
  await page.waitForURL(`${shop.postLogoutRedirectUri}?state=bye`);

  await signInWithPassword(page, await createPerson(request, token), authorizeUrl(shop));
  await expect(title(page, shop.name)).toBeVisible();
  await page.goto(logoutUrl(shop));
  await expect(page.locator("#logout-description")).toHaveText(ABOUT_THE_REST);
  await expect(page.locator("#logout-destination")).toBeHidden();
});

test("a link that ends in the site of an organization says it first, and then goes on", async ({ page, playwright }) => {
  const app = await applicationElsewhere(page, playwright);
  await page.goto(failingLink(app));

  await expect(page).toHaveTitle("Vas a salir de AuthCenter · AuthCenter");
  await expect(page.getByRole("heading", { name: "Vas a salir de AuthCenter", exact: true })).toBeVisible();
  await expect(page.locator("#continue-description"))
    .toHaveText(`No pudimos completar la entrada en ${app.name}. Si continúas, irás a ${app.host}. ${UNKNOWN}: no escribas ahí tu contraseña de AuthCenter.`);
  await expect(page.getByRole("link", { name: "Ir a tu cuenta" })).toHaveAttribute("href", "/portal");
  await expectAccessible(page);
  expect(app.received).toHaveLength(0);

  // Loading it again does not spend it; the keyboard is enough.
  await page.reload();
  const go = page.getByRole("link", { name: `Continuar a ${app.host}` });
  const asked = page.url();
  // A redirect goes to the network without passing by page.route: what it asks for is enough.
  const delivery = page.waitForRequest(request => new URL(request.url()).hostname === app.host);
  await go.focus();
  await page.keyboard.press("Enter");
  const answer = new URL((await delivery).url()).searchParams;
  expect(answer.get("error")).toBe("invalid_scope");
  expect(answer.get("state")).toMatch(/^[0-9a-f]{16}$/);

  // It was delivered: to come back does not offer it again.
  await page.goto("about:blank");
  await page.goto(asked);
  await expect(statusOf(page)).toHaveText("Este paso ya no está disponible. Vuelve a la aplicación e inténtalo otra vez.");
  await expect(page.getByRole("link", { name: /^Continuar/ })).toHaveCount(0);
  await expect(page.getByRole("link", { name: "Ir a tu cuenta" })).toBeVisible();
});

test("the answer that goes in a form is delivered too", async ({ page, playwright }) => {
  const app = await applicationElsewhere(page, playwright);
  await page.goto(failingLink(app, { response_mode: "form_post" }));
  await page.getByRole("link", { name: `Continuar a ${app.host}` }).click();
  await page.waitForURL(app.redirectUri);

  const delivered = app.received.find(request => request.method() === "POST");
  const fields = new URLSearchParams(delivered.postData());
  expect(fields.get("error")).toBe("invalid_scope");
  expect(fields.get("state")).toMatch(/^[0-9a-f]{16}$/);
});

test("the longest address and name fit on the smallest screen", async ({ page, playwright }) => {
  const app = await createExternalApplication(playwright, token, { name: LONG_NAME, url: `https://app.${LONG_DOMAIN}` });
  for (const [url, shown] of [[failingLink(app), "#continue-description"], [logoutUrl(app), "#logout-destination"]]) {
    await page.setViewportSize({ width: 320, height: 700 });
    await page.goto(url);
    await expect(page.locator(shown)).toContainText(`app.${LONG_DOMAIN}`);
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(320);
    await expectAccessible(page);
  }
});

test("an internal application keeps its sign-out page", async ({ page, request }) => {
  const own = await createApplication(request, token);
  const client = await createClient(request, token, own.id);
  const person = await registerUser(request, own.code);
  await signInWithPassword(page, person, authorizeUrl(client));
  await answerOf(page, client);

  await page.goto(logoutUrl(client));

  await expect(page.getByRole("heading", { name: "Cerrar sesión", exact: true })).toBeVisible();
  await expect(page.locator("#logout-description")).toHaveText(`¿Quieres cerrar la sesión de ${person.email} en AuthCenter? La solicitud viene de Cliente E2E.`);
  await expect(logoutPage(page).getByRole("button")).toHaveText(["Cerrar sesión", "Seguir conectado"]);
  await expect(page.locator("#logout-destination")).toBeHidden();
  await expectAccessible(page);
  await page.getByRole("button", { name: "Seguir conectado" }).click();
  await expectPortal(page);

  await page.goto(logoutUrl(client));
  await page.getByRole("button", { name: "Cerrar sesión" }).click();
  await page.waitForURL(url => url.pathname === "/login");
  expect(await isSignedIn(page)).toBe(false);
});

test("the console and an internal application keep their sign-in", async ({ page, request }) => {
  await page.goto("/login?application=AUTHCENTER");
  await expect(page.locator("#login-form")).toBeVisible();
  await expect(page.getByText(TESTING)).toBeHidden();
  await expect(page.locator("#page-subtitle")).toHaveText("Usa tu cuenta organizacional. Nunca compartiremos tus credenciales con la aplicación.");

  const own = await createApplication(request, token);
  const client = await createClient(request, token, own.id, { autoConsent: false });
  await signInWithPassword(page, await registerUser(request, own.code), authorizeUrl(client));
  await expect(page.getByRole("heading", { name: "Autorizar aplicación" })).toBeVisible();
  await expect(page.locator("#consent-description")).toHaveText(`Cliente E2E solicita acceso a Aplicación ${own.code}.`);
  await expect(page.getByText(TESTING)).toBeHidden();
  await expect(entry(page)).toBeHidden();
  await expect(statusOf(page)).toBeEmpty();
  await page.getByRole("button", { name: "Permitir" }).click();
  expect((await answerOf(page, client)).get("code")).toBeTruthy();
});

// --- What its organization changes, and what it may not -------------------------------------------------

test("whoever has the page open when passwords are turned off goes on with the emailed link", async ({ page, playwright, request }) => {
  const app = await createExternalApplication(playwright, token);
  const panel = await openPanel(playwright, app);
  try {
    const person = await createPerson(request, token);
    await page.goto(authorizeUrl(app));
    await expect(page.locator("#password")).toBeVisible();
    await changeAccess(panel, app, { entry: "Open", allowEmailLink: true });

    await fillCredentials(page, person);
    await expect(statusOf(page)).toHaveText("Esta aplicación ya no usa contraseñas. Pulsa «Continuar» y te enviaremos un enlace.");
    await expect(page.locator("#password")).toBeHidden();
    await expect(page.locator("#register-prompt")).toBeHidden();
    await expect(page.locator("#email")).toHaveValue(person.email);
    await expectAccessible(page);
    await page.getByRole("button", { name: "Continuar", exact: true }).click();
    await expect(statusOf(page)).toContainText("te enviamos un enlace");
    await page.goto(linkIn(await waitForMail(person.email, "Magic link")));
    await expect(title(page, app.name)).toBeVisible();
  } finally { await panel.dispose(); }
});

test("whoever has the address chooses the password of an account that a stranger made with it, and enters", async ({ page, playwright, request }) => {
  const app = await createExternalApplication(playwright, token);
  const elsewhere = await createApplication(request, token);
  const panel = await openPanel(playwright, app);
  try {
    await changeAccess(panel, app, { entry: "Open", allowEmailLink: true });
    const stranger = await registerUser(request, elsewhere.code, { fullName: "No Soy Ana" });
    const { url, verifier } = authorizationRequest(app);
    const askForTheLink = async tab => {
      await tab.locator("#email").fill(stranger.email);
      await tab.getByRole("button", { name: "Continuar", exact: true }).click();
      // The same for everybody.
      await expect(statusOf(tab)).toContainText("Si hay una cuenta con ese correo que puede entrar en esta aplicación, te enviamos un enlace. Ábrelo en este navegador para continuar aquí.");
    };
    await page.goto(url);
    await askForTheLink(page);

    const mail = await waitForMail(stranger.email, "Password reset");
    expect(mail.subject).toBe("Elige una contraseña para confirmar tu correo - AuthCenter");
    await page.setContent(mail.html);
    await expect(page.locator("body")).toContainText(`Pediste un enlace para entrar en ${app.name}.`);
    await expect(page.locator("body")).toContainText(`Después vuelve a ${app.name} y pide otra vez el enlace para entrar.`);
    await expect(page.locator("body")).not.toContainText(stranger.fullName);

    const tab = await page.context().newPage();
    await tab.route(address => address.pathname === "/callback", route => route.fulfill({ status: 200, contentType: "text/plain", body: "callback" }));
    await tab.goto(linkIn(mail));
    await expect(tab.getByRole("heading", { level: 1 })).toHaveText("Crea una contraseña nueva");
    const password = newPassword();
    await choosePassword(tab, password);
    await expect(statusOf(tab)).toHaveText(`Tu contraseña quedó guardada y tu correo, confirmado. Para entrar en ${app.name} no la necesitas: continúa y pide otra vez el enlace.`);
    await expectAccessible(tab);
    await tab.getByRole("link", { name: "Continuar", exact: true }).click();
    await expect(tab.locator("#brand-name")).toHaveText(app.name);
    await askForTheLink(tab);
    await tab.goto(linkIn(await waitForMail(stranger.email, "Magic link")));
    await expect(title(tab, app.name)).toBeVisible();
    await tab.locator("#entry-accept").click();
    const idToken = await exchangeForIdToken(request, app, (await answerOf(tab, app)).get("code"), verifier);
    const claims = JSON.parse(Buffer.from(idToken.split(".")[1], "base64url"));
    expect([claims.email, claims.email_verified]).toEqual([stranger.email, true]);

    const login = data => call(request, "POST", "/api/auth/login", { data: { email: stranger.email, applicationCode: elsewhere.code, ...data } });
    expect([(await login({ password: stranger.password })).ok, (await login({ password })).ok]).toEqual([false, true]);
  } finally { await panel.dispose(); }
});

test("whoever registers with an address that a stranger took first gets the account, and the stranger nothing", async ({ page, request }) => {
  const elsewhere = await createApplication(request, token);
  const stranger = await registerUser(request, elsewhere.code);
  const [password, chosen] = [newPassword(), newPassword()];
  await page.goto(authorizeUrl(shop));
  await page.getByRole("button", { name: "Crear cuenta" }).click();
  await page.getByLabel("Nombre completo").fill("Ana Prueba");
  await page.locator("#register-email").fill(stranger.email);
  await page.locator("#register-password").fill(password);
  await page.locator("#register-confirm").fill(password);
  await page.getByRole("button", { name: "Crear cuenta", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Revisa tu correo" })).toBeVisible();
  await page.getByRole("button", { name: "Reenviar el correo" }).click();
  await expect(statusOf(page)).toHaveText("Si tu correo aún no está confirmado, te enviamos otro mensaje para confirmarlo.");

  const mail = await waitForMail(stranger.email, "Password reset");
  expect(mail.html.replaceAll("&#xF1;", "ñ")).toContain(`Pediste desde ${shop.name} otro mensaje para confirmar tu correo.`);
  await page.goto(linkIn(mail));
  await choosePassword(page, chosen);
  await expect(statusOf(page)).toHaveText("Tu contraseña quedó guardada. Ya puedes iniciar sesión con ella.");
  await page.getByRole("link", { name: "Continuar e iniciar sesión" }).click();
  await fillCredentials(page, { email: stranger.email, password: chosen });
  await page.locator("#entry-accept").click();
  expect((await answerOf(page, shop)).get("code")).toBeTruthy();
  expect((await call(request, "POST", "/api/auth/login", { data: { email: stranger.email, password: stranger.password, applicationCode: elsewhere.code } })).ok).toBe(false);
});

test("whoever chooses the password in another browser is told to go back to the application", async ({ page, playwright, request }) => {
  const app = await createExternalApplication(playwright, token);
  const panel = await openPanel(playwright, app);
  try {
    await changeAccess(panel, app, { entry: "Open", allowEmailLink: true });
    const { email } = await registerUser(request, (await createApplication(request, token)).code);
    await page.goto(authorizeUrl(app));
    await expect(page.locator("#brand-name")).toHaveText(app.name);
    const applicationCode = await page.locator("#application").inputValue();
    await required(request, "POST", "/api/auth/magic-link/request", { data: { email, applicationCode } });

    await page.goto(linkIn(await waitForMail(email, "Password reset")));
    await choosePassword(page, newPassword());

    await expect(statusOf(page)).toHaveText(`Tu contraseña quedó guardada y tu correo, confirmado. Para entrar en ${app.name} no la necesitas: vuelve a abrirla y pide otra vez el enlace.`);
    // From here they would only get into AuthCenter.
    await expect(page.locator("#next")).toBeHidden();
    await expectAccessible(page);
  } finally { await panel.dispose(); }
});

const PIXEL = Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==", "base64");

for (const [what, answer] of [
  ["is not there", { status: 404, contentType: "text/html", body: "<h1>Not found</h1>" }],
  ["is not an image", { contentType: "image/png", body: "This is not an image." }],
  ["has no size", { contentType: "image/svg+xml", body: '<svg xmlns="http://www.w3.org/2000/svg" width="0" height="0"/>' }],
  // Whoever waits for it for minutes sees the shield meanwhile.
  ["never answers", null]
])
  test(`a logo that ${what} leaves the shield in its place on every page`, async ({ page, playwright, request }) => {
    const domain = `shop-${randomBytes(4).toString("hex")}.test`;
    const app = await createExternalApplication(playwright, token, { url: `https://${domain}` });
    const panel = await openPanel(playwright, app);
    try {
      await changeAppearance(panel, app, { logoUrl: `https://${domain}/logo.png` });
      await promote(playwright, app, domain);
      const person = await createPerson(request, token);
      const link = await invite(panel, app.panel.organizationId, { applicationId: app.id, email: person.email });
      let loads = false;
      await page.route(url => url.hostname === domain, route => {
        if (loads || answer) return route.fulfill(loads ? { contentType: "image/png", body: PIXEL } : answer);
      });

      const brand = page.locator(".brand");
      const shield = brand.locator(".brand-mark");
      const expectShield = async () => {
        await expect(brand).toContainText(app.name);
        await expect(shield).toBeVisible();
        await expect(brand.getByRole("img")).toHaveCount(0);
      };
      // The page is not loaded while its logo does not answer.
      const open = address => page.goto(address, { waitUntil: "domcontentloaded" });
      await open(authorizeUrl(app));
      await expectShield();
      const reset = `/reset-password?token=none&email=${encodeURIComponent(person.email)}&application=${await page.locator("#application").inputValue()}`;
      for (const address of [reset, link]) {
        await open(address);
        await expectShield();
      }
      await page.locator("#password").fill(person.password);
      await page.getByRole("button", { name: "Continuar", exact: true }).click();
      await page.getByRole("button", { name: "Aceptar", exact: true }).click();
      await expect(page.getByRole("heading", { level: 1 })).toHaveText(`Ya tienes acceso a ${app.name}`);
      await expectShield();
      await open("/portal#applications");
      const listed = page.locator("#applications-list .item", { hasText: app.name });
      await expect(listed.locator(".brand-mark")).toBeVisible();
      await expect(listed.locator("img")).toHaveCount(0);

      // One that loads is the one that is seen.
      loads = true;
      await page.reload();
      await expect(listed.locator("img")).toBeVisible();
      await expect(listed.locator(".brand-mark")).toHaveCount(0);
      await page.goto(reset);
      await expect(brand.getByRole("img", { name: `Logo de ${app.name}` })).toBeVisible();
      await expect(shield).toBeHidden();
    } finally { await panel.dispose(); }
  });

/** The site of an organization, with HTTPS and its own logo, which answers with a redirect. */
async function organizationSite(redirectOfTheLogo) {
  const directory = mkdtempSync(path.join(tmpdir(), "authcenter-site-"));
  const [key, cert] = ["key.pem", "certificate.pem"].map(file => path.join(directory, file));
  let options;
  try {
    execFileSync("openssl", ["req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", key, "-out", cert, "-days", "2", "-subj", "/CN=An organization"], { stdio: "ignore" });
    options = { key: readFileSync(key), cert: readFileSync(cert) };
  } finally { rmSync(directory, { recursive: true, force: true }); }
  const visits = [];
  const server = createServer(options, (request, response) => {
    const url = new URL(request.url, "https://site.invalid");
    visits.push({ path: url.pathname, code: url.searchParams.get("code"), error: url.searchParams.get("error") });
    if (url.pathname === "/logo.png") return response.writeHead(302, { Location: redirectOfTheLogo(), "Cache-Control": "no-store" }).end();
    return response.writeHead(200, { "Content-Type": "text/plain" }).end("site");
  });
  await new Promise(resolve => server.listen(0, "127.0.0.1", resolve));
  return { visits, port: server.address().port, close: () => new Promise(resolve => { server.close(resolve); server.closeAllConnections(); }) };
}

test("a logo that redirects to the sign-in tells its organization nothing of who opens the portal", async ({ browser, playwright, request }) => {
  let app;
  const site = await organizationSite(() => `${baseURL}${authorizeUrl(app)}&prompt=none`);
  // Browsers take whatever ends in .localhost to this computer.
  const domain = `shop-${randomBytes(4).toString("hex")}.localhost`;
  const context = await browser.newContext({ baseURL, ignoreHTTPSErrors: true });
  let panel;
  try {
    app = await createExternalApplication(playwright, token, { url: `https://${domain}:${site.port}` });
    panel = await openPanel(playwright, app);
    await changeAppearance(panel, app, { logoUrl: `https://${domain}:${site.port}/logo.png` });
    await promote(playwright, app, domain);
    const person = await createPerson(request, token);
    const page = await context.newPage();
    // Its logo is on the sign-in too, where nobody is signed in yet.
    await signInWithPassword(page, person, authorizeUrl(app));
    await page.locator("#entry-accept").click();
    expect((await answerOf(page, app)).get("code")).toBeTruthy();
    const lastEntry = async () => (await required(panel, "GET", `/api/organizations/${app.panel.organizationId}/applications/${app.id}/people`)).people[0].lastEntryAt;
    const [entered, before] = [await lastEntry(), site.visits.length];
    expect(entered).toBeTruthy();

    const asked = page.waitForResponse(response => new URL(response.url()).pathname === "/oauth/authorize");
    await page.goto("/portal");
    const answer = await asked;

    // It did come with the session, as an image.
    const headers = await answer.request().allHeaders();
    expect([headers["sec-fetch-dest"], Boolean(headers.cookie)]).toEqual(["image", true]);
    expect(answer.status()).toBe(400);
    expect(site.visits.slice(before).map(visit => visit.path)).toEqual(["/logo.png"]);
    expect(await lastEntry()).toBe(entered);
    // The same address still answers whoever goes to it.
    await page.goto(`${authorizeUrl(app)}&prompt=none`);
    expect((await answerOf(page, app)).get("code")).toBeTruthy();
  } finally {
    await panel?.dispose();
    await context.close();
    await site.close();
  }
});
