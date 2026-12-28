import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Locator, type Page } from "@playwright/test";
import { allPermissions, applicationId, json, mockShell, mockStepUp, paged } from "./support";

const acmeId = "c1c1c1c1-c1c1-4c1c-8c1c-c1c1c1c1c1c1";
const birchId = "b1b1b1b1-b1b1-4b1b-8b1b-b1b1b1b1b1b1";
const cedarId = "d1d1d1d1-d1d1-4d1d-8d1d-d1d1d1d1d1d1";
const externalId = "22222222-2222-4222-8222-222222222222";
const notice = "Esta aplicación es de Acme. Sólo su equipo la cambia; tú puedes suspender la empresa.";

type Status = "Active" | "Suspended" | "Closed";
interface MockMember { userId: string; fullName: string; email: string; role: "Administrator" | "Reader"; isActive: boolean; canOpenPanel: boolean; joinedAt: string; version: number }
interface MockDomain { name: string; state: "Pending" | "Verified" | "Lost"; verifiedAt: string | null; lostAt: string | null; losesOn: string | null }
interface MockOrganization { id: string; name: string; status: Status; statusReason: string | null; members: MockMember[]; domains: MockDomain[]; applications: { id: string; code: string; name: string; isActive: boolean; productionAt: string | null }[] }

function member(fullName: string, role: MockMember["role"], isActive = true, canOpenPanel = isActive): MockMember {
  const first = fullName.split(" ")[0]!.toLowerCase();
  return { userId: `user-${first}`, fullName, email: `${first}@acme.test`, role, isActive, canOpenPanel, joinedAt: "2026-12-20T10:00:00Z", version: 7 };
}

const internalApplication = { id: applicationId, code: "TIENDITAPP", name: "Tiendit", description: null, isActive: true, createdAt: "2026-08-11T00:00:00Z", updatedAt: null, registrationSettings: null, branding: null, organizationId: null, organizationName: null, version: 1 };
const externalApplication = { ...internalApplication, id: externalId, code: "ACME-SHOP", name: "Tienda Acme", organizationId: acmeId, organizationName: "Acme" };

function oauthClient(clientId: string, application: typeof internalApplication | typeof externalApplication) {
  return {
    id: `id-${clientId}`, applicationSystemId: application.id, applicationCode: application.code, applicationName: application.name, clientId, displayName: `Web de ${application.name}`, clientType: 0,
    redirectUris: ["https://app.example.test/callback"], allowedScopes: ["openid"], grantTypes: ["authorization_code"], loginUrl: "https://app.example.test/login", accessTokenLifetimeSeconds: 900,
    requirePkce: true, autoConsent: false, isActive: true, createdAt: "2026-08-11T00:00:00Z", updatedAt: null, organizationId: application.organizationId, organizationName: application.organizationName, version: 1
  };
}

const externalClient = oauthClient("acme-web", externalApplication);
const externalRole = { id: "33333333-3333-4333-8333-333333333333", name: "Cajero", description: null, applicationSystemId: externalId, isSystemRole: false, isActive: true, createdAt: "2026-08-11T00:00:00Z", permissions: [], version: 1 };

function refusal(errorCode: string) {
  return { success: false, errorCode, message: `English text of ${errorCode}.`, details: [], traceId: "trace-7" };
}

/** The administration API over three organizations, as the server answers it. */
class AdministrationApi {
  readonly organizations: MockOrganization[] = [
    { id: acmeId, name: "Acme", status: "Active", statusReason: null, members: [member("Ana Ruiz", "Administrator"), member("Leo Paz", "Reader")], domains: [], applications: [{ id: externalId, code: "ACME-SHOP", name: "Tienda Acme", isActive: true, productionAt: null }] },
    { id: birchId, name: "Birch", status: "Suspended", statusReason: "Correos engañosos.", members: [member("Eva Soto", "Administrator", false)], domains: [], applications: [] },
    { id: cedarId, name: "Cedar", status: "Closed", statusReason: null, members: [member("Iris Vega", "Administrator")], domains: [], applications: [{ id: "44444444-4444-4444-8444-444444444444", code: "CEDAR-CRM", name: "CRM Cedar", isActive: false, productionAt: null }] }
  ];
  readonly purposes: string[] = [];
  readonly changes: { action: string; body: unknown; proof: string | undefined }[] = [];
  /** The query of every read of the lists that accept filters. */
  readonly queries: Record<"organizations" | "applications" | "clients", URLSearchParams[]> = { organizations: [], applications: [], clients: [] };
  /** The code the next change is refused with, whatever it is. */
  refuseWith: string | null = null;

  async install(page: Page, permissions = allPermissions) {
    await page.route((url) => url.pathname.startsWith("/api/"), (route) => json(route, paged([])));
    await mockShell(page, permissions);
    await mockStepUp(page, (purpose) => this.purposes.push(purpose));
    await page.route((url) => url.pathname.startsWith("/api/organization-administration"), async (route) => {
      const request = route.request();
      const url = new URL(request.url());
      const [, , , id, action] = url.pathname.split("/");
      if (!id) {
        this.queries.organizations.push(url.searchParams);
        return json(route, this.list(url.searchParams));
      }
      const target = this.organizations.find((item) => item.id === id);
      if (!target) return json(route, refusal("ORGANIZATION_NOT_FOUND"), 404);
      if (request.method() === "GET") return json(route, this.describe(target));
      const body = request.postDataJSON() as { reason: string; email?: string };
      this.changes.push({ action: action!, body, proof: request.headers()["x-authcenter-reauthentication"] });
      if (this.refuseWith) {
        const code = this.refuseWith;
        this.refuseWith = null;
        return json(route, refusal(code), 409);
      }
      if (action === "administrators") {
        if (body.email !== "eva.nueva@acme.test") return json(route, refusal("USER_NOT_ELIGIBLE"), 409);
        target.members.push({ ...member("Eva Nueva", "Administrator"), userId: "user-new", email: body.email });
      } else {
        target.status = action === "suspend" ? "Suspended" : "Active";
        target.statusReason = action === "suspend" ? body.reason : null;
        for (const application of target.applications) application.isActive = action !== "suspend";
      }
      return json(route, this.describe(target));
    });
    await page.route((url) => url.pathname === "/api/applications", (route) => {
      const query = new URL(route.request().url()).searchParams;
      this.queries.applications.push(query);
      return json(route, paged([internalApplication, externalApplication].filter((item) => !query.get("organizationId") || item.organizationId === query.get("organizationId"))));
    });
    await page.route(`**/api/applications/${externalId}`, (route) => json(route, externalApplication));
    await page.route((url) => url.pathname === "/api/oauth/clients", (route) => {
      const query = new URL(route.request().url()).searchParams;
      this.queries.clients.push(query);
      return json(route, paged([oauthClient("tiendit-web", internalApplication), externalClient].filter((item) => !query.get("organizationId") || item.organizationId === query.get("organizationId"))));
    });
    await page.route("**/api/oauth/clients/acme-web", (route) => json(route, externalClient));
    await page.route((url) => url.pathname === "/api/roles", (route) => json(route, paged([externalRole])));
    await page.route(`**/api/roles/${externalRole.id}`, (route) => json(route, externalRole));
    await page.route("**/api/governance/applications/**", (route) => json(route, { applicationSystemId: externalId, accessRequestsEnabled: false, owners: [], version: 0 }));
  }

  private list(query: URLSearchParams) {
    const search = (query.get("search") ?? "").toLowerCase();
    return paged(this.organizations
      .filter((item) => item.name.toLowerCase().includes(search) || item.members.some((entry) => entry.email.includes(search)))
      .filter((item) => !query.get("status") || item.status === query.get("status"))
      .filter((item) => !query.get("withoutAdministrator") || String(!this.hasAdministrator(item)) === query.get("withoutAdministrator"))
      .map((item) => this.summarize(item)));
  }

  private hasAdministrator(item: MockOrganization) {
    return item.members.some((entry) => entry.role === "Administrator" && entry.canOpenPanel);
  }

  private summarize(item: MockOrganization) {
    return { id: item.id, name: item.name, status: item.status, hasAdministrator: this.hasAdministrator(item), memberCount: item.members.length, applicationCount: item.applications.length, createdAt: "2026-12-20T10:00:00Z" };
  }

  private describe(item: MockOrganization) {
    return { ...this.summarize(item), statusReason: item.statusReason, statusChangedAt: item.status === "Active" ? null : "2026-12-22T10:00:00Z", acceptedTermsVersion: "2026-12", members: item.members, domains: item.domains, applications: item.applications };
  }
}

async function openConsole(page: Page, path: string, permissions = allPermissions): Promise<AdministrationApi> {
  const api = new AdministrationApi();
  await api.install(page, permissions);
  await page.goto(`/admin-v2${path}`);
  return api;
}

async function expectNoAxeViolations(page: Page) {
  const { violations } = await new AxeBuilder({ page }).options({ rules: { "target-size": { enabled: true } } }).analyze();
  expect(violations.map((violation) => `${violation.id}: ${violation.nodes.map((node) => node.target.join(" ")).join(", ")}`)).toEqual([]);
}

async function expectAccessible(page: Page) {
  await expectNoAxeViolations(page);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth), "the page does not scroll sideways").toBe(true);
}

async function confirm(dialog: Locator, button: string, values: { reason: string; email?: string }) {
  if (values.email !== undefined) await dialog.getByLabel("Correo de la persona").fill(values.email);
  await dialog.getByLabel("Motivo").fill(values.reason);
  await dialog.getByLabel("Tu contraseña actual").fill("Secret123!");
  await dialog.getByRole("button", { name: button }).click();
}

const without = (...codes: string[]) => allPermissions.filter((permission) => !codes.includes(permission));

test("finds organizations by name, status and missing administrator", async ({ page }) => {
  const api = await openConsole(page, "/organizations");
  await expect(page.getByRole("heading", { level: 1, name: "Empresas", exact: true })).toBeFocused();
  const rows = page.getByRole("table", { name: "Empresas" }).getByRole("row");
  await expect(rows).toHaveCount(4);
  await expect(rows.filter({ hasText: "Acme" })).toContainText("Activa");
  await expect(rows.filter({ hasText: "Birch" })).toContainText("Suspendida");
  await expect(rows.filter({ hasText: "Birch" })).toContainText("Sin administrador");
  await expect(rows.filter({ hasText: "Cedar" })).toContainText("Cerrada");
  await expect(rows.filter({ hasText: "Acme" })).not.toContainText("Sin administrador");
  await expectAccessible(page);

  await page.getByLabel("Buscar").fill("acme");
  await expect(rows).toHaveCount(4);
  await page.getByLabel("Buscar").fill("iris@");
  await expect(rows).toHaveCount(2);
  await expect(rows.nth(1)).toContainText("Cedar");
  await expect(page).toHaveURL(/search=iris/);
  await page.getByLabel("Buscar").fill("");
  await expect(rows).toHaveCount(4);

  await page.getByLabel("Estado").selectOption({ label: "Cerradas" });
  await expect(rows).toHaveCount(2);
  expect(api.queries.organizations.at(-1)!.get("status")).toBe("Closed");
  await page.getByLabel("Estado").selectOption({ label: "Todos" });
  await expect(rows).toHaveCount(4);
  await page.getByLabel("Administración").selectOption({ label: "Sin administrador" });
  await expect(rows).toHaveCount(2);
  await expect(rows.nth(1)).toContainText("Birch");
  expect(api.queries.organizations.at(-1)!.get("withoutAdministrator")).toBe("true");

  // The filters live in the address, so the list can be shared and survives a reload.
  await page.reload();
  await expect(page.getByLabel("Administración")).toHaveValue("true");
  await expect(rows).toHaveCount(2);
  await page.getByLabel("Buscar").fill("nadie");
  await expect(page.getByText("No encontramos empresas con estos filtros.")).toBeVisible();
  await expectAccessible(page);

  await page.getByRole("button", { name: "Quitar filtros" }).click();
  await rows.filter({ hasText: "Birch" }).getByRole("link", { name: /Birch/ }).click();
  await expect(page.getByRole("heading", { level: 1, name: "Birch" })).toBeFocused();
  await expect(page.getByText("Correos engañosos.")).toBeVisible();
  await expect(page.getByText("Nadie puede administrar esta empresa")).toBeVisible();
  await expectAccessible(page);
});

test("suspends with a reason and the identity confirmed, and reactivates", async ({ page }) => {
  const api = await openConsole(page, `/organizations/${acmeId}`);
  await expect(page.getByRole("table", { name: "Equipo" })).toContainText("ana@acme.test");
  await expect(page.getByRole("table", { name: "Aplicaciones" })).toContainText("Tienda Acme");
  await expect(page.getByRole("button", { name: "Reactivar" })).toHaveCount(0);
  await expectAccessible(page);

  const trigger = page.getByRole("button", { name: "Suspender" });
  await trigger.click();
  const dialog = page.getByRole("dialog", { name: "Suspender Acme" });
  await expect(dialog.getByLabel("Motivo")).toBeFocused();
  await expect(dialog).toContainText("Se apagan sus aplicaciones");
  await expect(dialog).toContainText("El equipo de la empresa verá este motivo");
  await expectAccessible(page);
  await page.keyboard.press("Escape");
  await expect(dialog).toBeHidden();
  await expect(trigger).toBeFocused();

  await trigger.click();
  await dialog.getByLabel("Tu contraseña actual").fill("Secret123!");
  await dialog.getByRole("button", { name: "Suspender" }).click();
  await expect(dialog.getByText("Escribe el motivo.")).toBeVisible();
  await expect(dialog.getByLabel("Motivo")).toBeFocused();
  expect(api.purposes, "no proof is asked for an incomplete request").toEqual([]);

  await confirm(dialog, "Suspender", { reason: "  Impago desde octubre. " });
  await expect(dialog).toBeHidden();
  await expect(page.getByRole("status").filter({ hasText: "Acme quedó suspendida" })).toBeFocused();
  await expect(page.getByText("Impago desde octubre.")).toBeVisible();
  await expect(page.getByRole("table", { name: "Aplicaciones" })).toContainText("Inactiva");
  expect(api.purposes).toEqual(["admin.organization.change"]);
  expect(api.changes).toEqual([{ action: "suspend", body: { reason: "Impago desde octubre." }, proof: "single-use-proof" }]);
  await expect(page.getByRole("button", { name: "Suspender" })).toHaveCount(0);

  await page.getByRole("button", { name: "Reactivar" }).click();
  const reactivate = page.getByRole("dialog", { name: "Reactivar Acme" });
  await expect(reactivate).toContainText("las que ya estaban apagadas antes siguen así");
  await confirm(reactivate, "Reactivar", { reason: "Pagó." });
  await expect(page.getByRole("status").filter({ hasText: "Acme quedó activa" })).toBeFocused();
  await expect(page.getByText("Impago desde octubre.")).toHaveCount(0);

  // Somebody else changed it meanwhile: the page says so and offers the current version.
  api.organizations[0]!.status = "Suspended";
  api.organizations[0]!.statusReason = "Otra persona la suspendió.";
  api.refuseWith = "ORGANIZATION_STATE_INVALID";
  await page.getByRole("button", { name: "Suspender" }).click();
  await confirm(dialog, "Suspender", { reason: "Otra vez." });
  await expect(dialog).toBeHidden();
  await expect(page.getByRole("alert")).toContainText("cambió mientras la veías");
  await page.getByRole("button", { name: "Cargar la versión actual" }).click();
  await expect(page.getByText("Otra persona la suspendió.")).toBeVisible();
  await expect(page.getByRole("alert")).toHaveCount(0);
});

test("reopens a closed organization", async ({ page }) => {
  const api = await openConsole(page, `/organizations/${cedarId}`);
  await expect(page.getByRole("button", { name: "Reactivar" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Nombrar administrador" })).toHaveCount(0);
  await expect(page.getByText("Para nombrar un administrador, primero reábrela.")).toBeVisible();
  // Closing first does not avoid being blocked.
  await expect(page.getByRole("button", { name: "Suspender" })).toBeVisible();
  await expectAccessible(page);

  await page.getByRole("button", { name: "Reabrir" }).click();
  const dialog = page.getByRole("dialog", { name: "Reabrir Cedar" });
  await expect(dialog).toContainText("Se encienden las aplicaciones que se apagaron al cerrarla");
  await expectAccessible(page);
  await confirm(dialog, "Reabrir", { reason: "Lo pidió Iris." });
  await expect(page.getByRole("status").filter({ hasText: "Cedar quedó activa" })).toBeFocused();
  await expect(page.getByRole("button", { name: "Reabrir" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Nombrar administrador" })).toBeVisible();
  expect(api.changes).toEqual([{ action: "reopen", body: { reason: "Lo pidió Iris." }, proof: "single-use-proof" }]);
});

test("an administrator without access to the panel is told apart from an inactive account", async ({ page }) => {
  const api = await openConsole(page, "/");
  api.organizations[0]!.members = [member("Ana Ruiz", "Administrator", true, false), member("Leo Paz", "Reader", false)];
  await page.goto(`/admin-v2/organizations/${acmeId}`);
  const team = page.getByRole("table", { name: "Equipo" }).getByRole("row");
  await expect(team.filter({ hasText: "ana@acme.test" })).toContainText("ActivaSin acceso al panel");
  await expect(team.filter({ hasText: "leo@acme.test" })).toContainText("Inactiva");
  await expect(team.filter({ hasText: "leo@acme.test" })).not.toContainText("Sin acceso al panel");
  await expect(page.getByText("Nadie puede administrar esta empresa: no tiene ningún administrador que pueda entrar al panel.")).toBeVisible();
  await expect(page.getByText("ningún administrador con la cuenta activa")).toHaveCount(0);
  await expectAccessible(page);
});

test("appoints an administrator and explains when the account is not eligible", async ({ page }) => {
  const api = await openConsole(page, `/organizations/${birchId}`);
  await page.getByRole("button", { name: "Nombrar administrador" }).click();
  const dialog = page.getByRole("dialog", { name: "Nombrar administrador de Birch" });
  await expect(dialog.getByLabel("Correo de la persona")).toBeFocused();
  await expectAccessible(page);
  await confirm(dialog, "Nombrar", { email: "sin-arroba", reason: "Se quedó sola." });
  await expect(dialog.getByText("Escribe un correo válido.")).toBeVisible();
  await expect(dialog.getByLabel("Correo de la persona")).toBeFocused();
  expect(api.purposes).toEqual([]);

  await confirm(dialog, "Nombrar", { email: "nadie@acme.test", reason: "Se quedó sola." });
  await expect(dialog.getByRole("alert")).toContainText("una cuenta de AuthCenter activa y con el correo confirmado");
  await expect(dialog.getByRole("alert")).not.toContainText("English");
  await expect(dialog.getByLabel("Correo de la persona")).toHaveValue("nadie@acme.test");
  await expect(dialog.getByLabel("Motivo")).toHaveValue("Se quedó sola.");
  api.refuseWith = "PANEL_ACCESS_WITHDRAWN";
  await confirm(dialog, "Nombrar", { email: "eva.nueva@acme.test", reason: "Se quedó sola." });
  await expect(dialog.getByRole("alert")).toContainText("se le retiró el acceso al panel de empresas");

  await confirm(dialog, "Nombrar", { email: " eva.nueva@acme.test ", reason: "Se quedó sola." });
  await expect(dialog).toBeHidden();
  await expect(page.getByRole("status").filter({ hasText: /^eva\.nueva@acme\.test ya administra «Birch.*»\.$/ })).toBeFocused();
  await expect(page.getByRole("table", { name: "Equipo" })).toContainText("Eva Nueva");
  await expect(page.getByText("Nadie puede administrar esta empresa")).toHaveCount(0);
  expect(api.changes.at(-1)).toEqual({ action: "administrators", body: { email: "eva.nueva@acme.test", reason: "Se quedó sola." }, proof: "single-use-proof" });
});

test("the failure of a dialog taller than the screen is brought into view", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 664 });
  await openConsole(page, `/organizations/${birchId}`);
  await page.getByRole("button", { name: "Nombrar administrador" }).click();
  const dialog = page.getByRole("dialog", { name: "Nombrar administrador de Birch" });
  await dialog.getByLabel("Correo de la persona").fill("nadie@acme.test");
  await dialog.getByLabel("Motivo").fill("Se quedó sola.");
  await dialog.getByLabel("Tu contraseña actual").fill("Secret123!");
  await page.keyboard.press("Enter");
  await expect(dialog.getByRole("alert")).toContainText("una cuenta de AuthCenter activa");
  await expect(dialog.getByRole("alert")).toBeInViewport({ ratio: 1 });
});

test("until the current version is read no action is offered, and a failed read says so", async ({ page }) => {
  const api = await openConsole(page, `/organizations/${acmeId}`);
  api.refuseWith = "ORGANIZATION_STATE_INVALID";
  await page.getByRole("button", { name: "Suspender" }).click();
  await confirm(page.getByRole("dialog"), "Suspender", { reason: "Impago." });
  const alert = page.getByRole("alert");
  await expect(alert).toContainText("cambió mientras la veías");
  for (const name of ["Suspender", "Nombrar administrador"]) await expect(page.getByRole("button", { name })).toBeDisabled();

  let failing = true;
  await page.route(`**/api/organization-administration/${acmeId}`, (route) => failing ? json(route, refusal("RATE_LIMIT_EXCEEDED"), 429) : route.fallback());
  await alert.getByRole("button", { name: "Cargar la versión actual" }).click();
  await expect(alert).toContainText("Hay demasiadas solicitudes");
  await expect(page.getByRole("button", { name: "Suspender" })).toBeDisabled();
  await expectAccessible(page);

  failing = false;
  await alert.getByRole("button", { name: "Cargar la versión actual" }).click();
  await expect(page.getByRole("status").filter({ hasText: "Ya ves la versión actual" })).toBeFocused();
  await expect(alert).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Suspender" })).toBeEnabled();
});

test("the history of an organization tells where the changes of its team are", async ({ page }) => {
  await openConsole(page, `/organizations/${acmeId}`);
  await expect(page.getByRole("link", { name: "Ver historial de su estado" })).toHaveAttribute("href", `/admin-v2/system-log?entity=Organization&entityId=${acmeId}`);
  await expect(page.getByRole("link", { name: "Ver cambios en los equipos de todas las empresas" })).toHaveAttribute("href", "/admin-v2/system-log?entity=OrganizationMember");
  await expect(page.getByRole("link", { name: "Ver historial", exact: true })).toHaveCount(0);
});

test("a filter whose organizations could not be read does not say that the chosen one does not exist", async ({ page }) => {
  await openConsole(page, "/");
  await page.route((url) => url.pathname === "/api/organization-administration", (route) => json(route, refusal("FORBIDDEN"), 403));
  await page.goto(`/admin-v2/applications?organizationId=${acmeId}`);
  const filter = page.getByRole("combobox", { name: "Empresa" });
  await expect(filter.getByRole("option", { selected: true })).toHaveText("No pudimos cargar las empresas");
  await expect(filter).toHaveValue(acmeId);
});

test("the policies of an external application are only consulted", async ({ page }) => {
  await openConsole(page, "/access-policies");
  await expect(page.getByRole("row", { name: /Tienda Acme/ }).getByRole("link")).toHaveText("Consultar");
  await expect(page.getByRole("row", { name: /TIENDITAPP/ }).getByRole("link")).toHaveText("Administrar política");
});

test("hides the section without its permission, and the actions without the write one", async ({ page }, testInfo) => {
  await openConsole(page, `/organizations/${acmeId}`, without("AUTHCENTER_ORGANIZATIONS_WRITE"));
  await expect(page.getByRole("heading", { level: 1, name: "Acme" })).toBeVisible();
  for (const name of ["Suspender", "Reactivar", "Reabrir", "Nombrar administrador"]) await expect(page.getByRole("button", { name })).toHaveCount(0);
  if (testInfo.project.name === "chromium-mobile") await page.getByRole("button", { name: "Abrir navegación" }).click();
  await expect(page.getByRole("navigation").getByRole("link", { name: "Empresas" }).first()).toBeVisible();

  await page.unrouteAll();
  const api = await openConsole(page, "/organizations", without("AUTHCENTER_ORGANIZATIONS_READ", "AUTHCENTER_ORGANIZATIONS_WRITE"));
  await expect(page.getByRole("heading", { name: "Acceso restringido" })).toBeVisible();
  if (testInfo.project.name === "chromium-mobile") await page.getByRole("button", { name: "Abrir navegación" }).click();
  await expect(page.getByRole("link", { name: "Aplicaciones", exact: true }).first()).toBeVisible();
  await expect(page.getByRole("link", { name: "Empresas" })).toHaveCount(0);
  expect(api.queries.organizations).toEqual([]);

  // Nor does the rest of the console offer what the person cannot open.
  await page.goto("/admin-v2/applications");
  await expect(page.getByRole("heading", { name: "Tienda Acme" })).toBeVisible();
  await expect(page.getByRole("combobox", { name: "Empresa" })).toHaveCount(0);
  await page.goto(`/admin-v2/applications/${externalId}`);
  await expect(page.getByText("Esta aplicación es de Acme. Sólo su equipo la cambia.", { exact: true })).toBeVisible();
  await expect(page.getByRole("link", { name: "Acme", exact: true })).toHaveCount(0);
});

test("an external application is shown with its organization and cannot be edited", async ({ page }) => {
  await openConsole(page, "/applications");
  const card = page.getByRole("article").filter({ hasText: "Tienda Acme" });
  await expect(card).toContainText("Empresa: Acme");
  await expect(card.getByRole("button", { name: "Branding", includeHidden: true })).toHaveCount(0);
  // The narrow layout hides this button.
  await expect(page.getByRole("article").filter({ hasText: "TIENDITAPP" }).getByRole("button", { name: "Branding", includeHidden: true })).toHaveCount(1);

  for (const [list, path, heading] of [
    ["applications", `/applications/${externalId}`, "Tienda Acme"],
    ["oauth-clients", "/oauth-clients/acme-web", "Web de Tienda Acme"],
    ["roles", `/roles/${externalRole.id}`, "Cajero"]
  ] as const) {
    if (list !== "applications") {
      await page.goto(`/admin-v2/${list}`);
      const row = page.getByRole("row").filter({ hasText: "Acme" });
      await expect(row).toContainText("Empresa: Acme");
      await expect(row.getByRole("link", { name: "Consultar" })).toBeVisible();
    }
    await page.goto(`/admin-v2${path}`);
    await expect(page.getByRole("heading", { level: 1, name: heading })).toBeVisible();
    await expect(page.getByText(notice, { exact: true })).toBeVisible();
    await expect(page.getByRole("link", { name: "Acme", exact: true })).toHaveAttribute("href", `/admin-v2/organizations/${acmeId}`);
    await expect(page.getByRole("button", { name: /Guardar|Desactivar|Activar|Rotar|Editar|Agregar/ })).toHaveCount(0);
    await expect(page.getByLabel("Nombre", { exact: true })).toBeDisabled();
    await expect(page.getByText(/Solicita (el permiso )?AUTHCENTER/)).toHaveCount(0);
    await expectAccessible(page);
  }

  // Nor can anything new be hung from it.
  for (const path of ["/oauth-clients/new", "/roles/new", "/permissions/new", "/api-resources/new"]) {
    await page.goto(`/admin-v2${path}`);
    const select = page.getByLabel(/^Aplicación/).first();
    await expect(select.getByRole("option", { name: /Tiendit/ })).toHaveCount(1);
    await expect(select.getByRole("option", { name: /Acme/ })).toHaveCount(0);
  }
});

test("filters applications and clients by organization", async ({ page }) => {
  const api = await openConsole(page, "/applications");
  await expect(page.getByRole("article")).toHaveCount(2);
  await page.getByRole("combobox", { name: "Empresa" }).selectOption({ label: "Acme" });
  await expect(page.getByRole("article")).toHaveCount(1);
  await expect(page).toHaveURL(new RegExp(`organizationId=${acmeId}`));
  expect(api.queries.applications.at(-1)!.get("organizationId")).toBe(acmeId);
  await page.getByRole("combobox", { name: "Empresa" }).selectOption({ label: "Birch" });
  await expect(page.getByText("Esta empresa no tiene aplicaciones.")).toBeVisible();
  await expectAccessible(page);

  await page.goto("/admin-v2/oauth-clients");
  const rows = page.getByRole("table", { name: "OAuth clients" }).getByRole("row");
  await expect(rows).toHaveCount(3);
  await page.getByRole("combobox", { name: "Empresa" }).selectOption({ label: "Acme" });
  await expect(rows).toHaveCount(2);
  expect(api.queries.clients.at(-1)!.get("organizationId")).toBe(acmeId);
  await expectAccessible(page);

  // The organization's own page leads to both lists, already filtered.
  await page.goto(`/admin-v2/organizations/${acmeId}`);
  await page.getByRole("link", { name: "Ver sus OAuth clients" }).click();
  await expect(rows).toHaveCount(2);
});

test("what hangs from an external application is read-only too", async ({ page }) => {
  await openConsole(page, "/");
  const id = "55555555-5555-4555-8555-555555555555";
  const common = { id, applicationSystemId: externalId, applicationCode: "ACME-SHOP", applicationName: "Tienda Acme", name: "De Acme", description: null, isActive: true, createdAt: "2026-08-11T00:00:00Z", updatedAt: null, version: 1 };
  const provider = { ...common, protocol: "Oidc", issuer: "https://login.acme.test", discoveryEndpoint: null, clientId: "acme", oidcCallbackUrl: null, hasClientSecret: true, samlSingleSignOnUrl: null, samlSigningCertificateThumbprint: null, jitProvisioningEnabled: false, accountLinkingMode: "Disabled" };
  const records: [path: string, api: string, answer: unknown][] = [
    [`/permissions/${id}`, `/api/permissions/${id}`, { ...common, code: "ACME_READ" }],
    [`/access-policies/${externalId}`, `/api/access-policies/applications/${externalId}/versions`, [{ id, applicationSystemId: externalId, versionNumber: 1, status: "Draft", ruleCount: 0, createdAt: common.createdAt, publishedAt: null }]],
    [`/api-resources/${id}`, `/api/api-resources/${id}`, { ...common, identifier: "https://api.acme.test", displayName: "API de Acme", scopes: [{ id, name: "acme.read", displayName: "Leer", description: null }] }],
    [`/saml-apps/${id}`, `/api/saml/service-providers/${id}`, { ...common, entityId: "https://sp.acme.test", assertionConsumerServiceUrls: ["https://sp.acme.test/acs"], singleLogoutServiceUrl: null, nameIdFormat: "urn:oasis:names:tc:SAML:1.1:nameid-format:emailAddress", signingCertificate: null, requireSignedRequests: false, encryptionCertificate: null, encryptAssertions: false, signResponse: true, attributes: [], allowIdpInitiated: false, defaultRelayState: null, launchUrl: null, assertionLifetimeMinutes: 5 }],
    [`/provisioning-tokens/${id}`, `/api/provisioning-tokens/${id}`, { ...common, scopes: ["scim:users:read"], status: "active", expiresAt: "2027-08-11T00:00:00Z", lastUsedAt: null, revokedAt: null }],
    [`/profile-mappings/${id}`, `/api/lifecycle/profile-mappings/${id}`, { ...common, sourceSystem: "Scim", sourcePath: "title", targetAttributeDefinitionId: id, targetAttributeName: "Puesto", isAuthoritative: true }],
    [`/event-hooks/${id}`, `/api/event-hooks/${id}`, { ...common, url: "https://hooks.acme.test", eventTypes: ["USER_CREATED"], isVerified: true, verifiedAt: null, previousSecretExpiresAt: null }],
    [`/federation/providers/${id}`, "/api/federation/providers", [provider]],
    [`/federation?applicationId=${externalId}`, "/api/federation/providers", [provider]]
  ];
  for (const path of ["/api/profile-schema", "/api/federation/routing-rules", `/api/access-policies/applications/${externalId}`]) await page.route((url) => url.pathname === path, (route) => json(route, []));
  await page.route("**/api/event-hooks/event-types", (route) => json(route, [{ type: "USER_CREATED", category: "users" }]));
  const none = { total: 0, failed: 0 };
  await page.route(`**/api/provisioning-tokens/${id}/diagnostics`, (route) => json(route, { tokenId: id, lastUsedAt: null, lastSucceededAt: null, lastFailedAt: null, last24Hours: none, last7Days: none, failures: [] }));
  for (const [path, api, answer] of records) {
    await page.route((url) => url.pathname === api, (route) => json(route, answer));
    await page.goto(`/admin-v2${path}`);
    await expect(page.getByText(notice, { exact: true }), path).toBeVisible();
    await expect(page.getByRole("button", { name: /Guardar|Desactivar|Activar|Rotar|Revocar|Eliminar|Editar|Verificar|Publicar|Agregar|Quitar|Nueva|Crear/ }).and(page.locator(":enabled")), path).toHaveCount(0);
    await expect(page.getByRole("link", { name: /^Nuevo|Editar/ }), path).toHaveCount(0);
    // It is not their permissions that are missing.
    if (/event-hooks|providers/.test(path)) await expect(page.getByText(/No tienes permisos de escritura|Tu acceso es de sólo lectura/), path).toHaveCount(0);
    await expectNoAxeViolations(page);
    // Every panel of the page read its answer: none of them replaced the page with an error.
    await page.waitForLoadState("networkidle");
    await expect(page.getByText(notice, { exact: true }), path).toBeVisible();
  }
});

test("access to an external application stays as it is and is not offered", async ({ page }) => {
  await openConsole(page, "/");
  const id = "66666666-6666-4666-8666-666666666666";
  const pendingApplication = { ...externalApplication, id: "88888888-8888-4888-8888-888888888888", code: "ACME-CRM", name: "CRM Acme" };
  const internalPending = { ...internalApplication, id: "99999999-9999-4999-8999-999999999999", code: "BLOG", name: "Blog" };
  await page.route((url) => url.pathname === "/api/applications", (route) => json(route, paged([internalApplication, internalPending, externalApplication, pendingApplication])));
  const assignment = (application: { id: string; code: string; name: string }, directAccessStatus: "Active" | "Pending") => ({
    applicationId: application.id, applicationCode: application.code, applicationName: application.name, isApplicationActive: true, isDirect: true, directAccessStatus, isEffective: directAccessStatus === "Active", inheritedFromGroups: []
  });
  const user = {
    id, fullName: "Ana Ruiz", email: "ana@acme.test", pictureUrl: null, isActive: true, isExternalUser: false, hasLocalPassword: true, mustChangePassword: false, mfaEnabled: false, createdAt: "2026-08-11T00:00:00Z", lastLoginAt: null,
    roles: ["Cajero"], applications: ["ACME-SHOP"], applicationAccesses: [], groupMemberships: [], version: 1,
    applicationAssignments: [assignment(externalApplication, "Active"), assignment(pendingApplication, "Pending"), assignment(internalPending, "Pending")],
    roleAssignments: [{ roleId: externalRole.id, roleName: "Cajero", applicationId: externalId, applicationCode: "ACME-SHOP", isRoleActive: true, isSystemRole: false, isDirect: true, isEffective: true, inheritedFromGroups: [] }]
  };
  let saved: unknown;
  await page.route(`**/api/users/${id}/profile`, (route) => json(route, { userId: id, isValid: true, missingRequiredAttributes: [], attributes: [] }));
  await page.route("**/api/profile-schema", (route) => json(route, []));
  await page.route(`**/api/users/${id}`, (route) => json(route, user));
  await page.route(`**/api/users/${id}/access`, (route) => { saved = route.request().postDataJSON(); return json(route, user); });
  await page.goto(`/admin-v2/users/${id}`);
  for (const name of [/Tienda Acme.*Empresa: Acme/, /Cajero/]) {
    await expect(page.getByRole("checkbox", { name })).toBeChecked();
    await expect(page.getByRole("checkbox", { name })).toBeDisabled();
  }
  // Who waits to enter is decided by the organization's team.
  const pending = (name: string) => page.locator(".assignment-item").filter({ hasText: name });
  await expect(pending("CRM Acme")).toBeVisible();
  await expect(pending("CRM Acme").getByRole("button")).toHaveCount(0);
  await expect(pending("Blog").getByRole("button")).toHaveText(["Aprobar", "Revocar"]);
  // What it has there goes back unchanged: the server refuses anything else.
  await page.getByRole("checkbox", { name: /Tiendit/ }).check();
  await page.getByRole("button", { name: "Guardar acceso directo" }).click();
  await expect(page.getByText("acceso directo", { exact: false }).first()).toBeVisible();
  await expect.poll(() => saved).toEqual({ applicationSystemIds: [externalId, applicationId], roleIds: [externalRole.id] });

  const group = {
    id, name: "Ventas", description: null, isActive: true, createdAt: "2026-08-11T00:00:00Z", updatedAt: null, memberCount: 0, version: 1,
    applications: [{ id: externalId, code: "ACME-SHOP", name: "Tienda Acme", isActive: true }], roles: [{ id: externalRole.id, name: "Cajero", applicationSystemId: externalId, isActive: true }]
  };
  saved = undefined;
  await page.route(`**/api/groups/${id}`, (route) => json(route, group));
  await page.route(`**/api/groups/${id}/access`, (route) => { saved = route.request().postDataJSON(); return json(route, group); });
  await page.goto(`/admin-v2/groups/${id}`);
  for (const name of [/Tienda Acme.*Empresa: Acme/, /Cajero/]) {
    await expect(page.getByRole("checkbox", { name })).toBeChecked();
    await expect(page.getByRole("checkbox", { name })).toBeDisabled();
  }
  await expect(page.getByRole("checkbox", { name: /CRM Acme/ })).toHaveCount(0);
  await page.getByRole("checkbox", { name: /Tiendit/ }).check();
  await page.getByRole("button", { name: "Guardar acceso heredado" }).click();
  await expect.poll(() => saved).toEqual({ applicationSystemIds: [externalId, applicationId], roleIds: [externalRole.id] });
});

/** The list of applications, held or refused until the test decides: it says who owns each one. */
async function holdApplications(page: Page) {
  let answer!: (status: number) => void;
  let waiting = new Promise<number>((resolve) => { answer = resolve; });
  await page.route((url) => url.pathname === "/api/applications", async (route) => {
    const status = await waiting;
    await json(route, status === 200 ? paged([internalApplication, externalApplication]) : refusal("FORBIDDEN"), status);
  });
  return { answer: (status: number) => answer(status), again: () => { waiting = Promise.resolve(200); } };
}

const ownersUnknown = "No pudimos comprobar qué aplicaciones son de una empresa";

test("nothing external can be changed while it is not known whose it is", async ({ page }) => {
  await openConsole(page, "/");
  const id = "55555555-5555-4555-8555-555555555555";
  const common = { id, applicationSystemId: externalId, applicationCode: "ACME-SHOP", applicationName: "Tienda Acme", name: "De Acme", description: null, isActive: true, createdAt: "2026-08-11T00:00:00Z", updatedAt: null, version: 1 };
  const provider = { ...common, protocol: "Oidc", issuer: "https://login.acme.test", discoveryEndpoint: null, clientId: "acme", oidcCallbackUrl: null, hasClientSecret: true, samlSingleSignOnUrl: null, samlSigningCertificateThumbprint: null, jitProvisioningEnabled: false, accountLinkingMode: "Disabled" };
  const answers: Record<string, unknown> = {
    [`/api/event-hooks/${id}`]: { ...common, url: "https://hooks.acme.test", eventTypes: ["USER_CREATED"], isVerified: true, verifiedAt: null, previousSecretExpiresAt: null },
    "/api/event-hooks/event-types": [{ type: "USER_CREATED", category: "users" }],
    "/api/federation/providers": [provider],
    "/api/federation/routing-rules": [], "/api/profile-schema": [],
    [`/api/users/${id}`]: {
      id, fullName: "Ana Ruiz", email: "ana@acme.test", pictureUrl: null, isActive: true, isExternalUser: false, hasLocalPassword: true, mustChangePassword: false, mfaEnabled: false, createdAt: "2026-08-11T00:00:00Z", lastLoginAt: null,
      roles: [], applications: [], applicationAccesses: [], groupMemberships: [], version: 1, roleAssignments: [],
      applicationAssignments: [{ applicationId: externalId, applicationCode: "ACME-SHOP", applicationName: "Tienda Acme", isApplicationActive: true, isDirect: true, directAccessStatus: "Pending", isEffective: false, inheritedFromGroups: [] }]
    },
    [`/api/users/${id}/profile`]: { userId: id, isValid: true, missingRequiredAttributes: [], attributes: [] },
    [`/api/groups/${id}`]: { ...common, name: "Ventas", memberCount: 0, applications: [{ id: externalId, code: "ACME-SHOP", name: "Tienda Acme", isActive: true }], roles: [] }
  };
  await page.route((url) => url.pathname in answers, (route) => json(route, answers[new URL(route.request().url()).pathname]));

  const pages: [path: string, shown: string | RegExp, writes: RegExp][] = [
    [`/event-hooks/${id}`, "Destino", /Guardar|Verificar|Rotar/],
    [`/federation/providers/${id}`, "Identidad", /Guardar|Eliminar|Verificar y/],
    [`/federation?applicationId=${externalId}`, "Routing rules", /Nueva regla|orden|Editar|Eliminar/],
    [`/users/${id}`, "Accesos pendientes", /Aprobar|Revocar|Guardar acceso/],
    [`/groups/${id}`, "Acceso heredado", /Guardar acceso/]
  ];
  for (const [path, shown, writes] of pages) {
    const applications = await holdApplications(page);
    await page.goto(`/admin-v2${path}`);
    const offered = page.getByRole("button", { name: writes }).and(page.locator(":enabled"));
    await expect(page.locator("main")).not.toBeEmpty();
    await expect(offered, path).toHaveCount(0);
    applications.answer(403);
    await expect(page.getByRole("alert"), path).toContainText(ownersUnknown);
    await expect(page.getByRole("heading", { name: shown, exact: true }), path).toBeVisible();
    await expect(offered, path).toHaveCount(0);
    await expect(page.getByRole("link", { name: "Nuevo proveedor" })).toHaveCount(0);
    await expectAccessible(page);

    applications.again();
    await page.getByRole("alert").getByRole("button", { name: "Reintentar" }).click();
    await expect(page.getByRole("alert"), path).toHaveCount(0);
    await expect(page.getByText(/Esta aplicación es de Acme|Empresa: Acme/).first(), path).toBeVisible();
  }
});

test("who cannot read applications still changes what hangs from the internal ones", async ({ page }) => {
  await openConsole(page, "/", without("AUTHCENTER_APPLICATIONS_READ"));
  const id = "55555555-5555-4555-8555-555555555555";
  await page.route((url) => url.pathname === "/api/applications", (route) => json(route, refusal("FORBIDDEN"), 403));
  await page.route("**/api/event-hooks/event-types", (route) => json(route, [{ type: "USER_CREATED", category: "users" }]));
  await page.route(`**/api/event-hooks/${id}`, (route) => json(route, { id, applicationSystemId: applicationId, applicationName: "Tiendit", name: "Interno", url: "https://hooks.example.test", eventTypes: ["USER_CREATED"], isVerified: true, isActive: true, createdAt: "2026-12-20T10:00:00Z", verifiedAt: null, version: 1, previousSecretExpiresAt: null }));
  await page.goto(`/admin-v2/event-hooks/${id}`);
  await expect(page.getByRole("button", { name: "Guardar cambios" })).toBeEnabled();
  await expect(page.getByText(ownersUnknown)).toHaveCount(0);
  for (const path of ["/api/profile-schema", "/api/federation/providers", "/api/federation/routing-rules"]) await page.route((url) => url.pathname === path, (route) => json(route, []));
  // Only what this page asks for, not the previous one. What StrictMode cancels on mounting does not finish, and may not even leave.
  let refused = 0;
  page.on("requestfinished", (request) => {
    if (new URL(request.url()).pathname === "/api/applications" && request.headers()["referer"]?.includes("/admin-v2/federation")) refused++;
  });
  await page.goto(`/admin-v2/federation?applicationId=${applicationId}`);
  await expect(page.getByText("Sin routing rules")).toBeVisible();
  await expect(page.getByRole("link", { name: "Nuevo proveedor" })).toBeVisible();
  // This page asks for the list all the same, and the notice would come once the retry is refused too.
  await expect.poll(() => refused).toBe(2);
  await page.waitForTimeout(300);
  await expect(page.getByText(ownersUnknown)).toHaveCount(0);
});

test("the requests of an external application show its organization and cannot be decided", async ({ page }) => {
  await openConsole(page, "/");
  const request = (fullName: string, application: typeof internalApplication | typeof externalApplication, overrides = {}) => ({
    id: `request-${fullName}`, requester: { id: `user-${fullName}`, fullName, email: `${fullName.toLowerCase()}@acme.test`, isActive: true }, applicationSystemId: application.id, applicationCode: application.code, applicationName: application.name,
    roleId: null, roleName: null, source: "Registration", status: "Pending", justification: null, createdAt: "2026-12-20T10:00:00Z", expiresAt: null, decidedAt: null, decidedBy: null, decisionComment: null, version: 0, ...overrides
  });
  await page.route((url) => url.pathname === "/api/governance/access-requests", (route) => json(route, paged([request("Rita", internalApplication), request("Leo", externalApplication)])));
  const applications = await holdApplications(page);
  const internal = page.getByRole("row", { name: /Rita/ });
  const external = page.getByRole("row", { name: /Leo/ });

  await page.goto("/admin-v2/access-requests");
  await expect(external).toBeVisible();
  // Until it is known whose each application is, nothing is offered; not either when it cannot be known.
  await expect(page.getByRole("row").getByRole("button")).toHaveCount(0);
  applications.answer(403);
  await expect(page.getByRole("alert")).toContainText(ownersUnknown);
  await expect(page.getByRole("row").getByRole("button")).toHaveCount(0);
  await expectAccessible(page);

  applications.again();
  await page.getByRole("alert").getByRole("button", { name: "Reintentar" }).click();
  await expect(internal.getByRole("button", { name: /Aprobar/ })).toBeVisible();
  await expect(internal.getByRole("button", { name: /Rechazar/ })).toBeVisible();
  await expect(internal).not.toContainText("Empresa:");
  await expect(external).toContainText("Empresa: Acme");
  await expect(external.getByRole("button")).toHaveCount(0);
  await expect(page.getByRole("alert")).toHaveCount(0);
  await expectAccessible(page);
});

test("the deliveries of an external application's hook cannot be replayed", async ({ page }) => {
  await openConsole(page, "/");
  const hook = (name: string, applicationSystemId: string | null) => ({
    id: `hook-${name}`, applicationSystemId, applicationName: null, name, url: "https://hooks.example.test", eventTypes: ["USER_CREATED"], isVerified: true, isActive: true, createdAt: "2026-12-20T10:00:00Z", verifiedAt: null, version: 1, previousSecretExpiresAt: null
  });
  const delivery = (name: string) => ({
    id: `delivery-${name}`, eventId: `event-${name}`, eventType: "USER_CREATED", hookId: `hook-${name}`, hookName: name, status: "dead-letter", attemptCount: 8, createdAt: "2026-12-20T10:00:00Z", nextAttemptAt: "2026-12-20T10:00:00Z", deliveredAt: null, deadLetteredAt: "2026-12-20T10:00:00Z", lastError: "HTTP 503", payload: "{}"
  });
  let releaseHooks!: () => void;
  const hooks = new Promise<void>((resolve) => { releaseHooks = resolve; });
  await page.route((url) => url.pathname === "/api/event-hooks", async (route) => { await hooks; await json(route, paged([hook("global", null), hook("interno", applicationId), hook("externo", externalId)])); });
  await page.route((url) => url.pathname === "/api/event-hooks/deliveries", (route) => json(route, paged([delivery("global"), delivery("interno"), delivery("externo")])));
  for (const name of ["global", "interno", "externo"]) await page.route(`**/api/event-hooks/deliveries/delivery-${name}`, (route) => json(route, delivery(name)));
  const applications = await holdApplications(page);
  const replay = (name: string) => page.getByRole("row", { name: new RegExp(`event-${name}`) }).getByRole("button", { name: /Reintentar entrega/ });
  const detail = page.getByRole("dialog", { name: "USER_CREATED" });
  async function expectDetail(name: string, replays: number) {
    await page.getByRole("button", { name: `Detalle de USER_CREATED event-${name}` }).click();
    await expect(detail).toContainText(`event-${name}`);
    await expect(detail.getByRole("button", { name: "Reintentar entrega" })).toHaveCount(replays);
    await detail.getByRole("button", { name: "Cerrar" }).click();
    await expect(detail).toBeHidden();
  }

  await page.goto("/admin-v2/event-hooks/deliveries");
  await expect(page.getByRole("row", { name: /event-externo/ })).toBeVisible();
  await expect(page.getByRole("button", { name: /Reintentar entrega/ })).toHaveCount(0);
  await expectDetail("global", 0);

  // A hook of the whole platform belongs to no application: nothing else is needed to know it.
  releaseHooks();
  await expect(replay("global")).toBeVisible();
  await expect(page.getByRole("button", { name: /Reintentar entrega/ })).toHaveCount(1);
  applications.answer(403);
  await expect(page.getByRole("alert")).toContainText(ownersUnknown);
  await expect(page.getByRole("button", { name: /Reintentar entrega/ })).toHaveCount(1);
  await expectDetail("interno", 0);

  applications.again();
  await page.getByRole("alert").getByRole("button", { name: "Reintentar" }).click();
  await expect(replay("interno")).toBeVisible();
  await expect(replay("externo")).toHaveCount(0);
  await expect(page.getByRole("row", { name: /event-externo/ })).toContainText("Empresa: Acme");
  await expectDetail("interno", 1);
  await expectDetail("externo", 0);
  await expectAccessible(page);
});

test("an organization without applications has no section for them", async ({ page }) => {
  await openConsole(page, `/organizations/${acmeId}`);
  await expect(page.getByRole("heading", { name: "Sus aplicaciones" })).toBeVisible();
  await page.goto(`/admin-v2/organizations/${birchId}`);
  await expect(page.getByRole("heading", { level: 1, name: "Birch" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Equipo" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Sus aplicaciones" })).toHaveCount(0);
  await expect(page.getByText("No tiene aplicaciones")).toHaveCount(0);
});

test("shows the domains of an organization and which applications are in production, only to be read", async ({ page }) => {
  const api = await openConsole(page, "/");
  const [acme] = api.organizations;
  acme!.domains = [
    { name: "acme.test", state: "Verified", verifiedAt: "2026-12-20T18:00:00Z", lostAt: null, losesOn: null },
    { name: "dudoso.test", state: "Verified", verifiedAt: "2026-12-10T18:00:00Z", lostAt: null, losesOn: "2027-01-07T18:00:00Z" },
    { name: "nuevo.test", state: "Pending", verifiedAt: null, lostAt: null, losesOn: null },
    { name: "viejo.test", state: "Lost", verifiedAt: "2026-10-01T18:00:00Z", lostAt: "2026-12-24T18:00:00Z", losesOn: null }
  ];
  acme!.applications.push({ id: "44444444-4444-4444-8444-444444444444", code: "ACME-CRM", name: "CRM Acme", isActive: true, productionAt: "2026-12-21T18:00:00Z" });
  await page.goto(`/admin-v2/organizations/${acmeId}`);

  const domains = page.getByRole("table", { name: "Dominios" }).getByRole("row");
  await expect(domains).toHaveCount(5);
  await expect(domains.nth(1)).toHaveText(/^acme\.testComprobado20 dic 2026/);
  // As the company sees it, and until when.
  await expect(domains.nth(2)).toHaveText(/^dudoso\.testPor revisarDejará de estar comprobado el 7 ene 2027 si no vemos su registro10 dic 2026/);
  await expect(domains.nth(3)).toHaveText("nuevo.testSin comprobar—");
  await expect(domains.nth(4)).toHaveText(/^viejo\.testYa no está comprobado24 dic 2026/);
  // Ordinary names leave the state in view, on a phone too.
  const table = (await page.getByRole("region", { name: "Dominios, desplazamiento horizontal" }).boundingBox())!;
  for (const state of [domains.nth(4).getByText("Ya no está comprobado"), domains.nth(2).getByText("Dejará de estar comprobado")]) {
    const { x, width } = (await state.boundingBox())!;
    expect(x + width).toBeLessThanOrEqual(table.x + table.width);
  }
  const applications = page.getByRole("table", { name: "Aplicaciones" }).getByRole("row");
  await expect(applications.filter({ hasText: "CRM Acme" })).toContainText("En producciónDesde 21 dic 2026");
  await expect(applications.filter({ hasText: "Tienda Acme" })).toContainText("En pruebas");
  await expect(page.getByRole("region", { name: "Dominios", exact: true }).getByRole("button")).toHaveCount(0);
  await expectAccessible(page);

  await page.goto(`/admin-v2/organizations/${birchId}`);
  await expect(page.getByRole("heading", { level: 1, name: "Birch" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Dominios" })).toHaveCount(0);
});

test("a very long domain wraps, and leaves its state in view", async ({ page }, testInfo) => {
  const api = await openConsole(page, "/");
  const long = `${[63, 63, 54].map((length) => "w".repeat(length)).join(".")}.test`;
  api.organizations[0]!.domains = [{ name: long, state: "Lost", verifiedAt: "2026-10-01T18:00:00Z", lostAt: "2026-12-24T18:00:00Z", losesOn: null }, { name: "sucursal.acme.com.mx", state: "Verified", verifiedAt: "2026-12-20T18:00:00Z", lostAt: null, losesOn: null }];
  await page.goto(`/admin-v2/organizations/${acmeId}`);
  const table = page.getByRole("region", { name: "Dominios, desplazamiento horizontal" });
  const { x, width } = (await table.boundingBox())!;
  // On a phone the domain alone: the state, which does not wrap, takes half of the screen.
  const inView = (await table.getByText(testInfo.project.name === "chromium-mobile" ? long : "Ya no está comprobado").boundingBox())!;
  expect(inView.x + inView.width).toBeLessThanOrEqual(x + width);
  // An ordinary one is not broken in pieces to make room.
  expect((await table.getByText("sucursal.acme.com.mx").boundingBox())!.height).toBeLessThan(30);
  await expectAccessible(page);
});

test("the reviews and incompatible roles of an external application are read-only", async ({ page }) => {
  await openConsole(page, "/");
  const id = "77777777-7777-4777-8777-777777777777";
  const review = (applicationSystemId: string) => ({
    id, name: "Trimestral", applicationSystemId, applicationCode: "X", applicationName: "X", status: "Active", createdAt: "2026-12-20T10:00:00Z", dueAt: "2027-01-20T10:00:00Z", completedAt: null, revokeUnreviewed: true, recurrenceMonths: null, previousCampaignId: null,
    totalItems: 1, pendingItems: 1, keptItems: 0, revokedItems: 0, remediationItems: 0, reviewers: [], version: 1
  });
  const role = (name: string, applicationSystemId: string) => ({ ...externalRole, id: `role-${name}`, name, applicationSystemId, applicationCode: "X" });
  const rule = (applicationSystemId: string) => ({ id, name: "Pagos", description: null, firstRole: role("Pagador", applicationId), secondRole: role("Cajero", applicationSystemId), isActive: true, violationCount: 0, createdAt: "2026-12-20T10:00:00Z", updatedAt: null, version: 1 });
  await page.route((url) => url.pathname === "/api/roles", (route) => json(route, paged([role("Pagador", applicationId), role("Cajero", externalId)])));
  await page.route(`**/api/governance/access-reviews/${id}/items?**`, (route) => json(route, paged([{
    id: "item", campaignId: id, user: { id: "u", fullName: "Rita", email: "rita@acme.test", isActive: true }, hasDirectAccess: true, groups: [], roles: [], decision: "Pending", decidedAt: null, decidedBy: null, decidedAutomatically: false, comment: null, outcome: null, remediationRequired: false, canDecide: true, version: 0
  }])));

  // A rule has two roles: the notice says which one it is about.
  const ruleNotice = notice.replace("Esta aplicación", "La aplicación del rol «Cajero»");
  for (const [owner, controls] of [[applicationId, 1], [externalId, 0]] as const) {
    await page.route(`**/api/governance/access-reviews/${id}`, (route) => json(route, review(owner)));
    await page.goto(`/admin-v2/access-reviews/${id}`);
    await expect(page.getByRole("row", { name: /Rita/ })).toBeVisible();
    await expect(page.getByText(notice, { exact: true })).toHaveCount(1 - controls);
    await expect(page.getByText(/Decide quién conserva/)).toHaveCount(controls);
    for (const name of [/^Mantener/, /^Revocar/, "Cancelar revisión"]) await expect(page.getByRole("button", { name })).toHaveCount(controls);

    await page.route(`**/api/governance/sod-rules/${id}`, (route) => json(route, rule(owner)));
    await page.goto(`/admin-v2/sod-rules/${id}`);
    await expect(page.getByRole("heading", { level: 1, name: "Pagos" })).toBeVisible();
    await expect(page.getByText(ruleNotice, { exact: true })).toHaveCount(1 - controls);
    for (const name of ["Guardar cambios", "Eliminar regla"]) await expect(page.getByRole("button", { name })).toHaveCount(controls);
    await expectAccessible(page);
  }
});
