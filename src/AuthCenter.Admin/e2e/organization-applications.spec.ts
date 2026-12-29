import { readFileSync } from "node:fs";
import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page, type Route } from "@playwright/test";
import { json, mockStepUp } from "./support";

// The organizations panel is its own build, served by its own development server.
test.use({ baseURL: "http://127.0.0.1:5175" });

const me = "a0a0a0a0-a0a0-4a0a-8a0a-a0a0a0a0a0a0";
const acmeId = "c1c1c1c1-c1c1-4c1c-8c1c-c1c1c1c1c1c1";
const shopId = "50505050-5050-4050-8050-505050505050";
const createdId = "60606060-6060-4060-8060-606060606060";
const firstSecret = "first-example-secret-for-tests";
const secondSecret = "second-example-secret-for-tests";

interface MockApplication {
  id: string; name: string; type: "Web" | "Browser"; isActive: boolean; inTesting: boolean; people: number; clientId: string; authority: string | null;
  scopes: string[]; entry: "Open" | "InviteOnly"; redirectUris: string[]; postLogoutRedirectUris: string[]; allowedOrigins: string[]; backchannelLogoutUri: string | null;
  createdAt: string; productionAt: string | null; productionProblems: { address: string; reason: string }[]; version: number; connectionVersion: number;
}

function shop(changes: Partial<MockApplication> = {}): MockApplication {
  return {
    id: shopId, name: "Tienda web", type: "Web", isActive: true, inTesting: true, people: 3, clientId: "app-k3m5q7s2u4w6y2a4c6e2g4i6", authority: "https://authcenter.example",
    scopes: ["openid", "profile", "email", "offline_access"], entry: "Open",
    redirectUris: ["https://tienda.acme.com/signin-authcenter"], postLogoutRedirectUris: ["https://tienda.acme.com/signout-callback-authcenter"], allowedOrigins: [],
    backchannelLogoutUri: "https://tienda.acme.com/auth/backchannel-logout", createdAt: "2026-12-20T10:00:00Z", productionAt: null, productionProblems: [], version: 4, connectionVersion: 9, ...changes
  };
}

const browserShop = (changes: Partial<MockApplication> = {}) => shop({
  type: "Browser", scopes: ["openid", "profile", "email"], redirectUris: ["https://tienda.acme.com/callback"], postLogoutRedirectUris: ["https://tienda.acme.com/"],
  allowedOrigins: ["https://tienda.acme.com"], backchannelLogoutUri: null, ...changes
});

function refusal(errorCode: string, details: string[] = []) {
  return { success: false, errorCode, message: `English text of ${errorCode}.`, details, traceId: "trace-7" };
}

/** The applications of an organization, as the server answers them. */
class ApplicationsApi {
  role: "Administrator" | "Reader" = "Administrator";
  status: "Active" | "Suspended" = "Active";
  member = true;
  maxPeople = 25;
  maxApplications = 10;
  readonly purposes: string[] = [];
  readonly changes: { method: string; path: string; body: unknown; proof: string | undefined; key: string | undefined }[] = [];
  readonly reads: string[] = [];
  /** The answers of the creations, by their key: the same one is answered again. */
  readonly answers = new Map<string, unknown>();
  logins = 0;

  constructor(public applications: MockApplication[] = []) {}

  async install(page: Page) {
    await page.route("**/ui-api/session", (route) => json(route, {
      user: { id: me, name: "Ana Ruiz", email: "ana@acme.test", applications: ["AUTHCENTER_ORGANIZATIONS"], roles: [], permissions: [] }, csrfToken: "e2e-csrf"
    }));
    await mockStepUp(page, (purpose) => this.purposes.push(purpose));
    await page.route((url) => url.pathname === "/login", async (route) => {
      this.logins += 1;
      await route.fulfill({ status: 200, contentType: "text/html", body: "<!doctype html><title>Login</title>" });
    });
    await page.route((url) => url.pathname.startsWith("/api/organizations"), (route) => this.answer(route));
  }

  private answer(route: Route) {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    const method = request.method();
    const [, , , organizationId, area, applicationId, action] = path.split("/");
    const headers = request.headers();
    if (method === "GET") this.reads.push(path);
    else this.changes.push({ method, path, body: request.postDataJSON() as unknown, proof: headers["x-authcenter-reauthentication"], key: headers["idempotency-key"] });
    const organization = { id: acmeId, name: "Acme", status: this.status, role: this.role };
    if (!organizationId) return json(route, { canCreate: true, creationBlockedCode: null, termsVersion: "1", termsUrl: null, dataProcessingUrl: null, organizations: this.member ? [organization] : [] });
    if (!this.member || organizationId !== acmeId) return json(route, refusal("ORGANIZATION_NOT_FOUND"), 404);
    if (area !== "applications") return json(route, { ...organization, statusReason: this.status === "Suspended" ? "Impago" : null, createdAt: "2026-12-20T10:00:00Z", version: 3 });

    if (method === "GET" && !applicationId) return json(route, { applications: this.applications, maxPeopleInTesting: this.maxPeople, canCreate: this.canCreate() });
    if (method !== "GET" && this.role !== "Administrator") return json(route, refusal("ORGANIZATION_ROLE_REQUIRED"), 403);
    if (method !== "GET" && this.status !== "Active") return json(route, refusal("ORGANIZATION_SUSPENDED"), 409);
    if (!applicationId) return this.create(route, headers["idempotency-key"]!);

    const target = this.applications.find((item) => item.id === applicationId);
    if (!target) return json(route, refusal("APPLICATION_NOT_FOUND"), 404);
    if (method === "GET") return json(route, this.describe(target));
    if (method === "PUT") return this.update(route, target, action);
    if (action === "activate") {
      if (!target.isActive && !this.hasRoom()) return json(route, refusal("APPLICATION_LIMIT_REACHED"), 409);
      Object.assign(target, { isActive: true });
      return json(route, this.describe(target));
    }
    if (headers["x-authcenter-reauthentication"] !== "single-use-proof") return json(route, refusal("REAUTHENTICATION_REQUIRED"), 403);
    if (action === "deactivate") {
      Object.assign(target, { isActive: false });
      return json(route, this.describe(target));
    }
    target.connectionVersion += 1;
    return json(route, { clientSecret: secondSecret });
  }

  private update(route: Route, target: MockApplication, action: string | undefined) {
    const { version, ...values } = route.request().postDataJSON() as Partial<MockApplication>;
    if (version !== (action ? target.connectionVersion : target.version)) return json(route, refusal("CONCURRENCY_CONFLICT"), 409);
    Object.assign(target, values, { connectionVersion: target.connectionVersion + 1, ...(action ? {} : { version: target.version + 1 }) });
    return json(route, this.describe(target));
  }

  create(route: Route, key: string) {
    const { name, type, url } = route.request().postDataJSON() as { name: string; type: "Web" | "Browser"; url: string };
    if (!this.answers.has(key)) {
      if (!this.hasRoom()) return json(route, refusal("APPLICATION_LIMIT_REACHED"), 409);
      const address = url.replace(/\/$/, "");
      const id = this.applications.some((item) => item.id === createdId) ? crypto.randomUUID() : createdId;
      const created = type === "Web"
        ? shop({ id, name, people: 0, entry: "InviteOnly", redirectUris: [`${address}/signin-authcenter`], postLogoutRedirectUris: [`${address}/signout-callback-authcenter`], backchannelLogoutUri: address.includes("localhost") ? null : `${address}/auth/backchannel-logout` })
        : browserShop({ id, name, people: 0, entry: "InviteOnly", redirectUris: [`${address}/callback`], postLogoutRedirectUris: [`${address}/`], allowedOrigins: [new URL(url).origin] });
      this.applications.push(created);
      this.answers.set(key, { application: this.describe(created), clientSecret: type === "Web" ? firstSecret : null });
    }
    return json(route, this.answers.get(key), 201);
  }

  private describe(application: MockApplication) {
    return { ...application, maxPeopleInTesting: this.maxPeople };
  }

  private hasRoom() {
    return this.applications.filter((item) => item.isActive).length < this.maxApplications;
  }

  /** It is about whoever asks: also false for a reader and in a suspended organization. */
  private canCreate() {
    return this.role === "Administrator" && this.status === "Active" && this.hasRoom();
  }
}

async function open(page: Page, api: ApplicationsApi, path = ""): Promise<ApplicationsApi> {
  await api.install(page);
  await page.goto(`/empresas/${acmeId}${path}`);
  return api;
}

const shopPath = `/aplicaciones/${shopId}`;

async function expectAccessible(page: Page) {
  expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth), "the page does not scroll sideways").toBe(true);
}

async function confirmIdentity(page: Page, name: string, button: string) {
  const dialog = page.getByRole("dialog", { name });
  await dialog.getByLabel("Tu contraseña actual").fill("Secret123!");
  await dialog.getByRole("button", { name: button }).click();
}

async function fillNew(page: Page, name: string, type: "Web con servidor" | "En el navegador", url: string) {
  await page.getByLabel("Nombre de la aplicación").fill(name);
  await page.getByRole("radio", { name: type }).check();
  await page.getByLabel("Dirección de la aplicación").fill(url);
}

const section = (page: Page, name: string) => page.getByRole("region", { name });
const secretDialog = (page: Page, name: string) => page.getByRole("dialog", { name: `Secreto de ${name}` });
const heading = (page: Page, name: string) => page.getByRole("heading", { level: 1, name });

test("the applications are the first thing of an organization", async ({ page }) => {
  const long = `${"Tienda de regalos y papelería ".repeat(3)}Peñafiel`.slice(0, 100);
  const api = new ApplicationsApi([
    shop(), shop({ id: "1", name: "Citas", people: 0 }), shop({ id: "2", name: "Llena", people: 25 }), shop({ id: "3", name: "Una sola", people: 1 }),
    shop({ id: "4", name: "Vieja", isActive: false }), shop({ id: "5", name: long })
  ]);
  await open(page, api);
  await expect(heading(page, "Acme")).toBeFocused();
  await expect(page.getByRole("link", { name: "Aplicaciones" })).toHaveAttribute("aria-current", "page");
  await expect(page.getByRole("link", { name: "Resumen" })).toHaveCount(0);
  const rows = page.getByRole("list", { name: "Aplicaciones" }).getByRole("link");
  await expect(rows).toHaveCount(6);
  await expect(rows.nth(0)).toHaveText("Tienda webEn pruebas · 3 de 25 personas");
  await expect(rows.nth(1)).toContainText("En pruebas · 0 de 25 personas");
  await expect(rows.nth(2)).toContainText("En pruebas · 25 de 25 personas");
  await expect(rows.nth(3)).toContainText("En pruebas · 1 de 25 personas");
  await expect(rows.nth(4)).toHaveText("ViejaDesactivada");
  // The state of the organization and closing it come after them.
  const below = await page.getByRole("region", { name: "Datos de la empresa" }).boundingBox();
  const last = await rows.nth(5).boundingBox();
  expect(below!.y).toBeGreaterThan(last!.y);
  await expect(page.getByRole("button", { name: "Cerrar la empresa" })).toBeVisible();
  await expectAccessible(page);

  await rows.nth(0).click();
  await expect(page).toHaveURL(`/empresas/${acmeId}${shopPath}`);
  await expect(heading(page, "Tienda web")).toBeFocused();
  await page.getByRole("navigation", { name: "Migas de pan" }).getByRole("link", { name: "Aplicaciones" }).click();
  await expect(heading(page, "Acme")).toBeFocused();

  // Without any, it says what they are for.
  api.applications = [];
  await page.reload();
  await expect(page.getByText("Todavía no hay aplicaciones")).toBeVisible();
  await expect(page.getByRole("link", { name: "Nueva aplicación" })).toBeVisible();
  await expectAccessible(page);
});

test("registers a web application and shows its secret once", async ({ page }) => {
  const api = await open(page, new ApplicationsApi());
  await page.getByRole("link", { name: "Nueva aplicación" }).click();
  await expect(heading(page, "Nueva aplicación")).toBeFocused();
  await expectAccessible(page);

  // Everything that is missing, in its place and in everyday words.
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await expect(page.locator(".field-error")).toHaveCount(3);
  await expect(page.getByLabel("Nombre de la aplicación")).toBeFocused();
  await expect(page.getByRole("radio", { name: "Web con servidor" })).toHaveAccessibleName(/genera un servidor/);
  await expect(page.getByRole("radio", { name: "Web con servidor" })).toHaveAccessibleDescription("Elige una de las dos.");
  await expectAccessible(page);
  // The example is one that works with the library of each type.
  const address = page.getByLabel("Dirección de la aplicación");
  await address.fill("https://tienda.acme.com");
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await expect(page.getByText("https://localhost:7001")).toHaveCount(0);
  await page.getByRole("radio", { name: "En el navegador" }).check();
  await expect(page.getByText(/http:\/\/localhost:5173/)).toBeVisible();
  await fillNew(page, "  Tienda web ", "Web con servidor", "");
  await expect(page.getByText(/https:\/\/localhost:7001/)).toBeVisible();
  await expect(page.locator("main")).not.toContainText("http://localhost");
  await fillNew(page, "  Tienda web ", "Web con servidor", "tienda.acme.com");
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await expect(page.locator(".field-error")).toHaveText("Debe empezar por https://. Sólo localhost puede usar http://.");
  await expect(page.getByLabel("Dirección de la aplicación")).toBeFocused();
  expect(api.changes).toEqual([]);

  await page.getByLabel("Dirección de la aplicación").fill("https://tienda.acme.com/");
  await page.getByRole("button", { name: "Crear aplicación" }).dblclick();
  const dialog = secretDialog(page, "Tienda web");
  await expect(dialog).toContainText(firstSecret);
  await expect(dialog).toContainText("la memoria del panel");
  // Copying it goes first, also where the buttons are one above the other.
  const [copyButton, savedButton] = [dialog.getByRole("button", { name: "Copiar secreto" }), dialog.getByRole("button", { name: "Ya guardé el secreto" })];
  const [copyBox, savedBox] = [(await copyButton.boundingBox())!, (await savedButton.boundingBox())!];
  expect(copyBox.y < savedBox.y || copyBox.x < savedBox.x).toBe(true);
  await expect(dialog).not.toContainText("consola");
  await expectAccessible(page);
  expect(api.changes).toHaveLength(1);
  expect(api.changes[0]!.body).toEqual({ name: "Tienda web", type: "Web", url: "https://tienda.acme.com/" });
  await dialog.getByRole("button", { name: "Ya guardé el secreto" }).click();
  await expect(dialog).toBeHidden();

  await expect(page).toHaveURL(`/empresas/${acmeId}/aplicaciones/${createdId}`);
  await expect(heading(page, "Tienda web")).toBeFocused();
  const guide = section(page, "Conecta tu aplicación");
  await expect(guide).toContainText("app-k3m5q7s2u4w6y2a4c6e2g4i6");
  await expect(guide).toContainText('"Authority": "https://authcenter.example"');
  await expect(guide).toContainText("AddAuthCenterBff");
  await expect(guide).toContainText("<tu-secreto>");
  await expect(guide.getByRole("link", { name: /Desarrolladores/ })).toHaveAttribute("href", "/desarrolladores#dotnet");
  await expect(page.locator("body")).not.toContainText(firstSecret);
  // Nobody can enter yet, and it says how to try it.
  const closed = page.getByText("Todavía no puede entrar nadie. Las invitaciones aún no están disponibles: para probarla, elige «Cualquiera con cuenta» y guarda.");
  await expect(closed).toBeVisible();
  expect((await closed.boundingBox())!.y).toBeLessThan((await guide.boundingBox())!.y);
  await expect(page.getByText(/invitaciones/)).toHaveCount(1);
  await page.getByRole("button", { name: "Ir a «Quién entra»" }).click();
  await expect(page.getByRole("group", { name: "Quién entra" })).toBeFocused();
  await expect(page.getByRole("radio", { name: "Cualquiera con cuenta" })).toBeInViewport();
  // The whole journey of the library, and what another language needs.
  await expect(guide).toContainText("dotnet run --launch-profile https");
  await expect(guide).toContainText("logoutUrl");
  await expect(guide).toContainText("Si tu proyecto ya tiene un Program.cs");
  await expect(guide).toContainText("PHP o Node.js");
  await expect(guide).toContainText("https://authcenter.example/.well-known/openid-configuration");
  await expect(guide.getByRole("button", { name: "Copiar Dirección de descubrimiento" })).toBeVisible();
  await expectAccessible(page);

  await page.reload();
  await expect(heading(page, "Tienda web")).toBeVisible();
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await expect(page.locator("body")).not.toContainText(firstSecret);
  // Going back does not return to the form.
  await page.goBack();
  await expect(heading(page, "Acme")).toBeVisible();
  await expect(page.getByRole("link", { name: /Tienda web/ })).toBeVisible();
});

test("registers a browser application without secret", async ({ page }) => {
  const api = await open(page, new ApplicationsApi(), "/aplicaciones/nueva");
  await fillNew(page, "Catálogo", "En el navegador", "http://localhost:5173/app");
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await expect(heading(page, "Catálogo")).toBeFocused();
  await expect(page.getByRole("dialog")).toHaveCount(0);
  const guide = section(page, "Conecta tu aplicación");
  await expect(guide).toContainText('clientId: "app-k3m5q7s2u4w6y2a4c6e2g4i6"');
  // The address that was registered, not the one of the examples.
  await expect(guide).toContainText("redirectUri: `${location.origin}/app/callback`");
  await expect(guide).not.toContainText("secreto");
  await expect(guide.getByRole("link", { name: /Desarrolladores/ })).toHaveAttribute("href", "/desarrolladores#typescript");
  await expect(section(page, "Secreto")).toHaveCount(0);
  await expect(section(page, "Direcciones")).not.toContainText("Aviso de cierre de sesión");
  await expect(page.getByLabel("Sitios que se conectan")).toHaveValue("http://localhost:5173");
  await expectAccessible(page);

  // Another one, right after.
  await page.getByRole("link", { name: "Aplicaciones" }).first().click();
  await page.getByRole("link", { name: "Nueva aplicación" }).click();
  await expect(page.getByLabel("Nombre de la aplicación")).toHaveValue("");
  await fillNew(page, "Pedidos", "Web con servidor", "http://localhost:5000");
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await secretDialog(page, "Pedidos").getByRole("button", { name: "Ya guardé el secreto" }).click();
  // AuthCenter cannot reach the computer of whoever is developing.
  await expect(page.getByLabel("Aviso de cierre de sesión")).toHaveValue("");
  await page.goBack();
  await expect(page.getByRole("list", { name: "Aplicaciones" }).getByRole("link")).toHaveCount(2);
  expect(new Set(api.changes.map((change) => change.key)).size).toBe(2);
});

test("asks before leaving the secret unsaved", async ({ page }) => {
  await open(page, new ApplicationsApi());
  await page.getByRole("link", { name: "Nueva aplicación" }).click();
  await fillNew(page, "Tienda web", "Web con servidor", "https://tienda.acme.com");
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  const dialog = secretDialog(page, "Tienda web");
  await expect(dialog).toContainText(firstSecret);
  await page.keyboard.press("Escape");
  await page.keyboard.press("Escape");
  await expect(dialog).toBeVisible();

  // Reloading or closing the tab: the browser asks.
  let asked = 0;
  page.once("dialog", async (question) => { asked += 1; expect(question.type()).toBe("beforeunload"); await question.dismiss(); });
  await page.evaluate(() => { setTimeout(() => window.location.reload()); });
  await expect.poll(() => asked).toBe(1);
  await expect(dialog).toContainText(firstSecret);

  // The browser's back button: the panel asks.
  const question = page.getByRole("dialog", { name: "¿Salir sin guardar el secreto?" });
  for (const answer of ["Volver al secreto", "Salir sin guardarlo"]) {
    await page.goBack();
    await expect(question).toContainText("No podrás volver a verlo");
    await expectAccessible(page);
    await question.getByRole("button", { name: answer }).click();
    await expect(question).toBeHidden();
    if (answer === "Volver al secreto") await expect(dialog).toContainText(firstSecret);
  }
  await expect(heading(page, "Acme")).toBeVisible();
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await expect(page.getByRole("link", { name: /Tienda web/ })).toBeVisible();
});

test("a creation without an answer does not make a second one", async ({ page }) => {
  const api = await open(page, new ApplicationsApi(), "/aplicaciones/nueva");
  // It is the last one that fits: reaching the limit does not take away the form that brings its secret.
  api.maxApplications = 1;
  const keys: string[] = [];
  let lost = true;
  await page.route((url) => url.pathname.endsWith("/applications"), async (route) => {
    if (route.request().method() !== "POST") return route.fallback();
    const key = route.request().headers()["idempotency-key"]!;
    keys.push(key);
    if (!lost) return route.fallback();
    // Made by the server; its answer does not arrive.
    const { name } = route.request().postDataJSON() as { name: string };
    const made = shop({ id: createdId, name, people: 0, entry: "InviteOnly" });
    if (!api.answers.has(key)) {
      api.applications.push(made);
      api.answers.set(key, { application: { ...made, maxPeopleInTesting: 25 }, clientSecret: firstSecret });
    }
    return route.abort("connectionreset");
  });
  await fillNew(page, "Tienda web", "Web con servidor", "https://tienda.acme.com");
  const reads = api.reads.length;
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  // The list was read again, and it is there: the same request brings its secret.
  await expect(page.getByRole("alert")).toContainText("«Tienda web» sí se creó");
  await expect(page.getByRole("alert")).toContainText("Pulsa otra vez «Crear aplicación»");
  expect(api.reads.slice(reads)).toContain(`/api/organizations/${acmeId}/applications`);
  await expectAccessible(page);

  // Another name would be another application: not without knowing that the first one exists.
  await page.getByLabel("Nombre de la aplicación").fill("Tienda nueva");
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await expect(page.getByRole("alert")).toContainText("«Tienda web» sí se creó");
  await expect(page.getByRole("alert").getByRole("link", { name: "Abrir «Tienda web»" })).toBeVisible();
  expect(keys).toHaveLength(1);

  await page.getByLabel("Nombre de la aplicación").fill("Tienda web");
  lost = false;
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await expect(secretDialog(page, "Tienda web")).toContainText(firstSecret);
  expect(keys).toHaveLength(2);
  expect(keys[1]).toBe(keys[0]);
  expect(api.applications).toHaveLength(1);
});

const creations = (url: URL) => url.pathname.endsWith("/applications");

test("sends nothing else while the first creation may still be running", async ({ page }) => {
  const api = await open(page, new ApplicationsApi(), "/aplicaciones/nueva");
  const names: string[] = [];
  let answer: "gateway" | "running" | "server" = "gateway";
  await page.route(creations, async (route) => {
    if (route.request().method() !== "POST") return route.fallback();
    names.push((route.request().postDataJSON() as { name: string }).name);
    if (answer === "gateway") return route.fulfill({ status: 504, contentType: "text/html", body: "Gateway Timeout" });
    return answer === "running" ? json(route, refusal("IDEMPOTENCY_KEY_IN_PROGRESS"), 409) : route.fallback();
  });
  const name = page.getByLabel("Nombre de la aplicación");
  const create = page.getByRole("button", { name: "Crear aplicación" });
  await fillNew(page, "Uno", "Web con servidor", "https://uno.acme.com");
  for (const next of ["running", "server"] as const) {
    await create.click();
    await expect(page.getByRole("alert")).toBeVisible();
    await name.fill("Dos");
    await create.click();
    await expect(page.getByRole("alert")).toContainText("«Uno» todavía puede estar creándose");
    await expectAccessible(page);
    await page.getByRole("button", { name: "Volver a poner sus datos" }).click();
    await expect(name).toHaveValue("Uno");
    await expect(page.getByRole("alert")).toHaveCount(0);
    answer = next;
  }
  expect(names).toEqual(["Uno", "Uno"]);
  await create.click();
  await expect(secretDialog(page, "Uno")).toContainText(firstSecret);
  expect(api.applications.map((application) => application.name)).toEqual(["Uno"]);
});

test("asks before leaving while it is being created, and never brings anybody back", async ({ page }) => {
  const api = new ApplicationsApi();
  await open(page, api);
  await page.getByRole("link", { name: "Nueva aplicación" }).click();
  let release = () => undefined as void;
  const hold = () => { const held = new Promise<void>((resolve) => { release = resolve; }); return page.route(creations, async (route) => { if (route.request().method() === "POST") await held; return route.fallback(); }, { times: 1 }); };
  await hold();
  await fillNew(page, "Tienda web", "Web con servidor", "https://tienda.acme.com");
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  const question = page.getByRole("dialog", { name: "¿Salir mientras se crea la aplicación?" });
  const change = page.getByRole("link", { name: "Cambiar de empresa" });
  await change.click();
  await expect(question).toContainText("no verás su secreto");
  await expectAccessible(page);
  await question.getByRole("button", { name: "Esperar" }).click();
  await expect(question).toBeHidden();
  await page.goBack();
  await expect(question).toBeVisible();
  await question.getByRole("button", { name: "Esperar" }).click();
  await expect(page).toHaveURL(`/empresas/${acmeId}/aplicaciones/nueva`);

  // Whoever waits gets it, even with the question open.
  await change.click();
  await expect(question).toBeVisible();
  release();
  await expect(secretDialog(page, "Tienda web")).toContainText(firstSecret);
  await expect(question).toHaveCount(0);
  await secretDialog(page, "Tienda web").getByRole("button", { name: "Ya guardé el secreto" }).click();
  await page.goBack();
  await expect(heading(page, "Acme")).toBeVisible();

  // Whoever leaves stays where they went.
  await page.getByRole("link", { name: "Nueva aplicación" }).click();
  await hold();
  await fillNew(page, "Otra", "Web con servidor", "https://otra.acme.com");
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await change.click();
  await question.getByRole("button", { name: "Salir", exact: true }).click();
  await expect(heading(page, "Tus empresas")).toBeVisible();
  release();
  await expect.poll(() => api.applications.length).toBe(2);
  await page.waitForTimeout(500);
  await expect(heading(page, "Tus empresas")).toBeVisible();
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await page.getByRole("link", { name: /Acme/ }).click();
  await expect(page.getByRole("link", { name: /Otra/ })).toBeVisible();
});

test("explains a refusal when the form is still there", async ({ page }) => {
  await open(page, new ApplicationsApi(), "/aplicaciones/nueva");
  await fillNew(page, "Otra", "En el navegador", "https://otra.acme.com");
  // The limit was reached, and somebody made room before the list was read again.
  await page.route(creations, (route) => route.request().method() === "POST" ? json(route, refusal("APPLICATION_LIMIT_REACHED"), 409) : route.fallback(), { times: 1 });
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await expect(page.getByRole("alert")).toContainText("ya tiene el máximo de aplicaciones activas");
  await expect(page.getByLabel("Nombre de la aplicación")).toHaveValue("Otra");
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await expect(heading(page, "Otra")).toBeVisible();
});

test("a saving whose answer was lost is not blamed on somebody else", async ({ page }) => {
  const api = await open(page, new ApplicationsApi([shop()]), shopPath);
  for (const [button, name, path, change] of [
    ["Guardar cambios", "Nombre y quién entra", `/${shopId}`, { name: "Otra tienda", version: 5, connectionVersion: 10 }],
    ["Guardar direcciones", "Direcciones", "/connection", { postLogoutRedirectUris: ["https://tienda.acme.com/adios"], connectionVersion: 11 }]
  ] as const) {
    await page.route((url) => url.pathname.endsWith(path), async (route) => {
      if (route.request().method() !== "PUT") return route.fallback();
      Object.assign(api.applications[0]!, change);
      return route.abort("connectionreset");
    });
    if (path === "/connection") await page.getByLabel("Direcciones de salida").fill(" https://tienda.acme.com/adios\n");
    else await page.getByLabel("Nombre de la aplicación").fill("Otra tienda ");
    await page.getByRole("button", { name: button }).click();
    await expect(section(page, name).getByRole("alert")).toContainText("Revisa tu conexión");
    await page.unrouteAll({ behavior: "wait" });
    await api.install(page);
    await page.getByRole("button", { name: button }).click();
    await expect(section(page, name).getByRole("status")).toContainText("Guardado");
    await expect(page.getByRole("alert")).toHaveCount(0);
  }
});

test("a saving that arrived is recognized when the application is read again", async ({ page }) => {
  await page.clock.install();
  const api = await open(page, new ApplicationsApi([browserShop()]), shopPath);
  const access = section(page, "Nombre y quién entra");
  const connection = section(page, "Direcciones");
  const texts = { returns: "https://tienda.acme.com/callback\nhttps://tienda.acme.com/otra\n", sites: "https://Tienda.acme.com/\n" };
  let lost = 2;
  await page.route((url) => url.pathname.includes(shopId), async (route) => {
    if (route.request().method() !== "PUT" || !lost) return route.fallback();
    lost -= 1;
    if (route.request().url().endsWith("/connection")) Object.assign(api.applications[0]!, { redirectUris: texts.returns.trim().split("\n"), connectionVersion: 11 });
    else Object.assign(api.applications[0]!, { name: "Otra tienda", version: 5, connectionVersion: 10 });
    return route.abort("connectionreset");
  });
  await page.getByLabel("Nombre de la aplicación").fill("Otra tienda ");
  await page.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(access.getByRole("alert")).toContainText("Revisa tu conexión");
  await page.getByLabel("Direcciones de regreso").fill(texts.returns);
  await page.getByLabel("Sitios que se conectan").fill(texts.sites);
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(connection.getByRole("alert")).toContainText("Revisa tu conexión");

  // Back to the tab after a while.
  const reads = api.reads.length;
  await page.clock.fastForward("00:40");
  await page.evaluate(() => document.dispatchEvent(new Event("visibilitychange", { bubbles: true })));
  await expect.poll(() => api.reads.length).toBeGreaterThan(reads);
  await expect(heading(page, "Otra tienda")).toBeVisible();
  await expect(page.getByText("Alguien cambió")).toHaveCount(0);

  // It goes on from what is stored, with whatever else is written.
  await page.getByLabel("Direcciones de regreso").pressSequentially("https://tienda.acme.com/tercera\n");
  await expect(page.getByLabel("Direcciones de regreso")).toHaveValue(`${texts.returns}https://tienda.acme.com/tercera\n`);
  for (const [name, form] of [["Guardar cambios", access], ["Guardar direcciones", connection]] as const) {
    await page.getByRole("button", { name }).click();
    await expect(form.getByRole("status")).toContainText("Guardado");
  }
  expect(api.applications[0]).toMatchObject({ name: "Otra tienda", redirectUris: ["https://tienda.acme.com/callback", "https://tienda.acme.com/otra", "https://tienda.acme.com/tercera"], allowedOrigins: ["https://tienda.acme.com"] });
});

test("whoever stopped administering is told why nothing was saved, even without changes", async ({ page }) => {
  const api = await open(page, new ApplicationsApi([shop()]), shopPath);
  await expect(page.getByRole("button", { name: "Guardar cambios" })).toBeVisible();
  api.role = "Reader";
  await page.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(section(page, "Quién entra").getByRole("alert")).toContainText("Ya no administras esta empresa");
});

/** The answer of a request waits until it is released. */
async function hold(page: Page, path: string): Promise<() => void> {
  let release = () => undefined as void;
  const held = new Promise<void>((resolve) => { release = resolve; });
  await page.route((url) => url.pathname.endsWith(path), async (route) => {
    if (route.request().method() === "POST") await held;
    return route.fallback();
  });
  return release;
}

test("asks before leaving while the secret is being changed", async ({ page }) => {
  const api = await open(page, new ApplicationsApi([shop()]));
  await page.getByRole("link", { name: /Tienda web/ }).click();
  // Whoever leaves before, while the password is being checked, changes nothing.
  const checked = await hold(page, "/reauth/password");
  await page.getByRole("button", { name: "Cambiar el secreto" }).click();
  await confirmIdentity(page, "Cambiar el secreto de Tienda web", "Cambiar el secreto");
  await expect(page.getByRole("button", { name: "Verificando…" })).toBeVisible();
  await page.goBack();
  await expect(heading(page, "Acme")).toBeVisible();
  const proved = page.waitForResponse((response) => response.url().endsWith("/reauth/password"));
  checked();
  await proved;
  await page.waitForTimeout(300);
  expect(api.changes).toEqual([]);

  await page.getByRole("link", { name: /Tienda web/ }).click();
  const release = await hold(page, "/rotate-secret");
  const asked = page.waitForRequest((request) => request.url().endsWith("/rotate-secret"));
  await page.getByRole("button", { name: "Cambiar el secreto" }).click();
  await confirmIdentity(page, "Cambiar el secreto de Tienda web", "Cambiar el secreto");
  await asked;
  // The page starts to guard the way out once it has drawn what it sent.
  await page.evaluate(() => new Promise((drawn) => { requestAnimationFrame(() => { setTimeout(drawn); }); }));
  await page.goBack();
  const question = page.getByRole("dialog", { name: "¿Salir mientras se cambia el secreto?" });
  await expect(question).toContainText("quizá no veas el nuevo");
  await expectAccessible(page);
  await question.getByRole("button", { name: "Esperar" }).click();
  await expect(page).toHaveURL(`/empresas/${acmeId}${shopPath}`);
  release();
  await expect(secretDialog(page, "Tienda web")).toContainText(secondSecret);
  await expect(question).toHaveCount(0);
});

test("quick steps back leave the address of the page on screen", async ({ page }) => {
  await open(page, new ApplicationsApi([shop()]));
  await page.getByRole("link", { name: /Tienda web/ }).click();
  const url = `/empresas/${acmeId}${shopPath}`;
  await expect(page).toHaveURL(url);
  await page.getByRole("button", { name: "Cambiar el secreto" }).click();
  await confirmIdentity(page, "Cambiar el secreto de Tienda web", "Cambiar el secreto");
  await expect(secretDialog(page, "Tienda web")).toContainText(secondSecret);
  const question = page.getByRole("dialog", { name: "¿Salir sin guardar el secreto?" });
  // The second one would leave the panel: the browser asks, and forgets the step that was bringing the page back.
  for (let times = 0; times < 5; times += 1) {
    await page.evaluate(() => { window.history.back(); setTimeout(() => window.history.back()); });
    await question.getByRole("button", { name: "Volver al secreto" }).click();
    await expect(page).toHaveURL(url);
    await page.waitForTimeout(300);
    await expect(page).toHaveURL(url);
    await expect(secretDialog(page, "Tienda web")).toContainText(secondSecret);
  }
  await secretDialog(page, "Tienda web").getByRole("button", { name: "Ya guardé el secreto" }).click();
  await page.goBack();
  await expect(heading(page, "Acme")).toBeVisible();
});

test("the skip link does not open a way out of a creation", async ({ page }) => {
  await open(page, new ApplicationsApi());
  await page.getByRole("link", { name: "Nueva aplicación" }).click();
  await page.getByRole("link", { name: "Saltar al contenido" }).focus();
  await page.keyboard.press("Enter");
  await expect(page.locator("#main-content")).toBeFocused();
  await expect(page).toHaveURL(`/empresas/${acmeId}/aplicaciones/nueva`);
  await hold(page, "/applications");
  await fillNew(page, "Tienda web", "Web con servidor", "https://tienda.acme.com");
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await page.goBack();
  await expect(page.getByRole("dialog", { name: "¿Salir mientras se crea la aplicación?" })).toBeVisible();
});

test("an expired session goes to the sign-in without asking during a creation", async ({ page }) => {
  const api = await open(page, new ApplicationsApi(), "/aplicaciones/nueva");
  const questions: string[] = [];
  page.on("dialog", async (question) => { questions.push(question.type()); await question.dismiss(); });
  await fillNew(page, "Tienda web", "Web con servidor", "https://tienda.acme.com");
  await page.route((url) => url.pathname.endsWith("/applications"), (route) => json(route, refusal("UNAUTHORIZED"), 401));
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await expect(page).toHaveURL(/\/login\?application=AUTHCENTER_ORGANIZATIONS/);
  expect(questions).toEqual([]);
  expect(api.logins).toBe(1);
});

test("an expired session does not take the secret away, and signing in is possible afterwards", async ({ page }) => {
  await page.clock.install();
  const api = await open(page, new ApplicationsApi([shop()]), shopPath);
  await page.getByRole("button", { name: "Cambiar el secreto" }).click();
  await confirmIdentity(page, "Cambiar el secreto de Tienda web", "Cambiar el secreto");
  const dialog = secretDialog(page, "Tienda web");
  await expect(dialog).toContainText(secondSecret);
  const questions: string[] = [];
  page.on("dialog", async (question) => { questions.push(question.type()); await question.dismiss(); });
  await page.route((url) => url.pathname.startsWith("/api/organizations"), (route) => json(route, refusal("UNAUTHORIZED"), 401));
  // Back from the place where it was saved.
  await page.clock.fastForward("00:40");
  await page.evaluate(() => document.dispatchEvent(new Event("visibilitychange", { bubbles: true })));
  await expect.poll(() => questions.length).toBeGreaterThan(0);
  await expect(dialog).toContainText(secondSecret);
  expect(api.logins).toBe(0);
  await dialog.getByRole("button", { name: "Ya guardé el secreto" }).click();
  await page.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(page).toHaveURL(/\/login\?application=AUTHCENTER_ORGANIZATIONS/);
});

test("whoever knows of the first one may create another", async ({ page }) => {
  const api = await open(page, new ApplicationsApi(), "/aplicaciones/nueva");
  const names: string[] = [];
  let unreadable = false;
  await page.route((url) => url.pathname.endsWith("/applications"), async (route) => {
    if (route.request().method() !== "POST") return unreadable ? json(route, refusal("INTERNAL_ERROR"), 500) : route.fallback();
    const { name } = route.request().postDataJSON() as { name: string };
    names.push(name);
    if (name !== "Uno") return route.fallback();
    return route.abort("connectionreset");
  });
  await fillNew(page, "Uno", "Web con servidor", "https://uno.acme.com");
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await expect(page.getByRole("alert")).toContainText("Revisa tu conexión");

  await page.getByLabel("Nombre de la aplicación").fill("Dos");
  unreadable = true;
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await expect(page.getByRole("alert")).toContainText("No pudimos comprobar si «Uno» ya se creó", { timeout: 10_000 });
  expect(names).toEqual(["Uno"]);
  unreadable = false;
  api.applications.push(shop({ id: shopId, name: "Uno" }));
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await expect(page.getByRole("alert")).toContainText("«Uno» sí se creó");
  expect(names).toEqual(["Uno"]);
  // Asked again, knowing it.
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await expect(secretDialog(page, "Dos")).toBeVisible();
  expect(names).toEqual(["Uno", "Dos"]);
});

test("opens the application to anyone and explains the limit", async ({ page }) => {
  const api = await open(page, new ApplicationsApi([shop({ entry: "InviteOnly", people: 0 })]), shopPath);
  const access = section(page, "Nombre y quién entra");
  await expect(access.getByRole("radio", { name: "Sólo con invitación" })).toBeChecked();
  const closed = page.getByText("Todavía no puede entrar nadie.");
  await expect(closed).toBeVisible();
  await access.getByRole("radio", { name: "Cualquiera con cuenta" }).check();
  await expect(access).toContainText("hasta 25 personas mientras esté en pruebas");
  await access.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(access.getByRole("status")).toBeFocused();
  await expect(access.getByRole("status")).toContainText("Guardado");
  await expect(closed).toHaveCount(0);
  expect(api.changes[0]).toMatchObject({ method: "PUT", path: `/api/organizations/${acmeId}/applications/${shopId}`, body: { name: "Tienda web", entry: "Open", version: 4 } });

  // The next change goes with the versions that the last answer brought.
  await access.getByLabel("Nombre de la aplicación").fill("Tienda de Acme");
  await expect(access.getByRole("status")).toHaveCount(0);
  await access.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(heading(page, "Tienda de Acme")).toBeVisible();
  expect(api.changes[1]!.body).toEqual({ name: "Tienda de Acme", entry: "Open", version: 5 });
  await page.getByLabel("Direcciones de salida").fill("https://tienda.acme.com/adios");
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(section(page, "Direcciones").getByRole("status")).toContainText("Guardado");
  expect(api.changes[2]!.body).toMatchObject({ version: 11, postLogoutRedirectUris: ["https://tienda.acme.com/adios"], redirectUris: ["https://tienda.acme.com/signin-authcenter"] });
  await expectAccessible(page);

  await access.getByLabel("Nombre de la aplicación").fill("A");
  await access.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(access.locator(".field-error")).toContainText("Usa de 2 a 100 caracteres");
  expect(api.changes).toHaveLength(3);

  // When it is full, nobody else enters.
  api.applications[0]!.people = 25;
  await page.reload();
  await expect(access).toContainText("Ya entraron 25 de 25 personas");
  await expect(access).toContainText("nadie más puede entrar");
  await expectAccessible(page);
});

test("edits the addresses and explains which one is wrong", async ({ page }) => {
  const api = await open(page, new ApplicationsApi([shop()]), shopPath);
  const returns = page.getByLabel("Direcciones de regreso");
  const connection = section(page, "Direcciones");
  const save = page.getByRole("button", { name: "Guardar direcciones" });
  await returns.fill("");
  await save.click();
  await expect(connection.locator(".field-error")).toHaveText("Escribe al menos una: sin ella nadie puede entrar.");
  await expect(returns).toBeFocused();

  await returns.fill("https://tienda.acme.com/entrar\nhttp://tienda.acme.com/entrar\nhttps://tienda.acme.com/#inicio");
  await page.getByLabel("Aviso de cierre de sesión").fill("https://192.168.1.10/salir");
  await save.click();
  const wrong = connection.locator(".field-error");
  await expect(wrong).toHaveCount(2);
  await expect(wrong.nth(0)).toContainText("«http://tienda.acme.com/entrar»: debe empezar por https://");
  await expect(wrong.nth(0)).toContainText("«https://tienda.acme.com/#inicio»: no puede llevar #");
  await expect(wrong.nth(0)).not.toContainText("com/entrar\nhttps");
  await expect(wrong.nth(1)).toContainText("AuthCenter no puede llegar");
  await expect(returns).toHaveAttribute("aria-invalid", "true");
  await expectAccessible(page);
  expect(api.changes).toEqual([]);

  // Twenty addresses, with blank lines and one twice.
  const many = Array.from({ length: 20 }, (_, index) => `https://sucursal-${index + 1}.tiendas.acme.com/una/ruta/muy/larga/para/entrar/signin-authcenter`);
  await returns.fill([` ${many[0]} `, "", ...many].join("\n"));
  await page.getByLabel("Aviso de cierre de sesión").fill("");
  await save.click();
  await expect(connection.getByRole("status")).toContainText("Guardado");
  expect(api.changes[0]).toMatchObject({ method: "PUT", path: `/api/organizations/${acmeId}/applications/${shopId}/connection`, body: { redirectUris: many, allowedOrigins: [], backchannelLogoutUri: null, version: 9 } });
  await expect(returns).toHaveValue(many.join("\n"));
  await expectAccessible(page);
  await returns.fill([...many, "https://otra.acme.com/entrar"].join("\n"));
  await save.click();
  await expect(wrong).toContainText("Caben 20 como máximo y hay 21");

  // What only the server knows to refuse is told in its place too, without its text.
  await page.route((url) => url.pathname.endsWith("/connection"), (route) => json(route, refusal("VALIDATION_FAILED", [
    "'https://ñ-.com/x' must be an address with HTTPS, or HTTP on localhost, without user info, fragment, surrounding spaces or control characters.",
    "The back-channel logout URI must use HTTPS on a public host, without user info or fragment, and have at most 500 characters."
  ]), 400));
  await returns.fill("https://ñ-.com/x");
  await save.click();
  await expect(wrong).toHaveCount(2);
  await expect(wrong.nth(0)).toContainText("«https://ñ-.com/x»");
  await expect(returns).toBeFocused();
  await expect(page.locator("main")).not.toContainText(/must|English/);
});

test("does not overwrite what another administrator changed", async ({ page }) => {
  const api = await open(page, new ApplicationsApi([shop()]), shopPath);
  const returns = page.getByLabel("Direcciones de regreso");
  const connection = section(page, "Direcciones");
  await returns.fill("https://tienda.acme.com/mia");
  Object.assign(api.applications[0]!, { redirectUris: ["https://tienda.acme.com/suya"], connectionVersion: 10 });
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(connection.getByRole("alert")).toContainText("Alguien cambió las direcciones");
  await expect(returns).toHaveValue("https://tienda.acme.com/mia");
  await expect(page.getByRole("button", { name: "Guardar direcciones" })).toBeDisabled();
  await expectAccessible(page);
  // Spaces are not a change to protect: the name of the other administrator takes their place.
  await page.getByLabel("Nombre de la aplicación").fill("Tienda web  ");
  Object.assign(api.applications[0]!, { name: "Tienda suya", version: 5 });
  await page.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(page.getByLabel("Nombre de la aplicación")).toHaveValue("Tienda suya");
  await expect(section(page, "Nombre y quién entra").getByRole("alert")).toContainText("Alguien cambió la aplicación mientras tanto");
  // The errors of what was written go with it.
  await connection.getByRole("button", { name: "Cargar lo actual" }).click();
  await returns.fill("tienda");
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(connection.locator(".field-error")).toHaveCount(1);
  Object.assign(api.applications[0]!, { redirectUris: ["https://tienda.acme.com/suya"], postLogoutRedirectUris: [], connectionVersion: 11 });
  await page.getByLabel("Nombre de la aplicación").fill("Otra");
  await page.getByRole("button", { name: "Guardar cambios" }).click();
  await connection.getByRole("button", { name: "Cargar lo actual" }).click();
  await expect(connection.getByRole("alert")).toHaveCount(0);
  await expect(connection.locator(".field-error")).toHaveCount(0);
  await expect(returns).toBeFocused();
  await expect(returns).toHaveValue("https://tienda.acme.com/suya");
  await returns.fill("https://tienda.acme.com/suya\nhttps://tienda.acme.com/mia");
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(connection.getByRole("status")).toContainText("Guardado");
  expect(api.applications[0]!.redirectUris).toEqual(["https://tienda.acme.com/suya", "https://tienda.acme.com/mia"]);
});

test("saving the name keeps the addresses that are being edited", async ({ page }) => {
  const api = await open(page, new ApplicationsApi([shop()]), shopPath);
  await page.getByLabel("Direcciones de regreso").fill("https://tienda.acme.com/mia");
  await page.getByLabel("Nombre de la aplicación").fill("Otra tienda");
  await page.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(heading(page, "Otra tienda")).toBeVisible();
  await expect(page.getByLabel("Direcciones de regreso")).toHaveValue("https://tienda.acme.com/mia");
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(section(page, "Direcciones").getByRole("status")).toContainText("Guardado");
  expect(api.changes[1]!.body).toMatchObject({ redirectUris: ["https://tienda.acme.com/mia"], version: 10 });
});

test("rotates the secret and deactivates after confirming the identity", async ({ page }) => {
  const api = await open(page, new ApplicationsApi([shop()]), shopPath);
  const rotate = page.getByRole("button", { name: "Cambiar el secreto" });
  await rotate.click();
  await expect(page.getByRole("dialog", { name: "Cambiar el secreto de Tienda web" })).toContainText("El actual deja de funcionar");
  await expectAccessible(page);
  await confirmIdentity(page, "Cambiar el secreto de Tienda web", "Cambiar el secreto");
  await expect(secretDialog(page, "Tienda web")).toContainText(secondSecret);
  await secretDialog(page, "Tienda web").getByRole("button", { name: "Ya guardé el secreto" }).click();
  await expect(rotate).toBeFocused();
  expect(api.changes[0]).toMatchObject({ method: "POST", path: `/api/organizations/${acmeId}/applications/${shopId}/rotate-secret`, proof: "single-use-proof" });

  // The new secret advanced the version of the connection.
  await page.getByLabel("Direcciones de salida").fill("");
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(section(page, "Direcciones").getByRole("status")).toContainText("Guardado");
  expect(api.changes[1]!.body).toMatchObject({ version: 10, postLogoutRedirectUris: [] });

  await page.getByRole("button", { name: "Desactivar" }).click();
  await expect(page.getByRole("dialog", { name: "Desactivar Tienda web" })).toContainText("Nadie podrá entrar");
  await confirmIdentity(page, "Desactivar Tienda web", "Desactivar");
  const off = page.getByRole("status").filter({ hasText: "Esta aplicación está desactivada" });
  await expect(off).toBeFocused();
  await expect(page.getByRole("button", { name: "Desactivar" })).toHaveCount(0);
  await expectAccessible(page);
  expect(api.purposes).toEqual(["organization.application.rotate-secret", "organization.application.deactivate"]);

  await page.getByRole("button", { name: "Reactivar" }).click();
  await expect(page.getByRole("status").filter({ hasText: "Vuelve a funcionar" })).toBeFocused();
  await expect(page.getByText("Esta aplicación está desactivada")).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Desactivar" })).toBeVisible();
  expect(api.changes.at(-1)).toMatchObject({ method: "POST", path: `/api/organizations/${acmeId}/applications/${shopId}/activate` });
});

test("a new secret whose answer is lost is not taken for the old one", async ({ page }) => {
  const api = await open(page, new ApplicationsApi([shop()]), shopPath);
  await page.route((url) => url.pathname.endsWith("/rotate-secret"), (route) => route.abort("connectionreset"), { times: 1 });
  await page.getByRole("button", { name: "Cambiar el secreto" }).click();
  await confirmIdentity(page, "Cambiar el secreto de Tienda web", "Cambiar el secreto");
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await expect(section(page, "Secreto").getByRole("alert")).toContainText("puede que el anterior ya no funcione");
  await page.getByRole("button", { name: "Cambiar el secreto" }).click();
  await confirmIdentity(page, "Cambiar el secreto de Tienda web", "Cambiar el secreto");
  await expect(secretDialog(page, "Tienda web")).toContainText(secondSecret);
  expect(api.changes).toHaveLength(1);
});

test("the limit of changes is explained and leaves everything as it was", async ({ page }) => {
  const api = await open(page, new ApplicationsApi([shop()]), shopPath);
  await page.route((url) => url.pathname.startsWith(`/api/organizations/${acmeId}/applications/${shopId}`),
    (route) => route.request().method() === "GET" ? route.fallback() : json(route, refusal("RATE_LIMIT_EXCEEDED"), 429));
  const limited = "Llegaste al límite de intentos. Vuelve a intentarlo más tarde.";

  await page.getByLabel("Nombre de la aplicación").fill("Tienda nueva");
  await page.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(page.getByRole("alert")).toHaveText(limited);
  await expect(page.getByLabel("Nombre de la aplicación")).toHaveValue("Tienda nueva");

  // Nothing says that the secret may have changed.
  await page.getByRole("button", { name: "Cambiar el secreto" }).click();
  await confirmIdentity(page, "Cambiar el secreto de Tienda web", "Cambiar el secreto");
  await expect(page.getByRole("dialog").getByRole("alert")).toHaveText(limited);
  await expect(section(page, "Secreto").getByText("puede que el anterior ya no funcione")).toHaveCount(0);
  expect(api.changes).toHaveLength(0);
});

test("the limit of changes does not hide that the secret may have changed", async ({ page }) => {
  await open(page, new ApplicationsApi([shop()]), shopPath);
  let answer: (route: Route) => Promise<void> = (route) => route.abort();
  await page.route((url) => url.pathname.endsWith(`/applications/${shopId}/rotate-secret`), (route) => answer(route));
  const warning = section(page, "Secreto").getByText("puede que el anterior ya no funcione");

  await page.getByRole("button", { name: "Cambiar el secreto" }).click();
  await confirmIdentity(page, "Cambiar el secreto de Tienda web", "Cambiar el secreto");
  await expect(warning).toBeVisible();

  answer = (route) => json(route, refusal("RATE_LIMIT_EXCEEDED"), 429);
  await page.getByRole("button", { name: "Cambiar el secreto" }).click();
  await confirmIdentity(page, "Cambiar el secreto de Tienda web", "Cambiar el secreto");
  await expect(page.getByRole("dialog").getByRole("alert")).toHaveText("Llegaste al límite de intentos. Vuelve a intentarlo más tarde.");
  await page.getByRole("dialog").getByRole("button", { name: "Cancelar" }).click();
  await expect(warning).toBeVisible();
});

test("whoever stopped administering is told why the secret did not change", async ({ page }) => {
  const api = await open(page, new ApplicationsApi([shop()]), shopPath);
  await page.getByRole("button", { name: "Cambiar el secreto" }).click();
  api.role = "Reader";
  await confirmIdentity(page, "Cambiar el secreto de Tienda web", "Cambiar el secreto");
  const reason = page.getByRole("alert").filter({ hasText: "Ya no administras esta empresa" });
  await expect(reason).toBeFocused();
  await expect(reason).toBeInViewport();
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await expect(section(page, "Secreto")).toHaveCount(0);
});

test("copies a value, and leaves it selected without permission", async ({ page, context }) => {
  await context.grantPermissions(["clipboard-read", "clipboard-write"], { origin: "http://127.0.0.1:5175" });
  await open(page, new ApplicationsApi([shop()]), shopPath);
  const copy = page.getByRole("button", { name: "Copiar Identificador" });
  await copy.focus();
  await page.keyboard.press("Enter");
  await expect(section(page, "Conecta tu aplicación").getByRole("status")).toContainText("Copiado");
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe("app-k3m5q7s2u4w6y2a4c6e2g4i6");
  // The program is the one of the developers page, which compiles, without its example of an API.
  const developers = readFileSync(new URL("../../AuthCenter.Api/wwwroot/desarrolladores.html", import.meta.url), "utf8");
  const published = await page.evaluate((html) => new DOMParser().parseFromString(html, "text/html").querySelector("#dotnet-program")!.textContent, developers);
  await page.getByRole("button", { name: "Copiar Program.cs" }).click();
  await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toBe(published.replace(/app\.MapGet\("\/api\/me"[^;]*;\n/, ""));
  // The code goes without the secret.
  await page.getByRole("button", { name: "Copiar Comandos del secreto" }).click();
  await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toContain('"<tu-secreto>"');
  await page.getByRole("button", { name: "Copiar appsettings.json" }).click();
  await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toContain('"ClientId": "app-k3m5q7s2u4w6y2a4c6e2g4i6"');
  expect(await page.evaluate(() => navigator.clipboard.readText())).not.toContain("secreto");

  await page.evaluate(() => { navigator.clipboard.writeText = () => Promise.reject(new DOMException("No", "NotAllowedError")); });
  const selected = () => page.evaluate(() => window.getSelection()?.toString());
  await copy.click();
  await expect(section(page, "Conecta tu aplicación").getByRole("status")).toContainText("Ctrl+C");
  expect(await selected()).toBe("app-k3m5q7s2u4w6y2a4c6e2g4i6");
  await page.getByRole("button", { name: "Cambiar el secreto" }).click();
  await confirmIdentity(page, "Cambiar el secreto de Tienda web", "Cambiar el secreto");
  await page.getByRole("button", { name: "Copiar secreto" }).click();
  await expect(secretDialog(page, "Tienda web").getByRole("alert")).toBeVisible();
  expect(await selected()).toBe(secondSecret);
});

test("a reader sees the connection without controls", async ({ page }) => {
  const api = new ApplicationsApi([shop({ entry: "InviteOnly", isActive: false })]);
  api.role = "Reader";
  await open(page, api);
  await expect(page.getByRole("link", { name: /Tienda web/ })).toBeVisible();
  await expect(page.getByRole("link", { name: "Nueva aplicación" })).toHaveCount(0);
  // The limit has nothing to do with it.
  await expect(page.locator("main")).not.toContainText("máximo");
  await expectAccessible(page);

  await page.getByRole("link", { name: /Tienda web/ }).click();
  await expect(section(page, "Direcciones")).toContainText("https://tienda.acme.com/signin-authcenter");
  await expect(section(page, "Direcciones")).toContainText("https://tienda.acme.com/auth/backchannel-logout");
  await expect(section(page, "Quién entra")).toContainText("Sólo con invitación");
  await expect(section(page, "Conecta tu aplicación")).toContainText("app-k3m5q7s2u4w6y2a4c6e2g4i6");
  await expect(page.locator("main").locator("input, textarea, select")).toHaveCount(0);
  for (const button of await page.locator("main").getByRole("button").all()) await expect(button).toHaveText(/^Copiar/);
  await expectAccessible(page);

  await page.goto(`/empresas/${acmeId}/aplicaciones/nueva`);
  await expect(page.getByText("Sólo quien administra la empresa puede crear aplicaciones.")).toBeVisible();
  await expect(page.getByRole("button", { name: "Crear aplicación" })).toHaveCount(0);
  await expectAccessible(page);
});

test("a suspended organization cannot change its applications", async ({ page }) => {
  const api = await open(page, new ApplicationsApi([shop()]), shopPath);
  await page.getByLabel("Direcciones de salida").fill("");
  // Suspended while the page was open.
  api.status = "Suspended";
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(section(page, "Direcciones").getByRole("alert")).toContainText("la empresa está suspendida");
  await expect(page.getByText("Impago")).toBeVisible();
  await expect(page.locator("main").locator("input, textarea")).toHaveCount(0);
  await expect(page.getByRole("button", { name: /Cambiar el secreto|Desactivar|Guardar/ })).toHaveCount(0);
  await expectAccessible(page);
  await page.goto(`/empresas/${acmeId}/aplicaciones/nueva`);
  await expect(page.getByText("Mientras la empresa esté suspendida no se pueden crear aplicaciones.")).toBeVisible();
  await page.goto(`/empresas/${acmeId}`);
  await expect(page.getByRole("link", { name: /Tienda web/ })).toBeVisible();
  await expect(page.getByRole("link", { name: "Nueva aplicación" })).toHaveCount(0);
  await expect(page.locator("main")).not.toContainText("máximo");
});

test("explains why another application cannot be created", async ({ page }) => {
  const api = new ApplicationsApi(Array.from({ length: 10 }, (_, index) => shop({ id: index ? `7070707${index}-7070-4070-8070-707070707070` : shopId, name: `Tienda ${index}` })));
  api.applications.push(shop({ id: createdId, name: "Vieja", isActive: false }));
  await open(page, api);
  const reason = /máximo de aplicaciones activas \(10\)/;
  await expect(page.getByText(reason)).toBeVisible();
  await expect(page.getByRole("link", { name: "Nueva aplicación" })).toHaveCount(0);
  await expectAccessible(page);
  await page.goto(`/empresas/${acmeId}/aplicaciones/nueva`);
  await expect(page.getByText(reason)).toBeVisible();
  await expect(page.getByRole("button", { name: "Crear aplicación" })).toHaveCount(0);
  await expectAccessible(page);

  // Turning one on counts too.
  await page.goto(`/empresas/${acmeId}/aplicaciones/${createdId}`);
  await page.getByRole("button", { name: "Reactivar" }).click();
  await expect(page.getByRole("alert")).toContainText("ya tiene el máximo de aplicaciones activas");
  // And one that is turned off leaves its place.
  await page.goto(`/empresas/${acmeId}${shopPath}`);
  await page.getByRole("button", { name: "Desactivar" }).click();
  await confirmIdentity(page, "Desactivar Tienda 0", "Desactivar");
  await page.getByRole("link", { name: "Aplicaciones" }).first().click();
  await expect(page.getByRole("link", { name: "Nueva aplicación" })).toBeVisible();
});

test("does not blame the limit when the person stopped administering or the organization was suspended", async ({ page }) => {
  const api = await open(page, new ApplicationsApi([shop()]), "/equipo");
  await page.route((url) => url.pathname.endsWith("/members"), (route) => json(route, []));
  await expect(page.getByRole("link", { name: "Aplicaciones" })).toBeVisible();
  api.role = "Reader";
  await page.getByRole("link", { name: "Aplicaciones" }).click();
  await expect(page.getByRole("link", { name: /Tienda web/ })).toBeVisible();
  await expect(page.getByRole("link", { name: "Nueva aplicación" })).toHaveCount(0);
  await expect(page.locator("main")).not.toContainText("máximo");
  await expect(page.getByRole("button", { name: "Cerrar la empresa" })).toHaveCount(0);
});

test("the limit reached while the form was open is explained instead of it", async ({ page }) => {
  const api = await open(page, new ApplicationsApi([shop()]), "/aplicaciones/nueva");
  await fillNew(page, "Otra", "En el navegador", "https://otra.acme.com");
  api.maxApplications = 1;
  await page.getByRole("button", { name: "Crear aplicación" }).click();
  await expect(page.getByText(/máximo de aplicaciones activas \(1\)/)).toBeVisible();
  await expect(page.getByRole("button", { name: "Crear aplicación" })).toHaveCount(0);
});

test("says it when the application or the membership is not there", async ({ page }) => {
  const api = await open(page, new ApplicationsApi([shop()]), `/aplicaciones/${createdId}`);
  await expect(page.getByRole("heading", { name: "No encontramos esta aplicación" })).toBeVisible();
  await expectAccessible(page);
  const reads = api.reads.length;
  await page.goto(`/empresas/${acmeId}/aplicaciones/otra`);
  await expect(page.getByRole("heading", { name: "No encontramos esta aplicación" })).toBeVisible();
  expect(api.reads.slice(reads).filter((path) => path.includes("otra"))).toEqual([]);

  await page.getByRole("link", { name: "Ver las aplicaciones" }).click();
  await page.getByRole("link", { name: /Tienda web/ }).click();
  await page.getByLabel("Direcciones de salida").fill("");
  api.member = false;
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(page.getByRole("heading", { name: "No encontramos esta empresa" })).toBeVisible();
  await expect(page.getByText("Tienda web")).toHaveCount(0);
  expect(api.logins).toBe(0);
});
