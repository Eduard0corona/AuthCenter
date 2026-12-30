import { spawn, spawnSync } from "node:child_process";
import { randomBytes } from "node:crypto";
import { once } from "node:events";
import path from "node:path";
import { createInterface } from "node:readline";
import { fileURLToPath } from "node:url";
import { expect, test } from "@playwright/test";
import {
  baseURL, changeInConsole, createOrganization, enrollSecondFactor, fillCredentials, linkIn, newEmail, newPassword, openInConsole, signUp, statusOf, waitForMail
} from "../e2e/support.mjs";
import { totp } from "../e2e/totp.mjs";

// An outside company connects samples/dotnet-web, on the .NET SDK, with nothing but what its panel
// shows, and a customer with an account of their own enters it.

const SHOP = "https://localhost:5074";
const project = fileURLToPath(new URL("../../../samples/dotnet-web/", import.meta.url));
const certificates = process.env.HOSTED_UI_CERTIFICATE_DIR;
const newOrganization = () => `Tienda ${randomBytes(4).toString("hex")} S.A. de C.V.`;
let shop;

// One after another: the sample has one address.
test.describe.configure({ mode: "default" });

test.beforeAll(() => {
  const build = spawnSync("dotnet", ["build", project, "--configuration", "Release", "--disable-build-servers"], { encoding: "utf8", timeout: 110_000 });
  expect(build.status, build.stdout).toBe(0);
});

test.afterEach(async () => {
  // False if it ended by itself.
  if (shop?.kill("SIGKILL")) await once(shop, "exit");
});

/** The sample with the settings the panel gave. It is another company's: it gets nothing of this process's environment. */
async function startShop({ Authority, ClientId, Scopes }, secret) {
  // The sample's own API and its scope, the fifth, exist only in its example. The environment can empty
  // the first, but not take a scope away: it repeats another.
  const scopes = [...Scopes, Scopes[0]];
  shop = spawn("dotnet", [path.join(project, "bin/Release/net10.0/AuthCenter.SampleWeb.dll")], {
    cwd: project,
    stdio: ["ignore", "pipe", "inherit"],
    env: {
      PATH: process.env.PATH,
      // Where it keeps the keys of its cookies.
      HOME: certificates,
      SSL_CERT_FILE: path.join(certificates, "certificate.pem"),
      Kestrel__Certificates__Default__Path: path.join(certificates, "certificate.pem"),
      Kestrel__Certificates__Default__KeyPath: path.join(certificates, "key.pem"),
      ASPNETCORE_ENVIRONMENT: "Development",
      ASPNETCORE_URLS: SHOP,
      AuthCenter__Authority: Authority,
      AuthCenter__ClientId: ClientId,
      AuthCenter__ClientSecret: secret,
      AuthCenter__Resource: "",
      ...Object.fromEntries(scopes.map((scope, index) => [`AuthCenter__Scopes__${index}`, scope]))
    }
  });
  // If this process ends without closing the test.
  process.once("exit", () => shop.kill("SIGKILL"));
  for await (const line of createInterface({ input: shop.stdout })) {
    if (!line.includes("Application started")) continue;
    shop.stdout.resume();
    return;
  }
  throw new Error("The sample ended before it started to listen.");
}

/** Somebody who signs up from the panel and creates an organization there. */
async function openOrganization(page, fullName) {
  const person = { email: newEmail("company"), password: newPassword(), fullName };
  await page.goto("/empresas/");
  await signUp(page, person);
  const secondFactor = await enrollSecondFactor(page);
  const organization = newOrganization();
  await createOrganization(page, organization);
  return { ...person, secondFactor, organization };
}

/** The company registers the sample in its panel, which gives its settings and, once, its secret. */
async function registerShop(page, name) {
  await page.getByRole("link", { name: "Nueva aplicación" }).click();
  await page.getByLabel("Nombre de la aplicación").fill(name);
  await page.getByRole("radio", { name: /Web con servidor/ }).check();
  await page.getByLabel("Dirección de la aplicación").fill(SHOP);
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  const dialog = page.getByRole("dialog", { name: `Secreto de ${name}` });
  const secret = await dialog.locator("code").textContent();
  await dialog.getByRole("button", { name: "Ya guardé el secreto" }).click();
  const { AuthCenter: settings } = JSON.parse(await page.getByLabel("appsettings.json", { exact: true }).textContent());
  expect(settings.Authority).toBe(baseURL);
  return { settings, secret };
}

/** What the sample knows of whoever uses the browser. */
const session = page => page.request.get(`${SHOP}/auth/session`);
const isInRole = async (page, role) => (await (await page.request.get(`${SHOP}/api/me/roles/${role}`)).json()).isInRole;
const renew = (page, csrfToken) => page.request.post(`${SHOP}/auth/refresh`, { headers: { "X-AuthCenter-CSRF": csrfToken } });

test("a company connects its application, somebody enters it, leaves and comes back, and the suspension of the company closes it", async ({ page, browser }) => {
  const newBrowserPage = async () => (await browser.newContext()).newPage();
  const name = "Tienda de prueba";
  const customer = await newBrowserPage();
  let owner;

  await test.step("the company registers its application from nothing and connects it", async () => {
    owner = await openOrganization(page, "Ana Fundadora");
    const registered = await registerShop(page, name);
    await page.getByRole("link", { name: "Acceso", exact: true }).first().click();
    await page.getByRole("radio", { name: /Cualquiera con cuenta/ }).check();
    await page.getByRole("button", { name: "Guardar acceso" }).click();
    await expect(page.getByText("Guardado.")).toBeVisible();
    await startShop(registered.settings, registered.secret);
  });

  await test.step("somebody of another company accepts and enters", async () => {
    // In another browser, so that the application is what asks them to sign in.
    const person = await openOrganization(await newBrowserPage(), "Luis Cliente");
    expect((await session(customer)).status()).toBe(401);

    await customer.goto(`${SHOP}/auth/login`);
    await fillCredentials(customer, person);
    await customer.locator("#mfa-code").fill(await totp(person.secondFactor));
    await customer.getByRole("button", { name: "Verificar", exact: true }).click();
    await expect(customer.getByRole("heading", { name: `Entrar a ${name}`, exact: true })).toBeVisible();
    await expect(customer.locator("#entry-view")).toContainText(`${owner.organization} recibirá:`);
    await customer.getByRole("button", { name: "Aceptar y entrar" }).click();

    await customer.waitForURL(`${SHOP}/`);
    const { authenticated, user } = await (await session(customer)).json();
    expect({ authenticated, name: user.name, email: user.email }).toEqual({ authenticated: true, name: person.fullName, email: person.email });
  });

  await test.step("they sign out of it, stay in AuthCenter and come back without a question", async () => {
    const { logoutUrl } = await (await session(customer)).json();
    await customer.goto(SHOP + logoutUrl);
    await expect(customer.getByRole("heading", { name: `Saliste de ${name}`, exact: true })).toBeVisible();
    await customer.getByRole("button", { name: "Seguir conectado" }).click();
    await customer.waitForURL(`${SHOP}/`);
    expect((await session(customer)).status()).toBe(401);

    const visited = [];
    customer.on("framenavigated", frame => visited.push(new URL(frame.url()).pathname));
    await customer.goto(`${SHOP}/auth/login`);
    await customer.waitForURL(`${SHOP}/`);
    expect(visited).not.toContain("/login");
    expect((await session(customer)).status()).toBe(200);
  });

  await test.step("the company is suspended: nobody renews their session nor enters", async () => {
    const { csrfToken } = await (await session(customer)).json();
    expect((await renew(customer, csrfToken)).status()).toBe(204);

    const consolePage = await openInConsole(await newBrowserPage(), owner.organization);
    await changeInConsole(consolePage, "Suspender", "Suspender", { reason: "Revisamos una denuncia." });
    await expect(consolePage.getByRole("status")).toHaveText(`${owner.organization} quedó suspendida.`);

    const refused = await renew(customer, csrfToken);
    expect([refused.status(), (await refused.json()).errorCode]).toEqual([401, "REFRESH_REJECTED"]);
    expect((await session(customer)).status()).toBe(401);
    await customer.goto(`${SHOP}/auth/login`);
    await expect(customer).toHaveURL(`${baseURL}/login?application_unavailable=1`);
    await expect(statusOf(customer)).toHaveText("Esta aplicación no está disponible ahora. Díselo a quien te la compartió.");
    expect((await session(customer)).status()).toBe(401);
  });
});

test("the role of an invitation reaches the application, and taking the person out closes their session there", async ({ page, browser }) => {
  const name = "Tienda con roles";
  const person = await (await browser.newContext()).newPage();
  const people = page.getByRole("list", { name: "Personas de la aplicación" }).getByRole("listitem");

  await test.step("the company connects its application and invites somebody with a role", async () => {
    await openOrganization(page, "Ana Fundadora");
    const { settings, secret } = await registerShop(page, name);
    await startShop(settings, secret);
    await page.getByRole("link", { name: "Personas", exact: true }).click();
    for (const role of ["Compras", "Ventas"]) {
      await page.getByLabel("Nombre del rol nuevo").fill(role);
      await page.getByRole("button", { name: "Crear rol" }).click();
      await expect(page.getByRole("status").filter({ hasText: `Creaste el rol ${role}.` })).toBeVisible();
    }
    const email = newEmail("customer");
    await page.getByRole("textbox", { name: /^Correo/ }).fill(email);
    await page.getByRole("combobox", { name: /^Rol/ }).selectOption({ label: "Compras" });
    await page.getByRole("button", { name: "Enviar la invitación" }).click();
    await person.goto(linkIn(await waitForMail(email, "Access governance")));
  });

  await test.step("they create their account, accept and enter with that role alone", async () => {
    const password = newPassword();
    await person.getByLabel("Nombre completo").fill("Eva Invitada");
    await person.locator("#register-password").fill(password);
    await person.locator("#register-confirm").fill(password);
    await person.getByRole("button", { name: "Crear cuenta y continuar" }).click();
    await person.getByRole("button", { name: "Aceptar", exact: true }).click();
    await person.getByRole("link", { name: `Ir a ${new URL(SHOP).host}` }).click();
    await person.waitForURL(`${SHOP}/**`);

    await person.goto(`${SHOP}/auth/login`);
    await person.waitForURL(`${SHOP}/`);
    expect((await (await session(person)).json()).user.roles).toEqual(["Compras"]);
    expect([await isInRole(person, "Compras"), await isInRole(person, "Ventas")]).toEqual([true, false]);
  });

  await test.step("taken out, they lose the session as soon as the application renews it, and cannot come back", async () => {
    const { csrfToken } = await (await session(person)).json();
    expect((await renew(person, csrfToken)).status()).toBe(204);

    await page.reload();
    await people.getByRole("button", { name: "Quitar" }).click();
    await page.getByRole("dialog").getByRole("button", { name: "Quitar" }).click();
    await expect(page.getByRole("status").filter({ hasText: `Eva Invitada ya no está en «${name}».` })).toBeVisible();

    // The notice of AuthCenter does not reach this computer. Without it, the application finds out when it
    // renews its access token, which lasts 15 minutes: here it does so now.
    const refused = await renew(person, csrfToken);
    expect([refused.status(), (await refused.json()).errorCode]).toEqual([401, "REFRESH_REJECTED"]);
    expect((await session(person)).status()).toBe(401);
    await person.goto(`${SHOP}/auth/login`);
    await expect(person).toHaveURL(`${SHOP}/auth/error?error=access_denied`);
    expect((await session(person)).status()).toBe(401);
  });
});
