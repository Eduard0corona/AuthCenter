import { randomBytes } from "node:crypto";
import AxeBuilder from "@axe-core/playwright";
import { expect, test } from "@playwright/test";
import {
  adminToken, baseURL, call, createApplication, linkIn, newEmail, newPassword, registerUser, signInWithPassword, statusOf, waitForMail
} from "./support.mjs";
import { totp } from "./totp.mjs";

// The organizations panel (/empresas) and its section of the console, against the real API: people
// create an organization on their own, and AuthCenter's administrator suspends and staffs it.

const PANEL = "AUTHCENTER_ORGANIZATIONS";
const admin = { email: process.env.HOSTED_UI_ADMIN_EMAIL, password: process.env.HOSTED_UI_ADMIN_PASSWORD };
let otherApp;

test.beforeAll(async ({ playwright }) => {
  const request = await playwright.request.newContext({ baseURL });
  otherApp = await createApplication(request, await adminToken(request), { confirmEmail: true });
  await request.dispose();
});

// The browser is shared by every test: the ones they open besides their own page are closed after each.
const extraContexts = [];

async function newBrowserPage(browser) {
  const context = await browser.newContext();
  extraContexts.push(context);
  return await context.newPage();
}

test.afterEach(async () => {
  await Promise.all(extraContexts.splice(0).map(context => context.close()));
});

const newName = () => `Peñafiel ${randomBytes(4).toString("hex")} S.A. de C.V.`;

async function expectAccessible(page) {
  const { violations } = await new AxeBuilder({ page }).analyze();
  expect(violations.map(violation => `${violation.id}: ${violation.nodes.map(node => node.target.join(" ")).join(", ")}`)).toEqual([]);
}

/** A person with an account of the application and a confirmed email, who never opened the panel. */
async function registerConfirmed(page, applicationCode, fullName) {
  const person = await registerUser(page.request, applicationCode, { email: newEmail("company"), fullName });
  await page.goto(linkIn(await waitForMail(person.email, "Email confirmation")));
  await page.getByRole("button", { name: "Confirmar correo" }).click();
  await expect(statusOf(page)).toContainText("Tu correo quedó confirmado");
  return person;
}

async function openPanelSignIn(page) {
  await page.goto("/empresas/");
  await expect(page).toHaveURL(url => url.pathname === "/login" && url.searchParams.get("application") === PANEL);
}

async function fillCredentials(page, { email, password }) {
  await page.locator("#email").fill(email);
  await page.locator("#password").fill(password);
  await page.getByRole("button", { name: "Continuar", exact: true }).click();
}

/** What an account of another application is asked the first time it signs in to the panel. */
async function acceptToJoin(page, { email }) {
  await expect(page.getByRole("heading", { name: "Es tu primera vez aquí" })).toBeVisible();
  await expect(page.locator("#join-description")).toContainText(email);
  await expectAccessible(page);
  await page.getByRole("button", { name: "Continuar", exact: true }).click();
}

/** The second factor that the panel requires, for whoever has none yet. */
async function enrollSecondFactor(page) {
  await expect(page.getByRole("heading", { name: "Activa la verificación en dos pasos" })).toBeVisible();
  await page.getByText("¿No puedes escanearlo? Escribe la clave").click();
  await page.locator("#totp-code").fill(await totp(await page.locator("#totp-secret").textContent()));
  await page.getByRole("button", { name: "Activar y continuar" }).click();
  await page.getByLabel("Guardé mis códigos en un lugar seguro").check();
  await page.getByRole("button", { name: "Continuar", exact: true }).click();
  await expect(page).toHaveURL(url => url.pathname.startsWith("/empresas/"));
}

async function createOrganization(page, name) {
  await page.getByLabel("Nombre de la empresa").fill(name);
  await page.getByRole("checkbox", { name: /Acepto los términos del servicio/ }).check();
  await page.getByRole("button", { name: "Crear empresa" }).click();
  await expect(page.getByRole("heading", { level: 1, name })).toBeVisible();
}

/** Somebody signed in to the panel with an organization of their own. */
async function openOwnOrganization(page, fullName = "Ana Fundadora") {
  const owner = await registerConfirmed(page, PANEL, fullName);
  await openPanelSignIn(page);
  await fillCredentials(page, owner);
  await enrollSecondFactor(page);
  const name = newName();
  await createOrganization(page, name);
  return { ...owner, organization: name };
}

/** The page of the organization in the console, found by its name, in a browser of its own. */
async function openInConsole(browser, name) {
  const page = await newBrowserPage(browser);
  await signInWithPassword(page, admin, "/login?application=AUTHCENTER&return_url=%2Fadmin-v2%2Forganizations");
  await page.getByLabel("Buscar").fill(name);
  await page.getByRole("link", { name: `Abrir ${name}` }).click();
  await expect(page.getByRole("heading", { level: 1, name })).toBeVisible();
  return page;
}

async function changeInConsole(page, action, confirm, { email, reason }) {
  await page.getByRole("button", { name: action, exact: true }).click();
  const dialog = page.getByRole("dialog");
  if (email) await dialog.getByLabel("Correo de la persona").fill(email);
  await dialog.getByLabel("Motivo").fill(reason);
  await dialog.getByLabel("Tu contraseña actual").fill(admin.password);
  await dialog.getByRole("button", { name: confirm, exact: true }).click();
  await expect(dialog).toBeHidden();
}

async function confirmInPanel(page, confirm, { password }) {
  const dialog = page.getByRole("dialog");
  await dialog.getByLabel("Tu contraseña actual").fill(password);
  await dialog.getByRole("button", { name: confirm, exact: true }).click();
  await expect(dialog).toBeHidden();
}

const memberRow = (page, fullName) => page.getByRole("list", { name: "Personas del equipo" }).getByRole("listitem").filter({ hasText: fullName });
const detail = (page, term) => page.getByRole("region", { name: "Datos de la empresa" }).locator("div").filter({ has: page.getByText(term, { exact: true }) });

test("somebody without an account signs up from the panel, sets up a second factor and creates an organization", async ({ page }) => {
  const email = newEmail("founder");
  const password = newPassword();
  await openPanelSignIn(page);
  await page.getByRole("button", { name: "Crear cuenta" }).click();
  await page.getByLabel("Nombre completo").fill("Ana Fundadora");
  await page.locator("#register-email").fill(email);
  await page.locator("#register-password").fill(password);
  await page.locator("#register-confirm").fill(password);
  await page.getByRole("button", { name: "Crear cuenta", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Revisa tu correo" })).toBeVisible();

  await page.goto(linkIn(await waitForMail(email, "Email confirmation")));
  await page.getByRole("button", { name: "Confirmar correo" }).click();
  await page.getByRole("link", { name: "Continuar e iniciar sesión" }).click();
  await fillCredentials(page, { email, password });
  await enrollSecondFactor(page);

  await expect(page.getByRole("heading", { level: 1, name: "Crea tu empresa" })).toBeVisible();
  await expect(page.getByRole("link", { name: /términos del servicio/ })).toHaveAttribute("href", "https://terms.e2e.test/service");
  await expect(page.getByRole("link", { name: /tratamiento de datos/ })).toHaveAttribute("href", "https://terms.e2e.test/data-processing");
  await page.getByLabel("Nombre de la empresa").fill("acme.com");
  await page.getByRole("checkbox", { name: /Acepto los términos del servicio/ }).check();
  await page.getByRole("button", { name: "Crear empresa" }).click();
  await expect(page.locator(".field-error")).toContainText("sin enlaces ni la palabra AuthCenter");

  // A double click still creates a single organization.
  const name = newName();
  await page.getByLabel("Nombre de la empresa").fill(name);
  await page.getByRole("button", { name: "Crear empresa" }).dblclick();
  await expect(page.getByRole("heading", { level: 1, name })).toBeVisible();
  await expect(detail(page, "Estado")).toContainText("Activa");
  await expect(detail(page, "Tu papel")).toContainText("Administrador");
  await expectAccessible(page);

  await page.getByRole("link", { name: "Equipo" }).click();
  await expect(memberRow(page, "Ana Fundadora")).toContainText(email);
  await page.getByRole("link", { name: "Cambiar de empresa" }).click();
  await expect(page.getByRole("list", { name: "Tus empresas" }).getByRole("listitem")).toHaveText([new RegExp(name.replaceAll(".", "\\."))]);
});

test("an account of another application joins the panel after accepting, and is not asked again", async ({ page }) => {
  const person = await registerConfirmed(page, otherApp.code, "Luis Existente");
  await openPanelSignIn(page);
  await fillCredentials(page, person);

  await acceptToJoin(page, person);
  await enrollSecondFactor(page);
  await expect(page.getByRole("heading", { level: 1, name: "Crea tu empresa" })).toBeVisible();
  await expect(page.getByText(person.email)).toBeVisible();

  await page.getByRole("button", { name: "Cerrar sesión" }).click();
  await expect(page).toHaveURL(url => url.pathname === "/login");
  await fillCredentials(page, person);
  await expect(page.getByRole("heading", { name: "Verificación en dos pasos" })).toBeVisible();
});

test("an offer to join that can no longer be accepted goes back to the start, and one stopped by the limit can be retried", async ({ page }) => {
  const person = await registerConfirmed(page, otherApp.code, "Eva Desactivada");
  await openPanelSignIn(page);
  await fillCredentials(page, person);
  const accept = page.getByRole("button", { name: "Continuar", exact: true });
  await expect(page.getByRole("heading", { name: "Es tu primera vez aquí" })).toBeVisible();

  await page.route("**/ui-api/session/join", route => route.fulfill({ status: 429, contentType: "application/json", body: JSON.stringify({ success: false, errorCode: "RATE_LIMIT_EXCEEDED" }) }), { times: 1 });
  await accept.click();
  await expect(statusOf(page)).toContainText("Demasiados intentos");
  await expect(accept).toBeEnabled();

  const token = await adminToken(page.request);
  const found = await call(page.request, "GET", `/api/users?search=${encodeURIComponent(person.email)}`, { token });
  await call(page.request, "PATCH", `/api/users/${found.data.items[0].id}/deactivate`, { token });
  await accept.click();
  await expect(statusOf(page)).toContainText("Tu cuenta está inactiva.");
  await expect(page.getByRole("heading", { name: "Es tu primera vez aquí" })).toBeHidden();
  await expect(page.locator("#login-form")).toBeVisible();
});

test("the administrator suspends an organization, whose panel shows the reason, and reactivates it", async ({ page, browser }) => {
  const owner = await openOwnOrganization(page);
  const consolePage = await openInConsole(browser, owner.organization);
  const reason = "Revisamos una denuncia de suplantación.";

  await changeInConsole(consolePage, "Suspender", "Suspender", { reason });
  await expect(consolePage.getByRole("status")).toHaveText(`${owner.organization} quedó suspendida.`);
  await expect(consolePage.getByText("Motivo, que su equipo también ve:")).toContainText(reason);
  await expectAccessible(consolePage);

  // The panel was open: what it still offers is refused, and it says why.
  await page.getByRole("button", { name: "Cerrar la empresa" }).click();
  await confirmInPanel(page, "Cerrar la empresa", owner);
  await expect(page.getByRole("alert")).toHaveText("No se hizo el cambio: la empresa está suspendida.");
  await expect(page.getByText("Esta empresa está suspendida.")).toBeVisible();
  await expect(page.getByText(`Motivo: ${reason}`)).toBeVisible();
  await expect(detail(page, "Estado")).toContainText("Suspendida");
  await expect(page.getByRole("button", { name: "Cerrar la empresa" })).toHaveCount(0);
  await expectAccessible(page);
  await page.getByRole("link", { name: "Cambiar de empresa" }).click();
  await expect(page.getByText("Administras una empresa suspendida. Mientras siga así, no puedes crear otra.")).toBeVisible();

  await changeInConsole(consolePage, "Reactivar", "Reactivar", { reason: "La denuncia no era cierta." });
  await expect(consolePage.getByRole("status")).toHaveText(`${owner.organization} quedó activa.`);

  await page.goto("/empresas/");
  await expect(page.getByRole("heading", { level: 1, name: owner.organization })).toBeVisible();
  await expect(page.getByText("Esta empresa está suspendida.")).toHaveCount(0);
  await page.getByRole("button", { name: "Cerrar la empresa" }).click();
  await confirmInPanel(page, "Cerrar la empresa", owner);
  await expect(page.getByRole("status")).toHaveText(`${owner.organization} quedó cerrada.`);
  await consolePage.reload();
  await expect(consolePage.getByText("Su equipo la cerró")).toBeVisible();
});

test("a second administrator appointed from the console becomes a reader and is removed with the panel open", async ({ page, browser }) => {
  const owner = await openOwnOrganization(page);
  const secondPage = await newBrowserPage(browser);
  const second = await registerConfirmed(secondPage, otherApp.code, "Eva Socia");

  const consolePage = await openInConsole(browser, owner.organization);
  await changeInConsole(consolePage, "Nombrar administrador", "Nombrar", { email: second.email, reason: "La fundadora pidió ayuda." });
  await expect(consolePage.getByRole("status")).toHaveText(`${second.email} ya administra «${owner.organization}».`);
  await expect(consolePage.getByRole("row", { name: /Eva Socia/ })).toContainText("Administrador");

  // The whole team is told, and the email takes the new administrator to the panel.
  expect((await waitForMail(owner.email, "Access governance")).html).toContain("Eva Socia");
  await secondPage.goto(linkIn(await waitForMail(second.email, "Access governance")));
  await expect(secondPage).toHaveURL(url => url.pathname === "/login");
  await fillCredentials(secondPage, second);
  await acceptToJoin(secondPage, second);
  await enrollSecondFactor(secondPage);
  await expect(secondPage.getByRole("heading", { level: 1, name: owner.organization })).toBeVisible();
  await expect(detail(secondPage, "Tu papel")).toContainText("Administrador");

  await page.getByRole("link", { name: "Equipo" }).click();
  await memberRow(page, "Eva Socia").getByRole("button", { name: "Pasar a lector" }).click();
  await confirmInPanel(page, "Pasar a lector", owner);
  await expect(page.getByRole("status")).toHaveText("Eva Socia ahora es lector.");
  await expect(memberRow(page, "Eva Socia")).toContainText("Lector");
  await expectAccessible(page);
  await secondPage.reload();
  await expect(detail(secondPage, "Tu papel")).toContainText("Lector");
  await expect(secondPage.getByRole("button", { name: "Cerrar la empresa" })).toHaveCount(0);

  await memberRow(page, "Eva Socia").getByRole("button", { name: "Quitar" }).click();
  await confirmInPanel(page, "Quitar", owner);
  await expect(page.getByRole("status")).toHaveText(`Eva Socia ya no pertenece a «${owner.organization}».`);
  await expect(memberRow(page, "Eva Socia")).toHaveCount(0);

  // The panel that the removed person still has open says so, and never sends them to sign in.
  const visited = [];
  secondPage.on("framenavigated", frame => visited.push(new URL(frame.url()).pathname));
  const gone = secondPage.getByText("La empresa no existe o ya no perteneces a ella.");
  await secondPage.getByRole("link", { name: "Equipo" }).click();
  await expect(gone).toBeVisible();
  await secondPage.reload();
  await expect(gone).toBeVisible();
  await secondPage.getByRole("link", { name: "Ir a tus empresas" }).click();
  await expect(secondPage.getByRole("heading", { level: 1, name: "Crea tu empresa" })).toBeVisible();
  expect(visited.filter(path => !path.startsWith("/empresas/"))).toEqual([]);
});

test("the only administrator of an organization cannot delete their account until they close it", async ({ page }) => {
  const owner = await openOwnOrganization(page);

  async function deleteAccount() {
    await page.goto("/portal");
    await page.getByRole("link", { name: "Cuenta", exact: true }).click();
    await page.locator("#delete-password").fill(owner.password);
    await page.getByLabel("Entiendo que mi cuenta se eliminará").check();
    await page.getByRole("button", { name: "Eliminar mi cuenta" }).click();
  }

  await deleteAccount();
  await expect(statusOf(page)).toHaveText(`Eres el único administrador de «${owner.organization}». Nombra a otro o cierra la empresa antes de borrar tu cuenta.`);

  await page.goto("/empresas/");
  await page.getByRole("button", { name: "Cerrar la empresa" }).click();
  await confirmInPanel(page, "Cerrar la empresa", owner);
  await expect(page.getByRole("status")).toHaveText(`${owner.organization} quedó cerrada.`);
  await deleteAccount();
  await expect(page).toHaveURL(url => url.pathname === "/login");
});
