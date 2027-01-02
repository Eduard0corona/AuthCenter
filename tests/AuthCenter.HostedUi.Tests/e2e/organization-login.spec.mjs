import { expect, test } from "@playwright/test";
import { createEmployee, createEmployer, requireProvider, visitProvider } from "./provider.mjs";
import {
  adminToken, authorizeUrl, baseURL, changeAccess, choosePassword, createApplication, createPerson, expectAccessible, expectPortal, fillCredentials, invite, linkIn, LONG_ORGANIZATION, newEmail, newPassword,
  openPanel, required, routeOnce, signInWithPassword, statusOf, waitForMail
} from "./support.mjs";

// The people of an organization that has its own identity provider: how the hosted login takes them to it,
// what it says when that does not work, and what it says of their own account, which the provider does not open.

const REQUIRED = "Tu empresa pide entrar con su propio acceso.";
const NOT_ALLOWED = "La cuenta que elegiste no es de tu empresa. Prueba con la del trabajo.";
const SECOND_FACTOR = "Esta aplicación pide un segundo factor y el acceso de tu empresa no lo incluye. Avisa a quien lo administra.";
const OWN_ACCOUNT = "El acceso de tu empresa no abre tu cuenta de AuthCenter: entra con tu contraseña o una passkey. Si no tienes contraseña, créala con «¿Olvidaste tu contraseña?».";

const UNREACHABLE = "El proveedor de identidad de tu organización no está disponible en este momento.";

let token;
let acme;
let own;

test.beforeAll(async ({ playwright }) => {
  const request = await playwright.request.newContext({ baseURL });
  token = await adminToken(request);
  own = await createApplication(request, token);
  await request.dispose();
  acme = await createEmployer(playwright, token, { organization: LONG_ORGANIZATION });
});

test.beforeEach(async ({ page }) => {
  await page.route(url => url.pathname === "/callback", route => route.fulfill({ status: 200, contentType: "text/plain", body: "callback" }));
});

const providerButton = (page, { organization } = acme) => page.getByRole("button", { name: `Entrar con el acceso de ${organization}`, exact: true });
const requiredTitle = page => page.getByRole("heading", { name: REQUIRED, exact: true });
const button = (page, name) => page.getByRole("button", { name, exact: true });

/** Instead of the sign-in form: that the organization takes no other way in, and that way. */
async function expectProviderRequired(page, text = "", employer = acme) {
  await expect(requiredTitle(page)).toBeFocused();
  await expect(providerButton(page, employer)).toBeVisible();
  await expect(page.locator("#login-form")).toBeHidden();
  await expect(statusOf(page)).toHaveText(text);
}

async function accept(page) {
  await button(page, "Aceptar y entrar").click();
  await page.waitForURL(url => url.pathname === "/callback");
  expect(new URL(page.url()).searchParams.get("code")).toBeTruthy();
}

/** Signed in as always, which is good for their account: the portal opens. */
async function employeeInPortal(page, request, employer = acme) {
  const person = await createEmployee(request, token, employer);
  await required(request, "POST", `/api/users/${person.id}/applications/${own.id}`, { token });
  await signInWithPassword(page, person, `/login?application=${own.code}&return_url=/portal`);
  await expectPortal(page);
  return person;
}

/** As the server answers when it cannot take anybody to the provider, until `isBack`. Counts the times that it was asked. */
async function breakProvider(page) {
  const asked = { times: 0, isBack: false };
  await page.route("**/ui-api/session/federation/start", route => {
    asked.times++;
    if (asked.isBack) return route.fallback();
    return route.fulfill({ status: 400, json: { success: false, errorCode: "OIDC_DISCOVERY_FAILED", message: "In English." } });
  });
  return asked;
}

/** With a session that the provider opened. */
async function employeeByProvider(page, request, employer = acme) {
  const person = await createEmployee(request, token, employer);
  const provider = await visitProvider(page, employer, person.email);
  await page.goto(authorizeUrl(employer));
  await page.locator("#email").fill(person.email);
  await button(page, "Continuar").click();
  await accept(page);
  return { person, provider };
}

test("the address of the organization goes to its provider, and comes back to the application", async ({ page, request }) => {
  const { provider } = await employeeByProvider(page, request);
  expect(provider.visits).toBe(1);

  // That session goes on opening the application.
  await page.goto(authorizeUrl(acme));
  await page.waitForURL(url => url.pathname === "/callback");
  expect(provider.visits).toBe(1);
});

test("whoever signed in another way is sent to the provider with the keyboard, and never round in circles", async ({ page, request }) => {
  const person = await employeeInPortal(page, request);
  const provider = await visitProvider(page, acme, newEmail("personal"));

  await page.goto(authorizeUrl(acme));
  await expectProviderRequired(page);
  await expectAccessible(page);
  expect(provider.visits).toBe(0);

  // With another account of theirs: it says so, and waits for them.
  await requiredTitle(page).focus();
  await page.keyboard.press("Tab");
  await expect(providerButton(page)).toBeFocused();
  await page.keyboard.press("Enter");
  await expectProviderRequired(page, NOT_ALLOWED);
  await expectAccessible(page);
  await page.setViewportSize({ width: 320, height: 640 });
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(320);
  expect(provider.visits).toBe(1);

  provider.says = person.email;
  await providerButton(page).click();
  await accept(page);
});

test("the provider that cannot be reached leaves the same way in", async ({ page, request }) => {
  await employeeInPortal(page, request);
  await breakProvider(page);

  await page.goto(authorizeUrl(acme));
  await providerButton(page).click();
  await expectProviderRequired(page, UNREACHABLE);

  // Nor does the form say something else over it.
  await button(page, "Usar otra cuenta").click();
  await page.locator("#email").fill(`otra@${acme.domain}`);
  await button(page, "Continuar").click();
  await expectProviderRequired(page, UNREACHABLE);
});

test("whoever has to use a passkey too is not told to use a button that is not there", async ({ page, request }) => {
  await employeeInPortal(page, request);
  await page.goto(authorizeUrl(acme));
  await expectProviderRequired(page);
  await page.route("**/ui-api/session/federation/complete", route => route.fulfill({ status: 401, json: { success: false, errorCode: "PASSKEY_REQUIRED", message: "In English." } }));

  await page.goto(`${page.url()}&federation_result=answer`);

  await expectProviderRequired(page, "Esta aplicación exige una passkey y el acceso de tu empresa no la incluye. Avisa a quien lo administra.");
});

test("a provider that cannot be reached is said before anything else, and the same address goes on another way", async ({ page, playwright, request }) => {
  const employer = await createEmployer(playwright, token, { required: false });
  const person = await createEmployee(request, token, employer);
  const asked = await breakProvider(page);
  const sent = [];
  page.on("request", made => { if (/\/(session\/login|magic-link\/request)$/.test(made.url())) sent.push(made.url()); });
  const submit = () => button(page, "Continuar").click();
  const [orPassword, orLink] = [`${UNREACHABLE} Mientras tanto, puedes probar con tu contraseña.`, `${UNREACHABLE} Mientras tanto, puedes pedir un enlace de acceso a tu correo.`];

  // The application asks for the provider itself.
  await page.goto(`${authorizeUrl(employer)}&domain_hint=${employer.domain}`);
  await expect(statusOf(page)).toHaveText(orPassword);
  for (const [times, email] of [[2, `otra@${employer.domain}`], [3, person.email]]) {
    await page.locator("#email").fill(email);
    await submit();
    await expect.poll(() => asked.times).toBe(times);
    await expect(statusOf(page)).toHaveText(orPassword);
    await expect(page.locator("#email")).toHaveValue(email);
    await expect(page.locator("#password")).toBeFocused();
  }
  expect(sent).toEqual([]);
  await fillCredentials(page, person);
  await expect(button(page, "Aceptar y entrar")).toBeVisible();
  expect([asked.times, sent.length]).toEqual([3, 1]);

  const panel = await openPanel(playwright, employer);
  await changeAccess(panel, employer, { entry: "Open", allowEmailLink: true });
  await panel.dispose();
  await page.context().clearCookies();
  await page.goto(authorizeUrl(employer));
  await page.locator("#email").fill(person.email);
  await submit();
  await expect(statusOf(page)).toHaveText(orLink);
  await expectAccessible(page);
  expect([asked.times, sent.length]).toEqual([4, 1]);
  await submit();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");
  expect([asked.times, sent.length]).toEqual([4, 2]);
});

test("where the provider is the only way in, each time tries it again until it is back", async ({ page, playwright, request }) => {
  // Of AuthCenter's own, since those of organizations always have a password or a link. Its provider is simulated.
  const app = await createApplication(request, token, { password: false });
  const answering = (url, data) => page.route(url, route => route.fulfill({ json: { success: true, data } }));
  await answering("**/ui-api/session/login-options*", { applicationName: "Sólo con proveedor", allowPasswordLogin: false, allowMagicLink: false, federationAvailable: true });
  await answering("**/ui-api/session/federation/discover", { federated: true, provider: { id: app.id, name: "Contoso", protocol: "Oidc" } });
  await answering("**/ui-api/session/federation/start", { redirectUrl: "/callback" });
  const asked = await breakProvider(page);
  const submitUntilBack = async (page, asked) => {
    for (const times of [1, 2]) {
      await button(page, "Continuar").click();
      await expect.poll(() => asked.times).toBe(times);
      await expect(statusOf(page)).toHaveText(UNREACHABLE);
    }
    asked.isBack = true;
    await button(page, "Continuar").click();
  };
  await page.goto(`/login?application=${app.code}`);
  await page.locator("#email").fill("ana@contoso.test");
  await submitUntilBack(page, asked);
  await page.waitForURL(url => url.pathname === "/callback");

  // Neither does an account without a password have another way, in an application without links.
  const invited = await page.context().newPage();
  const person = await createEmployee(request, token, acme);
  const link = await inviteTo(playwright, person.email);
  await invited.route("**/ui-api/session/invitation/describe", async route => {
    const response = await route.fetch();
    const body = await response.json();
    await route.fulfill({ response, json: { ...body, data: { ...body.data, hasPassword: false } } });
  });
  await visitProvider(invited, acme, person.email);
  const again = await breakProvider(invited);
  await invited.goto(link);
  await expect(invited.locator("#password")).toBeHidden();
  await submitUntilBack(invited, again);
  await expect(button(invited, "Aceptar")).toBeVisible();
});

test("somebody else signs in with their own account instead", async ({ page, request }) => {
  await employeeInPortal(page, request);
  const supplier = await createPerson(request, token);
  await page.goto(authorizeUrl(acme));

  await button(page, "Usar otra cuenta").click();

  await expect(page.locator("#email")).toBeFocused();
  await expect(page.locator("#email")).toHaveValue("");
  await expect(statusOf(page)).toBeEmpty();
  await expect(button(page, "Usar una passkey")).toBeVisible();
  await fillCredentials(page, supplier);
  await accept(page);
});

test("the organization that begins to require it in the meantime is obeyed when they accept", async ({ page, playwright, request }) => {
  const employer = await createEmployer(playwright, token, { required: false, organization: "מאפיית השיבולת" });
  const person = await employeeInPortal(page, request, employer);
  await page.goto(authorizeUrl(employer));
  await expect(button(page, "Aceptar y entrar")).toBeVisible();

  await requireProvider(playwright, employer);
  await button(page, "Aceptar y entrar").click();

  await expectProviderRequired(page, "", employer);
  await visitProvider(page, employer, person.email);
  await providerButton(page, employer).click();
  await accept(page);
});

test("whoever creates an account with the address of the organization is sent to its provider", async ({ page }) => {
  const email = `eva-${Date.now()}@${acme.domain}`;
  const provider = await visitProvider(page, acme, email);
  await page.goto(authorizeUrl(acme));
  await button(page, "Crear cuenta").click();
  await page.getByLabel("Nombre completo").fill("Eva Empleada");
  await page.locator("#register-email").fill(email);
  const password = newPassword();
  await page.locator("#register-password").fill(password);
  await page.locator("#register-confirm").fill(password);
  await page.locator("#register-form").getByRole("button", { name: "Crear cuenta" }).click();

  await expectProviderRequired(page);
  await expect(page.locator("#register-password")).toHaveValue("");
  await expectAccessible(page);
  await providerButton(page).click();

  await expect(page.locator("#entry-data li")).toHaveText(["Tu nombre", `Tu correo, ${email}`]);
  expect(provider.visits).toBe(1);
});

test("each thing that the provider of an organization may lack is explained", async ({ page }) => {
  const explained = {
    ORGANIZATION_PROVIDER_REQUIRED: REQUIRED,
    ORGANIZATION_EMAIL_NOT_ALLOWED: NOT_ALLOWED,
    ORGANIZATION_EMAIL_MISSING: "El acceso de tu empresa no nos dio tu correo. Avisa a quien lo administra.",
    ORGANIZATION_GOOGLE_ACCOUNT_REQUIRED: "Entra con la cuenta de Google de tu empresa, no con una personal.",
    ORGANIZATION_SECOND_FACTOR_REQUIRED: SECOND_FACTOR,
    JIT_PROVISIONING_FAILED: "No pudimos crear tu cuenta con los datos que envió tu empresa. Avisa a quien administra su acceso."
  };
  let errorCode;
  await page.route("**/ui-api/session/federation/complete", route => route.fulfill({ status: 401, json: { success: false, errorCode, message: "In English." } }));
  for (const [code, text] of Object.entries(explained)) {
    errorCode = code;
    await page.goto(`/login?application=${own.code}&federation_result=answer`);
    await expect(statusOf(page), code).toHaveText(text);
    await expect(page.locator("#login-form")).toBeVisible();
  }
});

test("an application that begins to ask for a second factor says that the provider does not include it", async ({ page, playwright, request }) => {
  const employer = await createEmployer(playwright, token, { required: false });
  await employeeByProvider(page, request, employer);
  const panel = await openPanel(playwright, employer);
  await changeAccess(panel, employer, { entry: "Open", allowPassword: true, requireMfa: true });
  await panel.dispose();

  await page.goto(authorizeUrl(employer));

  await expect(statusOf(page)).toHaveText(SECOND_FACTOR);
  // Here another way is good, so it is offered.
  await expect(page.locator("#login-form")).toBeVisible();
  await expectAccessible(page);
});

// --- Their own account ----------------------------------------------------------------------------

test("the session of the provider does not open the portal, which asks once for a sign-in of their own", async ({ page, request }) => {
  const { person, provider } = await employeeByProvider(page, request);
  const visited = [];
  page.on("framenavigated", frame => { if (frame === page.mainFrame()) visited.push(new URL(frame.url()).pathname); });
  const discovered = [];
  page.on("request", sent => { if (sent.url().endsWith("/federation/discover")) discovered.push(sent.url()); });

  await page.goto("/portal#security");

  await expect(statusOf(page)).toHaveText(OWN_ACCOUNT);
  await expect(page.locator("#email")).toHaveValue(person.email);
  const address = new URL(page.url());
  expect([address.pathname, address.searchParams.get("return_url")]).toEqual(["/login", "/portal#security"]);
  await expect(page.locator("#federation-hint")).toBeHidden();
  // They have an account already, and the address of the organization would end in its provider.
  await expect(button(page, "Crear cuenta")).toBeHidden();
  await expect(button(page, "Usar una passkey")).toBeVisible();
  await expectAccessible(page);
  await page.waitForLoadState("networkidle");
  expect(visited).toEqual(["/portal", "/login"]);

  await fillCredentials(page, person);
  await expectPortal(page);
  expect([discovered, provider.visits]).toEqual([[], 1]);
  // Which is no longer good for the application.
  await page.goto(authorizeUrl(acme));
  await expectProviderRequired(page);
});

test("whoever never had a password gets one on the way to the portal", async ({ page }) => {
  const email = `nueva-${Date.now()}@${acme.domain}`;
  await visitProvider(page, acme, email);
  await page.goto(authorizeUrl(acme));
  await page.locator("#email").fill(email);
  await button(page, "Continuar").click();
  await accept(page);

  await page.goto("/portal");
  // By then the page it went to listens to its buttons.
  await expect(statusOf(page)).toHaveText(OWN_ACCOUNT);
  await button(page, "¿Olvidaste tu contraseña?").click();
  await button(page, "Enviar enlace").click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");
  await page.goto(linkIn(await waitForMail(email, "Password reset")));
  const password = newPassword();
  await choosePassword(page, password);
  await page.getByRole("link", { name: "Continuar e iniciar sesión" }).click();
  await fillCredentials(page, { email, password });

  await expectPortal(page);
});

// --- Invitations ----------------------------------------------------------------------------------

const heading = page => page.getByRole("heading", { level: 1 });
const step = page => page.locator("#invitation-view");

async function expectProviderForInvitation(page, text = "") {
  await expect(step(page)).toContainText(REQUIRED);
  await expect(heading(page)).toHaveText(`${acme.organization} te invita a ${acme.name}`);
  await expect(heading(page)).toBeFocused();
  await expect(providerButton(page)).toBeVisible();
  await expect(statusOf(page)).toHaveText(text);
}

async function inviteTo(playwright, email, applicationId = acme.id) {
  const panel = await openPanel(playwright, acme);
  try { return await invite(panel, acme.panel.organizationId, { applicationId, email, password: acme.panel.password }); }
  finally { await panel.dispose(); }
}

test("whoever accepts an invitation with their own account goes to the provider, and comes back to accept it", async ({ page, playwright, request }) => {
  const person = await employeeInPortal(page, request);
  const provider = await visitProvider(page, acme, newEmail("personal"));
  await page.goto(await inviteTo(playwright, person.email));
  await button(page, "Aceptar").click();

  await expectProviderForInvitation(page);
  await expectAccessible(page);
  await providerButton(page).click();
  await expectProviderForInvitation(page, NOT_ALLOWED);
  // It is not a trap.
  await button(page, "Volver").click();
  await button(page, "Aceptar").click();
  await expectProviderForInvitation(page);

  // As for somebody with a second factor of their own. Meanwhile nothing can be accepted with the session from before.
  let isOffered;
  await routeOnce(page, "**/ui-api/session/federation/complete", async route => {
    isOffered = await button(page, "Aceptar").isVisible();
    await route.fulfill({ json: { success: true, data: { requiresMfa: true, mfaPendingToken: "pending", mfaMethod: "totp", expiresIn: 300 } } });
  });
  await providerButton(page).click();
  await expect(page.getByRole("heading", { name: "Verificación en dos pasos" })).toBeVisible();
  expect(isOffered).toBe(false);
  await page.locator("#mfa-form").getByRole("button", { name: "Cancelar" }).click();
  await button(page, "Aceptar").click();

  provider.says = person.email;
  await providerButton(page).click();
  await button(page, "Aceptar").click();
  await expect(heading(page)).toHaveText(`Ya tienes acceso a ${acme.name}`);
});

test("whoever registers through an invitation goes to the provider, and comes back to accept it", async ({ page, playwright }) => {
  const email = `invitada-${Date.now()}@${acme.domain}`;
  const provider = await visitProvider(page, acme, newEmail("personal"));
  await page.goto(await inviteTo(playwright, email));
  const register = async () => {
    const password = newPassword();
    await page.getByLabel("Nombre completo").fill("Eva Invitada");
    await page.locator("#register-password").fill(password);
    await page.locator("#register-confirm").fill(password);
    await button(page, "Crear cuenta y continuar").click();
  };
  await register();

  await expectProviderForInvitation(page);
  await providerButton(page).click();
  await expect(statusOf(page)).toHaveText(NOT_ALLOWED);
  await register();
  await expectProviderForInvitation(page);
  provider.says = email;
  await providerButton(page).click();
  await button(page, "Aceptar").click();
  await expect(heading(page)).toHaveText(`Ya tienes acceso a ${acme.name}`);
});

test("the provider that went away in the meantime is said, and the invitation goes on", async ({ page, playwright, request }) => {
  const person = await employeeInPortal(page, request);
  await page.goto(await inviteTo(playwright, person.email));
  await button(page, "Aceptar").click();
  await routeOnce(page, "**/ui-api/session/federation/discover", route => route.fulfill({ json: { success: true, data: { federated: false, provider: null } } }));

  await providerButton(page).click();

  await expectProviderForInvitation(page, "El proveedor de identidad de tu organización no está disponible para esta aplicación.");
});

test("an invitation to the team asks whoever came with the provider for their own sign-in", async ({ page, playwright, request }) => {
  const { person } = await employeeByProvider(page, request);

  await page.goto(await inviteTo(playwright, person.email, null));

  await expect(page.locator("#page-subtitle")).toContainText(`Inicia sesión con ${person.email} para verla.`);
  await expect(page.locator("#password")).toBeVisible();
});
