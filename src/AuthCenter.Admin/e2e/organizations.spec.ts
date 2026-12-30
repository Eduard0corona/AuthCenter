import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Locator, type Page } from "@playwright/test";
import { json, mockStepUp, routeOnce } from "./support";

// The organizations panel is its own build, served by its own development server.
test.use({ baseURL: "http://127.0.0.1:5175" });

const me = "a0a0a0a0-a0a0-4a0a-8a0a-a0a0a0a0a0a0";
const eva = "e0e0e0e0-e0e0-4e0e-8e0e-e0e0e0e0e0e0";
const leo = "10101010-1010-4010-8010-101010101010";
const acmeId = "c1c1c1c1-c1c1-4c1c-8c1c-c1c1c1c1c1c1";
const birchId = "b1b1b1b1-b1b1-4b1b-8b1b-b1b1b1b1b1b1";

type Role = "Administrator" | "Reader";
interface MockMember { userId: string; fullName: string; email: string; role: Role; isActive: boolean; canOpenPanel: boolean; joinedAt: string; version: number }
interface MockOrganization { id: string; name: string; status: "Active" | "Suspended"; statusReason: string | null; members: MockMember[] }

function member(userId: string, fullName: string, role: Role, isActive = true, canOpenPanel = isActive): MockMember {
  return { userId, fullName, email: `${fullName.split(" ")[0]!.toLowerCase()}@acme.test`, role, isActive, canOpenPanel, joinedAt: "2026-12-20T10:00:00Z", version: 7 };
}

function organization(id: string, name: string, members: MockMember[], changes: Partial<MockOrganization> = {}): MockOrganization {
  return { id, name, status: "Active", statusReason: null, members, ...changes };
}

const team = (myRole: Role = "Administrator") => [member(me, "Ana Ruiz", myRole), member(eva, "Eva Soto", "Administrator"), member(leo, "Leo Paz", "Reader")];

function refusal(errorCode: string) {
  return { success: false, errorCode, message: `English text of ${errorCode}.`, details: [], traceId: "trace-7" };
}

/** The API of the panel over the organizations of the signed-in person, as the server answers it. */
class PanelApi {
  organizations: MockOrganization[] = [];
  creationBlockedCode: string | null = null;
  terms = { termsVersion: "2026-12" as string | null, termsUrl: "https://authcenter.test/terminos" as string | null, dataProcessingUrl: "https://authcenter.test/datos" as string | null };
  readonly purposes: string[] = [];
  /** Method, path, body, proof and idempotency key of every change. */
  readonly changes: { method: string; path: string; body: unknown; proof: string | undefined; key: string | undefined }[] = [];
  readonly reads: string[] = [];
  logins = 0;

  async install(page: Page, applications = ["AUTHCENTER_ORGANIZATIONS"]) {
    await page.route("**/ui-api/session", (route) => json(route, {
      user: { id: me, name: "Ana Ruiz", email: "ana@acme.test", applications, roles: [], permissions: [] },
      csrfToken: "e2e-csrf"
    }));
    await mockStepUp(page, (purpose) => this.purposes.push(purpose));
    await page.route((url) => url.pathname === "/login", async (route) => {
      this.logins += 1;
      await route.fulfill({ status: 200, contentType: "text/html", body: "<!doctype html><title>Login</title><h1>Hosted login</h1>" });
    });
    await page.route((url) => url.pathname.startsWith("/api/organizations"), async (route) => {
      const request = route.request();
      const path = new URL(request.url()).pathname;
      const method = request.method();
      const [, , , organizationId, area, userId] = path.split("/");
      if (method === "GET") this.reads.push(path);
      else this.changes.push({ method, path, body: request.postDataJSON() as unknown, proof: request.headers()["x-authcenter-reauthentication"], key: request.headers()["idempotency-key"] });
      if (!organizationId) return method === "POST" ? this.create(route) : json(route, this.home());

      const target = this.organizations.find((item) => item.id === organizationId);
      const mine = target?.members.find((item) => item.userId === me);
      if (!target || !mine) return json(route, refusal("ORGANIZATION_NOT_FOUND"), 404);
      if (method === "GET" && area === "applications") return json(route, { applications: [], maxPeopleInTesting: 25, maxApplicationsIncludingInactive: 50, canCreate: mine.role === "Administrator" && target.status === "Active" });
      if (method === "GET" && area === "invitations") return json(route, []);
      if (method === "GET") return json(route, area === "members" ? target.members : this.describe(target, mine.role));
      if (mine.role !== "Administrator") return json(route, refusal("ORGANIZATION_ROLE_REQUIRED"), 403);
      if (target.status !== "Active") return json(route, refusal("ORGANIZATION_SUSPENDED"), 409);
      if (request.headers()["x-authcenter-reauthentication"] !== "single-use-proof") return json(route, refusal("REAUTHENTICATION_REQUIRED"), 403);
      if (area === "close") {
        this.organizations = this.organizations.filter((item) => item !== target);
        return json(route, undefined);
      }
      const affected = target.members.find((item) => item.userId === userId);
      if (!affected) return json(route, refusal("ORGANIZATION_MEMBER_NOT_FOUND"), 404);
      if (method === "DELETE") {
        target.members = target.members.filter((item) => item !== affected);
        return json(route, undefined);
      }
      const change = request.postDataJSON() as { role: Role; version: number };
      if (change.version !== affected.version) return json(route, refusal("CONCURRENCY_CONFLICT"), 409);
      Object.assign(affected, { role: change.role, version: affected.version + 1 });
      return json(route, affected);
    });
  }

  private home() {
    return {
      canCreate: this.creationBlockedCode === null, creationBlockedCode: this.creationBlockedCode, ...this.terms,
      organizations: this.organizations.flatMap((item) => {
        const mine = item.members.find((entry) => entry.userId === me);
        return mine ? [{ id: item.id, name: item.name, status: item.status, role: mine.role }] : [];
      })
    };
  }

  private describe(item: MockOrganization, role: Role) {
    return { id: item.id, name: item.name, status: item.status, statusReason: item.statusReason, role, createdAt: "2026-12-20T10:00:00Z", version: 3 };
  }

  private create(route: Parameters<typeof json>[0]) {
    const body = route.request().postDataJSON() as { name: string; acceptedTermsVersion: string };
    if (body.acceptedTermsVersion !== this.terms.termsVersion) return json(route, refusal("TERMS_CHANGED"), 409);
    const created = organization(acmeId, body.name, [member(me, "Ana Ruiz", "Administrator")]);
    this.organizations.push(created);
    return json(route, this.describe(created, "Administrator"), 201);
  }
}

async function openPanel(page: Page, path = "", api = new PanelApi()): Promise<PanelApi> {
  await api.install(page);
  await page.goto(`/empresas/${path}`);
  return api;
}

async function expectAccessible(page: Page) {
  expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth), "the page does not scroll sideways").toBe(true);
}

async function confirmIdentity(page: Page, name: string | RegExp, button: string | RegExp): Promise<Locator> {
  const dialog = page.getByRole("dialog", { name });
  await dialog.getByLabel("Tu contraseña actual").fill("Secret123!");
  await dialog.getByRole("button", { name: button }).click();
  return dialog;
}

const row = (page: Page, name: string) => page.getByRole("listitem").filter({ hasText: name });

test("an organization leads to the public guide, which is only there with self-service on", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team())];
  // Not being able to create another one, for any other reason, does not take the guide away.
  api.creationBlockedCode = "ORGANIZATION_LIMIT_REACHED";
  await openPanel(page, acmeId, api);
  const guide = page.getByRole("link", { name: /Guía para empresas/ });
  await expect(guide).toHaveAttribute("href", "/guia-empresas");
  await expectAccessible(page);

  api.creationBlockedCode = "ORGANIZATIONS_DISABLED";
  const told = page.waitForResponse((response) => new URL(response.url()).pathname === "/api/organizations");
  await page.reload();
  await told;
  await expect(page.getByRole("region", { name: "Datos de la empresa" })).toBeVisible();
  await expect(guide).toHaveCount(0);
});

test("creates the first organization and lands on it", async ({ page }) => {
  const api = await openPanel(page);
  await expect(page.getByRole("heading", { level: 1, name: "Crea tu empresa" })).toBeFocused();
  const accept = page.getByRole("checkbox", { name: /Acepto/ });
  await expect(accept).not.toBeChecked();
  for (const [name, href] of [[/términos del servicio/, "https://authcenter.test/terminos"], [/tratamiento de datos/, "https://authcenter.test/datos"]] as const) {
    const link = page.getByRole("link", { name });
    await expect(link).toHaveAttribute("href", href);
    await expect(link).toHaveAttribute("target", "_blank");
    await expect(link).toHaveAttribute("rel", "noopener noreferrer");
  }
  await expectAccessible(page);

  await page.getByLabel("Nombre de la empresa").fill("  Peñafiel S.A. de C.V. ");
  const create = page.getByRole("button", { name: "Crear empresa" });
  await create.click();
  await expect(page.getByText("Para crear la empresa hay que aceptar")).toBeVisible();
  await expect(accept).toBeFocused();
  expect(api.changes).toEqual([]);

  await accept.check();
  await create.click();
  await expect(page).toHaveURL(`/empresas/${acmeId}`);
  await expect(page.getByRole("heading", { level: 1, name: "Peñafiel S.A. de C.V." })).toBeFocused();
  expect(api.changes).toHaveLength(1);
  expect(api.changes[0]!.body).toEqual({ name: "Peñafiel S.A. de C.V.", acceptedTermsVersion: "2026-12" });
  expect(api.changes[0]!.key).toMatch(/^[0-9a-f-]{36}$/);
  await expectAccessible(page);
});

test("sends one request for a double click and the same key when the answer is lost", async ({ page }) => {
  const api = new PanelApi();
  await openPanel(page, "", api);
  const keys: string[] = [];
  let release = () => undefined as void;
  const held = new Promise<void>((resolve) => { release = resolve; });
  await page.route((url) => url.pathname === "/api/organizations", async (route) => {
    if (route.request().method() !== "POST") return route.fallback();
    keys.push(route.request().headers()["idempotency-key"] ?? "");
    if (keys.length > 1) return route.fallback();
    await held;
    return route.abort("connectionreset");
  });
  await page.getByLabel("Nombre de la empresa").fill("Acme");
  await page.getByRole("checkbox", { name: /Acepto/ }).check();
  await page.getByRole("button", { name: "Crear empresa" }).dblclick();
  await expect(page.getByRole("button", { name: "Creando…" })).toBeDisabled();
  release();

  await expect(page.getByRole("alert")).toContainText("Revisa tu conexión");
  expect(keys).toHaveLength(1);
  await page.getByRole("button", { name: "Crear empresa" }).click();
  await expect(page).toHaveURL(`/empresas/${acmeId}`);
  expect(keys).toHaveLength(2);
  expect(keys[1]).toBe(keys[0]);
});

test("an organization created without an answer appears instead of creating a second one", async ({ page }) => {
  const api = await openPanel(page);
  await page.route((url) => url.pathname === "/api/organizations", async (route) => {
    if (route.request().method() !== "POST") return route.fallback();
    api.organizations.push(organization(acmeId, "Acme", [member(me, "Ana Ruiz", "Administrator")]));
    await route.abort("connectionreset");
  });
  await page.getByLabel("Nombre de la empresa").fill("Acme");
  await page.getByRole("checkbox", { name: /Acepto/ }).check();
  await page.getByRole("button", { name: "Crear empresa" }).click();
  await expect(page).toHaveURL(`/empresas/${acmeId}`);
  await expect(page.getByRole("heading", { level: 1, name: "Acme" })).toBeVisible();
});

test("asks for the list before sending another name when the first one had no answer", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(birchId, "Birch", team("Reader"))];
  await openPanel(page, "?elegir=1", api);
  const names: string[] = [];
  let unreadable = false;
  await page.route((url) => url.pathname === "/api/organizations", async (route) => {
    if (route.request().method() !== "POST") return unreadable ? json(route, refusal("INTERNAL_ERROR"), 500) : route.fallback();
    names.push((route.request().postDataJSON() as { name: string }).name);
    await route.abort("connectionreset");
  });
  await page.getByRole("button", { name: "Crear otra empresa" }).click();
  await page.getByLabel("Nombre de la empresa").fill("Acme");
  await page.getByRole("checkbox", { name: /Acepto/ }).check();
  await page.getByRole("button", { name: "Crear empresa" }).click();
  // It was still being created when the list was read again.
  await expect(page.getByRole("alert")).toContainText("Revisa tu conexión");
  api.organizations.push(organization(acmeId, "Acme", [member(me, "Ana Ruiz", "Administrator")]));

  await page.getByLabel("Nombre de la empresa").fill("Acme Dos");
  unreadable = true;
  await page.getByRole("button", { name: "Crear empresa" }).click();
  await expect(page.getByRole("alert")).toContainText("No pudimos comprobar si la empresa ya se creó");
  expect(names).toEqual(["Acme"]);
  unreadable = false;
  await page.getByRole("button", { name: "Crear empresa" }).click();
  await expect(page.getByRole("alert")).toContainText("ya está en tu lista");
  await expect(page.getByRole("link", { name: /Acme.*Administrador/ })).toBeVisible();
  expect(names).toEqual(["Acme"]);
  await expectAccessible(page);

  // Whoever does want another one asks again.
  await page.getByRole("button", { name: "Crear empresa" }).click();
  await expect.poll(() => names).toEqual(["Acme", "Acme Dos"]);
});

test("the form of another organization can be left", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team())];
  await openPanel(page, "?elegir=1", api);
  const another = page.getByRole("button", { name: "Crear otra empresa" });
  await another.click();
  await page.getByLabel("Nombre de la empresa").fill("Birch");
  await page.getByRole("button", { name: "Cancelar" }).click();
  await expect(page.getByLabel("Nombre de la empresa")).toHaveCount(0);
  await expect(another).toBeFocused();
  await another.click();
  await expect(page.getByLabel("Nombre de la empresa")).toHaveValue("");
  await expect(page.getByLabel("Nombre de la empresa")).toBeFocused();
  expect(api.changes).toEqual([]);

  // The first one has nothing to go back to.
  api.organizations = [];
  await page.goto("/empresas/");
  await expect(page.getByLabel("Nombre de la empresa")).toBeVisible();
  await expect(page.getByRole("button", { name: "Cancelar" })).toHaveCount(0);
});

test("asks to accept the terms again when they change meanwhile", async ({ page }) => {
  const api = await openPanel(page);
  await page.getByLabel("Nombre de la empresa").fill("Acme");
  const accept = page.getByRole("checkbox", { name: /Acepto/ });
  await accept.check();
  api.terms = { termsVersion: "2027-01", termsUrl: "https://authcenter.test/terminos-2027", dataProcessingUrl: "javascript:alert(1)" };
  await page.getByRole("button", { name: "Crear empresa" }).click();

  await expect(page.getByRole("alert")).toContainText("Los términos cambiaron");
  await expect(accept).not.toBeChecked();
  await expect(page.getByLabel("Nombre de la empresa")).toHaveValue("Acme");
  await expect(page.getByRole("link", { name: /términos del servicio/ })).toHaveAttribute("href", "https://authcenter.test/terminos-2027");
  // An address that is not https is not a link.
  await expect(page.getByRole("link", { name: /tratamiento de datos/ })).toHaveCount(0);
  await expectAccessible(page);

  await accept.check();
  await page.getByRole("button", { name: "Crear empresa" }).click();
  await expect(page).toHaveURL(`/empresas/${acmeId}`);
  expect(api.changes.map((change) => (change.body as { acceptedTermsVersion: string }).acceptedTermsVersion)).toEqual(["2026-12", "2027-01"]);
  // The server already answered the first one: the second is another request.
  expect(api.changes[1]!.key).not.toBe(api.changes[0]!.key);
});

test("explains a name the server does not accept next to it", async ({ page }) => {
  await openPanel(page);
  await page.route((url) => url.pathname === "/api/organizations", (route) => route.request().method() === "POST" ? json(route, refusal("VALIDATION_FAILED"), 400) : route.fallback());
  const name = page.getByLabel("Nombre de la empresa");
  await name.fill("acme.com");
  await page.getByRole("checkbox", { name: /Acepto/ }).check();
  await page.getByRole("button", { name: "Crear empresa" }).click();
  await expect(name).toBeFocused();
  await expect(name).toHaveAttribute("aria-invalid", "true");
  await expect(page.locator(".field-error")).toContainText("sin enlaces");
  await expect(page.locator("body")).not.toContainText("English");
});

test("explains why a person cannot create one", async ({ page }) => {
  const api = new PanelApi();
  const reasons: [string, RegExp][] = [
    ["ORGANIZATIONS_DISABLED", /no se pueden crear empresas nuevas/],
    ["EMAIL_NOT_CONFIRMED", /Confirma tu correo/],
    ["ORGANIZATION_LIMIT_REACHED", /máximo de empresas/],
    ["ORGANIZATION_CREATION_BLOCKED", /empresa suspendida/]
  ];
  api.creationBlockedCode = reasons[0]![0];
  await openPanel(page, "", api);
  for (const [code, text] of reasons) {
    api.creationBlockedCode = code;
    await page.reload();
    await expect(page.getByRole("heading", { level: 1, name: "Todavía no tienes empresas" })).toBeVisible();
    await expect(page.getByText(text)).toBeVisible();
    await expect(page.getByText("ana@acme.test")).toBeVisible();
    await expect(page.getByLabel("Nombre de la empresa")).toHaveCount(0);
    await expect(page.locator("main")).not.toContainText(code);
  }
  await expectAccessible(page);

  // The same in the list of whoever already has some.
  api.organizations = [organization(acmeId, "Acme", team(), { status: "Suspended", statusReason: "Impago" })];
  await page.goto("/empresas/?elegir=1");
  await expect(page.getByRole("link", { name: /Acme.*Suspendida/ })).toBeVisible();
  await expect(page.getByText(/empresa suspendida/)).toBeVisible();
  await expect(page.getByRole("button", { name: "Crear otra empresa" })).toHaveCount(0);
  await expectAccessible(page);
});

test("replaces the form with the reason when creating stops being possible", async ({ page }) => {
  const api = await openPanel(page);
  await page.route((url) => url.pathname === "/api/organizations", (route) => {
    if (route.request().method() !== "POST") return route.fallback();
    api.creationBlockedCode = "ORGANIZATIONS_DISABLED";
    return json(route, refusal("ORGANIZATIONS_DISABLED"), 403);
  });
  await page.getByLabel("Nombre de la empresa").fill("Acme");
  await page.getByRole("checkbox", { name: /Acepto/ }).check();
  await page.getByRole("button", { name: "Crear empresa" }).click();
  await expect(page.getByText(/no se pueden crear empresas nuevas/)).toBeVisible();
  await expect(page.getByLabel("Nombre de la empresa")).toHaveCount(0);
});

test("opens the only organization directly, and offers a choice with several", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team())];
  await api.install(page);
  await page.goto("about:blank");
  await page.goto("/empresas/");
  await expect(page).toHaveURL(`/empresas/${acmeId}`);
  await expect(page.getByRole("heading", { level: 1, name: "Acme" })).toBeVisible();
  // The home left no entry behind: going back leaves the panel.
  await page.goBack();
  await expect(page).toHaveURL("about:blank");

  await page.goto("/empresas/");
  await page.getByRole("link", { name: "Cambiar de empresa" }).click();
  await expect(page.getByRole("heading", { level: 1, name: "Tus empresas" })).toBeFocused();
  // The address of the list survives a reload: the server only knows it with the slash.
  await expect(page).toHaveURL("/empresas/?elegir=1");
  await expect(page.getByRole("link", { name: /Acme/ })).toBeVisible();
  await page.getByRole("button", { name: "Crear otra empresa" }).click();
  await expect(page.getByLabel("Nombre de la empresa")).toBeFocused();
  await expectAccessible(page);

  api.organizations.push(organization(birchId, "Birch & <b>Hijos</b>", team("Reader")));
  await page.goto("/empresas/");
  await expect(page).toHaveURL("/empresas/");
  await expect(page.getByRole("link", { name: /Acme.*Administrador/ })).toBeVisible();
  await expectAccessible(page);
  await page.getByRole("link", { name: /Birch & <b>Hijos<\/b>.*Lector/ }).click();
  await expect(page).toHaveURL(`/empresas/${birchId}`);
  await expect(page.getByRole("heading", { level: 1, name: "Birch & <b>Hijos</b>" })).toBeVisible();
});

test("changes a role and removes a member after confirming the identity", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team())];
  await openPanel(page, acmeId, api);
  await page.getByRole("link", { name: "Equipo" }).click();
  await expect(page.getByRole("heading", { level: 1, name: "Equipo" })).toBeFocused();
  await expect(page.getByRole("button", { name: "Invitar a alguien" })).toBeVisible();
  await expectAccessible(page);

  const promote = page.getByRole("button", { name: "Hacer administrador a Leo Paz" });
  await promote.click();
  const promotion = page.getByRole("dialog", { name: "Hacer administrador a Leo Paz" });
  await expect(promotion.getByLabel("Tu contraseña actual")).toBeFocused();
  await expect(promotion).not.toContainText(/step-up|sesión administrativa/i);
  // The server answers the same to a wrong password and to an account that has none.
  await expect(promotion).toContainText("¿Tu cuenta no tiene ninguna? Cancela, cierra tu sesión y, en la página para volver a entrar, pulsa «¿Olvidaste tu contraseña?»");
  await expectAccessible(page);
  await page.keyboard.press("Escape");
  await expect(promotion).toBeHidden();
  await expect(promote).toBeFocused();
  expect(api.changes).toEqual([]);

  await promote.click();
  await confirmIdentity(page, "Hacer administrador a Leo Paz", "Hacer administrador");
  await expect(page.getByRole("status")).toContainText("Leo Paz ahora es administrador");
  await expect(page.getByRole("status")).toBeFocused();
  await expect(row(page, "leo@acme.test")).toContainText("Administrador");
  expect(api.changes[0]).toMatchObject({ method: "PUT", path: `/api/organizations/${acmeId}/members/${leo}`, body: { role: "Administrator", version: 7 }, proof: "single-use-proof" });

  await page.getByRole("button", { name: "Quitar a Leo Paz" }).click();
  await confirmIdentity(page, "Quitar a Leo Paz de Acme", "Quitar");
  await expect(page.getByRole("status")).toHaveText("Leo Paz ya no pertenece a «Acme».");
  await expect(row(page, "leo@acme.test")).toHaveCount(0);
  expect(api.changes[1]).toMatchObject({ method: "DELETE", path: `/api/organizations/${acmeId}/members/${leo}`, proof: "single-use-proof" });
  expect(api.purposes).toEqual(["organization.member.change", "organization.member.change"]);
});

test("a wrong password is explained in the dialog and does not end the session", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team())];
  await openPanel(page, `${acmeId}/equipo`, api);
  await routeOnce(page, "**/api/auth/reauth/password", (route) => json(route, refusal("INVALID_REAUTHENTICATION"), 401));
  await page.getByRole("button", { name: "Quitar a Leo Paz" }).click();
  const dialog = await confirmIdentity(page, "Quitar a Leo Paz de Acme", "Quitar");
  await expect(dialog.getByRole("alert")).toContainText("La contraseña no es correcta");
  expect(api.logins).toBe(0);
  expect(api.changes).toEqual([]);
  await dialog.getByLabel("Tu contraseña actual").fill("Secret123!");
  await dialog.getByRole("button", { name: "Quitar" }).click();
  await expect(row(page, "leo@acme.test")).toHaveCount(0);
});

test("a change made meanwhile by someone else is not overwritten", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team())];
  await openPanel(page, `${acmeId}/equipo`, api);
  await page.getByRole("button", { name: "Hacer administrador a Leo Paz" }).click();
  Object.assign(api.organizations[0]!.members[2]!, { version: 9, role: "Administrator" });
  const dialog = await confirmIdentity(page, "Hacer administrador a Leo Paz", "Hacer administrador");
  await expect(dialog).toBeHidden();
  await expect(page.getByRole("alert")).toContainText("Alguien cambió el equipo");
  await expect(row(page, "leo@acme.test")).toContainText("Administrador");
  await page.getByRole("button", { name: "Pasar a lector a Leo Paz" }).click();
  await confirmIdentity(page, "Pasar a lector a Leo Paz", "Pasar a lector");
  await expect(page.getByRole("status")).toContainText("Leo Paz ahora es lector");
  await expect(page.getByRole("alert")).toHaveCount(0);
  expect(api.changes.at(-1)!.body).toEqual({ role: "Reader", version: 9 });
});

test("whoever stops administering is warned and then sees no control", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team())];
  await openPanel(page, `${acmeId}/equipo`, api);
  await page.getByRole("button", { name: "Dejar de administrar" }).click();
  await expect(page.getByRole("dialog")).toContainText("Dejarás de poder cambiar el equipo");
  await confirmIdentity(page, "Dejar de administrar Acme", "Dejar de administrar");
  await expect(page.getByRole("status")).toHaveText("Ya no administras «Acme». Puedes seguir viéndola.");
  await expect(page.locator("main").getByRole("button")).toHaveCount(0);
  await page.getByRole("link", { name: "Aplicaciones" }).click();
  await expect(page.getByRole("heading", { level: 1, name: "Acme" })).toBeVisible();
  await expect(page.locator("main").getByRole("button")).toHaveCount(0);
});

test("whoever leaves is warned and goes to the list, without the organization", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team()), organization(birchId, "Birch", team("Reader"))];
  await openPanel(page, `${acmeId}/equipo`, api);
  await page.getByRole("button", { name: "Salir de la empresa" }).click();
  await expect(page.getByRole("dialog")).toContainText("Perderás el acceso");
  await confirmIdentity(page, "Salir de Acme", "Salir de la empresa");
  await expect(page.getByRole("heading", { level: 1, name: "Tus empresas" })).toBeVisible();
  await expect(page.getByRole("status")).toHaveText("Saliste de «Acme».");
  await expect(page.getByRole("link", { name: /Birch/ })).toBeVisible();
  await expect(page.getByRole("link", { name: /Acme/ })).toHaveCount(0);
  expect(api.logins).toBe(0);
});

test("the only administrator is told why they cannot leave", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", [member(me, "Ana Ruiz", "Administrator"), member(eva, "Eva Soto", "Administrator", false), member(leo, "Leo Paz", "Reader")])];
  await openPanel(page, `${acmeId}/equipo`, api);
  await expect(row(page, "ana@acme.test")).toContainText("única persona que puede administrar");
  await expect(row(page, "ana@acme.test").getByRole("button")).toHaveCount(0);
  await expect(row(page, "eva@acme.test")).toContainText("Cuenta desactivada");
  await expect(row(page, "eva@acme.test").getByRole("button", { name: "Quitar a Eva Soto" })).toBeVisible();
  await expectAccessible(page);
});

test("an administrator who cannot open the panel does not count as another one", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", [member(me, "Ana Ruiz", "Administrator"), member(eva, "Eva Soto", "Administrator", true, false)])];
  await openPanel(page, `${acmeId}/equipo`, api);
  await expect(row(page, "ana@acme.test")).toContainText("única persona que puede administrar");
  await expect(row(page, "ana@acme.test").getByRole("button")).toHaveCount(0);
  await expect(row(page, "eva@acme.test")).toContainText("Sin acceso al panel");
  await expect(row(page, "eva@acme.test")).not.toContainText("Cuenta desactivada");
  await expectAccessible(page);
});

test("a reader sees the team without any control to change it", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team("Reader"))];
  await openPanel(page, acmeId, api);
  await expect(page.getByRole("heading", { level: 1, name: "Acme" })).toBeVisible();
  await expect(page.locator("main").getByRole("button")).toHaveCount(0);
  await expectAccessible(page);
  await page.getByRole("link", { name: "Equipo" }).click();
  await expect(row(page, "ana@acme.test")).toContainText("Tú");
  await expect(page.getByRole("main").getByRole("listitem")).toHaveCount(3);
  await expect(page.locator("main").getByRole("button")).toHaveCount(0);
  await expectAccessible(page);
});

test("a suspended organization shows its reason and no control to change it", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team(), { status: "Suspended", statusReason: "Uso indebido <script>alert(1)</script>" })];
  await openPanel(page, acmeId, api);
  for (const heading of ["Acme", "Equipo"]) {
    if (heading === "Equipo") await page.getByRole("link", { name: "Equipo" }).click();
    await expect(page.getByRole("heading", { level: 1, name: heading })).toBeVisible();
    await expect(page.getByText("Uso indebido <script>alert(1)</script>")).toBeVisible();
    if (heading === "Equipo") await expect(page.getByRole("main").getByRole("listitem")).toHaveCount(3);
    await expect(page.locator("main").getByRole("button")).toHaveCount(0);
    await expectAccessible(page);
  }
});

test("shows the suspension that happened while the panel was open", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team())];
  await openPanel(page, `${acmeId}/equipo`, api);
  await page.getByRole("button", { name: "Quitar a Leo Paz" }).click();
  Object.assign(api.organizations[0]!, { status: "Suspended", statusReason: "Impago" });
  await confirmIdentity(page, "Quitar a Leo Paz de Acme", "Quitar");
  await expect(page.getByRole("alert")).toContainText("suspendida");
  await expect(page.getByText("Impago")).toBeVisible();
  await expect(page.locator("main").getByRole("button")).toHaveCount(0);
});

test("says it when the person no longer belongs to the organization", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team())];
  await openPanel(page, acmeId, api);
  await expect(page.getByText("Todavía no hay aplicaciones")).toBeVisible();

  // Removed with the panel open: the next thing they do says so.
  const removed = api.organizations.pop()!;
  await page.getByRole("link", { name: "Equipo" }).click();
  await expect(page.getByRole("heading", { name: "No encontramos esta empresa" })).toBeVisible();
  await expect(page.getByText(/no existe o ya no perteneces/)).toBeVisible();
  await expect(page.getByText("Acme")).toHaveCount(0);
  await expectAccessible(page);
  // It asks once and stays there: neither the login nor a loop.
  const reads = api.reads.length;
  await page.waitForTimeout(1500);
  expect(api.reads.length).toBe(reads);
  expect(api.logins).toBe(0);

  await page.getByRole("link", { name: "Ir a tus empresas" }).click();
  await expect(page).toHaveURL("/empresas/");
  await expect(page.getByRole("heading", { level: 1, name: "Crea tu empresa" })).toBeVisible();

  // Removed while confirming a change.
  api.organizations.push(removed);
  await page.goto(`/empresas/${acmeId}/equipo`);
  await page.getByRole("button", { name: "Quitar a Leo Paz" }).click();
  api.organizations.pop();
  await confirmIdentity(page, "Quitar a Leo Paz de Acme", "Quitar");
  await expect(page.getByRole("heading", { name: "No encontramos esta empresa" })).toBeVisible();
  await expect(page.getByRole("dialog")).toHaveCount(0);

  // An address that never named an organization gets the same notice, without asking the server.
  const before = api.reads.length;
  await page.goto("/empresas/acme");
  await expect(page.getByRole("heading", { name: "No encontramos esta empresa" })).toBeVisible();
  expect(api.reads.length).toBe(before);
  expect(api.logins).toBe(0);
});

test("closes the organization after confirming the identity", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team()), organization(birchId, "Birch", team("Reader"))];
  await openPanel(page, acmeId, api);
  await page.getByRole("button", { name: "Cerrar la empresa" }).click();
  const dialog = page.getByRole("dialog", { name: "Cerrar Acme" });
  await expect(dialog).toContainText("aplicaciones dejarán de funcionar");
  await expect(dialog).toContainText("Sólo el administrador de AuthCenter puede volver a abrirla");
  await expectAccessible(page);
  await confirmIdentity(page, "Cerrar Acme", "Cerrar la empresa");

  // The list, even with a single organization left.
  await expect(page.getByRole("heading", { level: 1, name: "Tus empresas" })).toBeVisible();
  await expect(page.getByRole("status")).toContainText("Acme quedó cerrada");
  await expect(page.getByRole("link", { name: /Birch/ })).toBeVisible();
  await expect(page.getByRole("link", { name: /Acme/ })).toHaveCount(0);
  expect(api.changes[0]).toMatchObject({ method: "POST", path: `/api/organizations/${acmeId}/close`, proof: "single-use-proof" });
  expect(api.purposes).toEqual(["organization.close"]);

  // It was said once: neither coming back nor reloading says it again.
  await page.getByRole("link", { name: /Birch/ }).click();
  await expect(page.getByRole("heading", { level: 1, name: "Birch" })).toBeVisible();
  await page.goBack();
  await expect(page).toHaveURL("/empresas/?elegir=1");
  await expect(page.getByRole("heading", { level: 1, name: "Tus empresas" })).toBeVisible();
  await expect(page.getByText("quedó cerrada")).toHaveCount(0);
});

test("the notice of a closed organization does not come back on reload", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team())];
  await openPanel(page, acmeId, api);
  await page.getByRole("button", { name: "Cerrar la empresa" }).click();
  await confirmIdentity(page, "Cerrar Acme", "Cerrar la empresa");
  await expect(page.getByRole("status")).toContainText("Acme quedó cerrada");
  await page.reload();
  await expect(page.getByRole("heading", { level: 1, name: "Crea tu empresa" })).toBeVisible();
  await expect(page.getByText("quedó cerrada")).toHaveCount(0);
});

test("a reader is not told about inviting", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team("Reader"))];
  await openPanel(page, `${acmeId}/equipo`, api);
  await expect(page.getByText("Quiénes ven Acme y quiénes la administran.")).toBeVisible();
  await expect(page.getByText(/[Ii]nvitar/)).toHaveCount(0);
});

test("a failure outside the pages is told in the panel's words", async ({ page }) => {
  await openPanel(page);
  await expect(page.getByRole("heading", { level: 1 })).toBeVisible();
  for (const [message, told] of [["Raw English text", "No pudimos completar la operación"], ["Failed to fetch dynamically imported module: /x.js", "El panel se actualizó"]] as const) {
    await page.evaluate((text) => { setTimeout(() => { throw new TypeError(text); }); }, message);
    await expect(page.getByRole("alert")).toContainText(told);
    await expect(page.getByRole("alert")).not.toContainText(/consola|English|module/);
    await page.getByRole("button", { name: "Cerrar", exact: true }).click();
  }
});

test("a session of another application signs in to the panel once and comes back", async ({ page }) => {
  const api = new PanelApi();
  await api.install(page, ["AUTHCENTER"]);
  await page.goto(`/empresas/${acmeId}/equipo`);
  await expect(page).toHaveURL(`/login?application=AUTHCENTER_ORGANIZATIONS&return_url=${encodeURIComponent(`/empresas/${acmeId}/equipo`)}`);
  expect(api.reads).toEqual([]);
  expect(api.logins).toBe(1);
});

test("signing in to another application in another tab asks for the panel's sign-in again", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team())];
  await openPanel(page, acmeId, api);
  await expect(page.getByText("Todavía no hay aplicaciones")).toBeVisible();
  await page.route((url) => url.pathname.startsWith("/api/organizations"), (route) => json(route, refusal("ORGANIZATION_SIGN_IN_REQUIRED"), 403));
  await page.getByRole("link", { name: "Equipo" }).click();
  await expect(page).toHaveURL(`/login?application=AUTHCENTER_ORGANIZATIONS&return_url=${encodeURIComponent(`/empresas/${acmeId}/equipo`)}`);
  expect(api.logins).toBe(1);
});

test("signing out goes to the panel's own sign-in", async ({ page }) => {
  await openPanel(page);
  let signedOut = 0;
  await page.route("**/ui-api/session/logout", async (route) => { signedOut += 1; await json(route, undefined); });
  await expect(page.getByRole("link", { name: "Mi cuenta" })).toHaveAttribute("href", "/portal");
  await page.getByRole("button", { name: "Cerrar sesión" }).click();
  await expect(page).toHaveURL("/login?application=AUTHCENTER_ORGANIZATIONS&return_url=%2Fempresas%2F");
  expect(signedOut).toBe(1);
});

test("a failed load can be tried again, without the server's text", async ({ page }) => {
  const api = new PanelApi();
  api.organizations = [organization(acmeId, "Acme", team())];
  await api.install(page);
  let failing = true;
  await page.route((url) => url.pathname.startsWith("/api/organizations"), (route) => failing ? json(route, refusal("INTERNAL_ERROR"), 500) : route.fallback());
  await page.goto(`/empresas/${acmeId}`);
  await expect(page.getByRole("heading", { name: "No pudimos abrir la empresa" })).toBeVisible();
  await expect(page.locator("main")).toContainText("trace-7");
  await expect(page.locator("main")).not.toContainText("English");
  await expectAccessible(page);
  failing = false;
  await page.getByRole("button", { name: "Reintentar" }).click();
  await expect(page.getByRole("heading", { level: 1, name: "Acme" })).toBeVisible();
});

test("the skip link reaches the content", async ({ page }, testInfo) => {
  test.skip(testInfo.project.name !== "chromium-desktop", "Keyboard navigation of the desktop layout.");
  await openPanel(page);
  const skip = page.getByRole("link", { name: "Saltar al contenido" });
  await expect(page.getByRole("heading", { level: 1 })).toBeFocused();
  await skip.focus();
  await expect(skip).toBeInViewport();
  await page.keyboard.press("Enter");
  await expect(page.locator("#main-content")).toBeFocused();
});
