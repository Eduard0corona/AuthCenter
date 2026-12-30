import { randomBytes } from "node:crypto";
import AxeBuilder from "@axe-core/playwright";
import { expect, test } from "@playwright/test";
import {
  adminToken, authorizeUrl, baseURL, changeAccess, changeInConsole, choosePassword, confirmWithPassword, createApplication, createExternalApplication, createOrganization, enrollSecondFactor, fillCredentials, invite, linkIn,
  newEmail, newPassword, openInConsole, openPanel, publishRecord, registerUser, required, routeOnce, signUp, statusOf, waitForMail
} from "./support.mjs";
import { totp } from "./totp.mjs";

// The organizations panel (/empresas) and its section of the console, against the real API: people
// create an organization on their own, prove their domain in the DNS of the tests to go to production,
// and AuthCenter's administrator suspends and staffs it.

const PANEL = "AUTHCENTER_ORGANIZATIONS";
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

/** What the policy of the pages refuses from now on, in every tab of those browsers. */
function refusedByPolicy(...pages) {
  const refused = [];
  for (const page of pages) page.context().on("console", message => { if (message.text().includes("Content Security Policy")) refused.push(message.text()); });
  return refused;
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
  await confirmWithPassword(page, person.password);
  await expect(statusOf(page)).toContainText("Tu correo quedó confirmado");
  return person;
}

async function openPanelSignIn(page) {
  await page.goto("/empresas/");
  await expect(page).toHaveURL(url => url.pathname === "/login" && url.searchParams.get("application") === PANEL);
}

/** What an account of another application is asked the first time it signs in to the panel. */
async function acceptToJoin(page, { email }) {
  await expect(page.getByRole("heading", { name: "Es tu primera vez aquí" })).toBeVisible();
  await expect(page.locator("#join-description")).toContainText(email);
  await expectAccessible(page);
  await page.getByRole("button", { name: "Continuar", exact: true }).click();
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
  await signUp(page, { email, password, fullName: "Ana Fundadora" });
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

  await routeOnce(page, "**/ui-api/session/join", route => route.fulfill({ status: 429, contentType: "application/json", body: JSON.stringify({ success: false, errorCode: "RATE_LIMIT_EXCEEDED" }) }));
  await accept.click();
  await expect(statusOf(page)).toContainText("Demasiados intentos");
  await expect(accept).toBeEnabled();

  const token = await adminToken(page.request);
  const found = await required(page.request, "GET", `/api/users?search=${encodeURIComponent(person.email)}`, { token });
  await required(page.request, "PATCH", `/api/users/${found.items[0].id}/deactivate`, { token });
  await accept.click();
  await expect(statusOf(page)).toContainText("Tu cuenta está inactiva.");
  await expect(page.getByRole("heading", { name: "Es tu primera vez aquí" })).toBeHidden();
  await expect(page.locator("#login-form")).toBeVisible();
});

test("the administrator suspends an organization, whose panel shows the reason, and reactivates it", async ({ page, browser }) => {
  const owner = await openOwnOrganization(page);
  const consolePage = await openInConsole(await newBrowserPage(browser), owner.organization);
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

  const consolePage = await openInConsole(await newBrowserPage(browser), owner.organization);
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

/** What the page gives to copy under that name. */
const shownValue = (scope, label) => scope.locator("dl > div").filter({ hasText: label }).locator("code").textContent();

test("a company proves its domain and takes its application to production, whoever enters reads it, and the administrator sees it", async ({ page, browser }) => {
  const domain = "acme.test";
  const appName = "Tienda Acme";
  const owner = await openOwnOrganization(page);
  let client;

  await test.step("the application is in testing, and the panel says what it is missing", async () => {
    await page.getByRole("link", { name: "Nueva aplicación" }).click();
    await page.getByLabel("Nombre de la aplicación").fill(appName);
    await page.getByRole("radio", { name: /Es sólo JavaScript/ }).check();
    await page.getByLabel("Dirección de la aplicación").fill(`https://tienda.${domain}`);
    await page.getByRole("button", { name: "Crear aplicación" }).click();
    await page.getByRole("link", { name: "Acceso", exact: true }).first().click();
    await page.getByRole("radio", { name: /Cualquiera con cuenta/ }).check();
    await page.getByRole("button", { name: "Guardar acceso" }).click();
    await expect(page.getByText("Guardado.")).toBeVisible();
    // The preview gives its colours with a script: the policy of the page admits no styles written in it.
    const refused = refusedByPolicy(page);
    await page.getByRole("link", { name: "Apariencia" }).click();
    await page.getByRole("textbox", { name: /^Color de los botones/ }).fill("#0b5d3b");
    await expect(page.locator(".panel-preview__button")).toHaveCSS("background-color", "rgb(11, 93, 59)");
    await page.getByRole("button", { name: "Guardar apariencia" }).click();
    await expect(page.getByText("Guardado.")).toBeVisible();
    await expectAccessible(page);
    expect(refused).toEqual([]);
    await page.getByRole("link", { name: "Conexión" }).click();
    await expect(page.getByLabel("Direcciones de regreso")).toBeVisible();
    client = {
      clientId: await shownValue(page.getByRole("region", { name: "Conecta tu aplicación" }), "Identificador"),
      redirectUri: await page.getByLabel("Direcciones de regreso").inputValue()
    };

    const production = page.getByRole("region", { name: "Pasar a producción" });
    await expect(production.getByRole("listitem").filter({ hasText: client.redirectUri })).toBeVisible();
    await expect(production.getByRole("button", { name: "Pasar a producción" })).toHaveCount(0);
    await production.getByRole("link", { name: "Ir a Dominios" }).click();
  });

  await test.step("the company adds its domain and proves it, after publishing the record with a wrong name", async () => {
    await page.getByRole("textbox", { name: "Dominio" }).fill(domain);
    await page.getByRole("button", { name: "Añadir dominio" }).click();
    const card = page.getByRole("list", { name: "Dominios" }).getByRole("listitem").filter({ has: page.getByRole("heading", { name: domain, exact: true }) });
    const check = card.getByRole("button", { name: `Comprobar ${domain}` });
    const problem = card.getByRole("alert");
    await expect(card.getByText("Sin comprobar")).toBeVisible();

    await check.click();
    await expect(problem).toContainText("Todavía no vemos el registro.");

    // At a provider that adds the domain to every name by itself.
    const [name, value] = [await shownValue(card, "Nombre completo"), await shownValue(card, "Valor")];
    await publishRecord(`${name}.${domain}`, value);
    await check.click();
    await expect(problem).toContainText("con el dominio repetido en el nombre");
    await expectAccessible(page);
    await publishRecord(`${await shownValue(card.locator(".panel-failure"), "Nombre")}.${domain}`, value);
    await check.click();
    await expect(card.getByRole("status")).toContainText(`${domain} quedó comprobado.`);
    await expect(card.getByText("Comprobado", { exact: true })).toBeVisible();
    await expectAccessible(page);
    await card.getByRole("link", { name: "Ver las aplicaciones" }).click();
  });

  await test.step("the application goes to production", async () => {
    await page.getByRole("link", { name: appName }).click();
    await page.getByRole("button", { name: "Pasar a producción" }).click();
    await confirmInPanel(page, "Pasar a producción", owner);
    await expect(page.getByRole("status")).toContainText(`${appName} ya está en producción.`);
    await expectAccessible(page);
  });

  await test.step("somebody else reads whose it is, accepts and enters", async () => {
    const customer = await newBrowserPage(browser);
    const person = await registerConfirmed(customer, otherApp.code, "Luis Cliente");
    // The application itself: only what it receives matters here.
    await customer.route(url => url.hostname === `tienda.${domain}`, route => route.fulfill({ contentType: "text/plain", body: "callback" }));
    await customer.goto(authorizeUrl(client));
    await expect(customer.locator("#login-form [type=submit]")).toHaveCSS("background-color", "rgb(11, 93, 59)");
    await fillCredentials(customer, person);
    await expect(customer.getByRole("heading", { name: `Entrar a ${appName}`, exact: true })).toBeVisible();
    await expect(customer.getByText(`AuthCenter comprobó que ${owner.organization} controla ${domain}.`)).toBeVisible();
    await customer.getByRole("button", { name: "Aceptar y entrar" }).click();
    await customer.waitForURL(url => url.href.startsWith(client.redirectUri));
    expect(new URL(customer.url()).searchParams.get("code")).toBeTruthy();

    await page.getByRole("link", { name: "Actividad" }).click();
    for (const text of [`Luis Cliente entró en ${appName}.`, `Ana Fundadora pasó ${appName} a producción.`, `Ana Fundadora cambió la apariencia de ${appName}.`]) await expect(page.getByRole("listitem").filter({ hasText: text })).toBeVisible();
    await expectAccessible(page);
  });

  await test.step("the administrator sees the domain and the stage in the console", async () => {
    const consolePage = await openInConsole(await newBrowserPage(browser), owner.organization);
    await expect(consolePage.getByRole("table", { name: "Dominios" }).getByRole("row", { name: domain })).toContainText("Comprobado");
    await expect(consolePage.getByRole("table", { name: "Aplicaciones" }).getByRole("row", { name: appName })).toContainText("En producción");
    await expectAccessible(consolePage);
  });
});

/** Somebody new creates the account of the invited address, from the page that its link opened. */
async function registerFromInvitation(page, fullName) {
  const password = newPassword();
  await page.getByLabel("Nombre completo").fill(fullName);
  await page.locator("#register-password").fill(password);
  await page.locator("#register-confirm").fill(password);
  await page.getByRole("button", { name: "Crear cuenta y continuar" }).click();
}

test("an administrator who came in by an emailed link makes their password when the panel asks for it", async ({ page, playwright, request }) => {
  const app = await createExternalApplication(playwright, await adminToken(request));
  const panel = await openPanel(playwright, app);
  const [email, invited] = [newEmail("linked"), newEmail("colleague")];
  try {
    await changeAccess(panel, app, { entry: "InviteOnly", allowEmailLink: true });
    // Their account is of an application without passwords.
    await page.goto(await invite(panel, app.panel.organizationId, { applicationId: app.id, email }));
    await page.getByLabel("Nombre completo").fill("Leo Enlazado");
    await page.getByRole("button", { name: "Crear cuenta y continuar" }).click();
    await page.getByRole("button", { name: "Aceptar", exact: true }).click();
    await page.goto(await invite(panel, app.panel.organizationId, { email, role: "Administrator", password: app.panel.password }));
    await page.getByRole("button", { name: "Aceptar", exact: true }).click();
    await expect(page.getByRole("heading", { level: 1 })).toHaveText(`Ya estás en el equipo de ${app.organization}`);
  } finally { await panel.dispose(); }

  await openPanelSignIn(page);
  // Of the session of the application, which is not one of the panel. Written while the page puts it, it would be there twice.
  await expect(page.locator("#email")).toHaveValue(email);
  await page.getByRole("button", { name: "Envíame un enlace de acceso" }).click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");
  await page.goto(linkIn(await waitForMail(email, "Magic link")));
  await acceptToJoin(page, { email });
  const secret = await enrollSecondFactor(page);
  const inviteSomebody = async () => {
    await page.getByRole("link", { name: "Equipo" }).click();
    await page.getByRole("button", { name: "Invitar a alguien" }).click();
    await page.getByRole("textbox", { name: /^Correo/ }).fill(invited);
    await page.getByRole("button", { name: "Enviar la invitación" }).click();
  };
  await inviteSomebody();
  await expect(page.getByRole("dialog")).toContainText("¿Tu cuenta no tiene ninguna? Cancela, cierra tu sesión y, en la página para volver a entrar, pulsa «¿Olvidaste tu contraseña?»: te enviaremos un correo para crearla.");
  await expectAccessible(page);

  // From here on, what the note says.
  await page.getByRole("dialog").getByRole("button", { name: "Cancelar" }).click();
  await page.getByRole("button", { name: "Cerrar sesión" }).click();
  await expect(page).toHaveURL(url => url.pathname === "/login" && url.searchParams.get("application") === PANEL);
  await page.getByRole("button", { name: "¿Olvidaste tu contraseña?" }).click();
  await page.locator("#forgot-email").fill(email);
  await page.getByRole("button", { name: "Enviar enlace" }).click();
  await expect(statusOf(page)).toHaveText("Si hay una cuenta con ese correo que puede usar contraseña, te enviamos un enlace para elegir una nueva. Revisa tu bandeja de entrada.");
  const mail = await waitForMail(email, "Password reset");
  expect(mail.subject).toBe("Crea la contraseña de tu cuenta - AuthCenter");
  await page.goto(linkIn(mail));
  const password = newPassword();
  await choosePassword(page, password);
  await expect(statusOf(page)).toHaveText("Tu contraseña quedó guardada. Ya puedes iniciar sesión con ella.");
  await page.getByRole("link", { name: "Continuar e iniciar sesión" }).click();
  await fillCredentials(page, { email, password });
  await page.locator("#mfa-code").fill(await totp(secret));
  await page.getByRole("button", { name: "Verificar" }).click();

  await expect(page.getByRole("heading", { level: 1, name: app.organization })).toBeVisible();
  await inviteSomebody();
  await confirmInPanel(page, "Enviar la invitación", { password });
  await expect(page.getByRole("status").filter({ hasText: `Enviamos la invitación a ${invited}.` })).toBeVisible();
});

test("a company invites its team and a person with a role, sees them enter, changes their role and takes them out", async ({ page, browser, playwright, request }) => {
  test.slow();
  const appName = "Pedidos";
  const [colleague, person] = [await newBrowserPage(browser), await newBrowserPage(browser)];
  const refused = refusedByPolicy(page, colleague, person);
  // Another company's, which the person is in too.
  const other = await createExternalApplication(playwright, await adminToken(request));
  /** What the application receives when the person, who is signed in, goes to it. */
  const enter = async app => {
    const request = new URL(authorizeUrl(app), baseURL);
    await person.goto(request.href);
    const answer = new URL(person.url());
    expect([answer.origin + answer.pathname, answer.searchParams.get("state")]).toEqual([app.redirectUri, request.searchParams.get("state")]);
    return answer.searchParams.get("error") ?? (answer.searchParams.get("code") ? "code" : "nothing");
  };
  const owner = await openOwnOrganization(page);
  let client;

  await test.step("a colleague without an account creates it, sets up the second factor and reads the panel", async () => {
    const email = newEmail("colleague");
    await page.getByRole("link", { name: "Equipo" }).click();
    await page.getByRole("button", { name: "Invitar a alguien" }).click();
    await page.getByRole("textbox", { name: /^Correo/ }).fill(email);
    await expect(page.getByRole("radio", { name: /^Lector/ })).toBeChecked();
    await page.getByRole("button", { name: "Enviar la invitación" }).click();
    await confirmInPanel(page, "Enviar la invitación", owner);
    await expect(page.getByRole("status").filter({ hasText: `Enviamos la invitación a ${email}.` })).toBeVisible();
    await expectAccessible(page);

    await colleague.goto(linkIn(await waitForMail(email, "Access governance")));
    await expect(colleague.getByRole("heading", { level: 1 })).toHaveText(`${owner.organization} te invita a su equipo`);
    await registerFromInvitation(colleague, "Leo Colega");
    await enrollSecondFactor(colleague, /\/invitacion$/);
    // Having an account is not having accepted.
    await page.reload();
    await expect(memberRow(page, "Ana Fundadora")).toBeVisible();
    await expect(memberRow(page, "Leo Colega")).toHaveCount(0);

    await colleague.getByRole("button", { name: "Aceptar", exact: true }).click();
    await colleague.getByRole("link", { name: `Ir a ${owner.organization}` }).click();
    await expect(colleague.getByRole("heading", { level: 1, name: owner.organization })).toBeVisible();
    await expect(detail(colleague, "Tu papel")).toContainText("Lector");
    await colleague.getByRole("link", { name: "Equipo" }).click();
    await expect(memberRow(colleague, "Leo Colega")).toContainText(email);
    await expect(colleague.getByRole("button", { name: "Invitar a alguien" })).toHaveCount(0);
  });

  await test.step("the company registers an application that only lets in invited people, with two roles", async () => {
    await page.getByRole("link", { name: "Aplicaciones" }).click();
    await page.getByRole("link", { name: "Nueva aplicación" }).click();
    await page.getByLabel("Nombre de la aplicación").fill(appName);
    await page.getByRole("radio", { name: /Es sólo JavaScript/ }).check();
    await page.getByLabel("Dirección de la aplicación").fill(baseURL);
    await page.getByRole("button", { name: "Crear aplicación" }).click();
    client = {
      clientId: await shownValue(page.getByRole("region", { name: "Conecta tu aplicación" }), "Identificador"),
      redirectUri: await page.getByLabel("Direcciones de regreso").inputValue()
    };
    await page.getByRole("link", { name: "Personas", exact: true }).click();
    for (const role of ["Compras", "Ventas"]) {
      await page.getByLabel("Nombre del rol nuevo").fill(role);
      await page.getByRole("button", { name: "Crear rol" }).click();
      await expect(page.getByRole("status").filter({ hasText: `Creaste el rol ${role}.` })).toBeVisible();
    }
  });

  const people = page.getByRole("list", { name: "Personas de la aplicación" }).getByRole("listitem");
  await test.step("a person is invited with a role, accepts and enters", async () => {
    const email = newEmail("customer");
    await page.getByRole("textbox", { name: /^Correo/ }).fill(email);
    await page.getByRole("combobox", { name: /^Rol/ }).selectOption({ label: "Compras" });
    await page.getByRole("button", { name: "Enviar la invitación" }).click();
    await expect(page.getByRole("status").filter({ hasText: `Enviamos la invitación a ${email}.` })).toBeVisible();

    await person.goto(linkIn(await waitForMail(email, "Access governance")));
    await expect(person.getByRole("heading", { level: 1 })).toHaveText(`${owner.organization} te invita a ${appName}`);
    await registerFromInvitation(person, "Eva Invitada");
    await person.getByRole("button", { name: "Aceptar", exact: true }).click();
    await expect(person.getByRole("heading", { level: 1 })).toHaveText(`Ya tienes acceso a ${appName}`);
    expect(await enter(client)).toBe("code");

    await person.goto(authorizeUrl(other));
    await person.getByRole("button", { name: "Aceptar y entrar" }).click();
    await person.waitForURL(url => url.href.startsWith(other.redirectUri));

    await page.reload();
    await expect(people).toHaveCount(1);
    for (const text of ["Eva Invitada", email, "Compras"]) await expect(people).toContainText(text);
    await expect(people).not.toContainText("Ninguna registrada");
    await expectAccessible(page);
  });

  await test.step("the administrator changes their role", async () => {
    await people.getByRole("button", { name: "Cambiar roles" }).click();
    const dialog = page.getByRole("dialog");
    await expect(dialog.getByRole("checkbox", { name: "Compras" })).toBeChecked();
    await dialog.getByRole("checkbox", { name: "Compras" }).uncheck();
    await dialog.getByRole("checkbox", { name: "Ventas" }).check();
    await dialog.getByRole("button", { name: "Guardar" }).click();
    await expect(people.getByRole("status")).toHaveText("Los roles de Eva Invitada ahora son: Ventas.");
    await page.reload();
    await expect(people).toContainText("Ventas");
    await expect(people).not.toContainText("Compras");
  });

  await test.step("the administrator sees them enter and takes them out: they stay in the other application and cannot come back", async () => {
    const event = text => page.getByRole("main").getByRole("listitem").filter({ hasText: text });
    await page.getByRole("link", { name: "Actividad" }).click();
    for (const text of [`Eva Invitada entró en ${appName}.`, `Eva Invitada se unió a ${appName}, con el rol Compras.`, `Ana Fundadora invitó a alguien a ${appName}, con el rol Compras.`, "Leo Colega entró en el equipo, con el papel de Lector."])
      await expect(event(text)).toBeVisible();

    await page.getByRole("link", { name: "Aplicaciones" }).click();
    await page.getByRole("link", { name: appName }).click();
    await page.getByRole("link", { name: "Personas", exact: true }).click();
    await people.getByRole("button", { name: "Quitar" }).click();
    await page.getByRole("dialog").getByRole("button", { name: "Quitar" }).click();
    await expect(page.getByRole("status").filter({ hasText: `Eva Invitada ya no está en «${appName}».` })).toBeVisible();

    expect(await enter(client)).toBe("access_denied");
    expect(await enter(other)).toBe("code");
    await page.getByRole("link", { name: "Actividad" }).click();
    await expect(event(`Ana Fundadora quitó a Eva Invitada de ${appName}.`)).toBeVisible();
  });
  expect(refused).toEqual([]);
});
