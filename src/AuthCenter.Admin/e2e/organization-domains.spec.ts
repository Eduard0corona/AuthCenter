import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page, type Route } from "@playwright/test";
import { json, mockStepUp, routeOnce, signInSettings } from "./support";

// The organizations panel is its own build, served by its own development server.
test.use({ baseURL: "http://127.0.0.1:5175" });

const me = "a0a0a0a0-a0a0-4a0a-8a0a-a0a0a0a0a0a0";
const acmeId = "c1c1c1c1-c1c1-4c1c-8c1c-c1c1c1c1c1c1";
const shopId = "50505050-5050-4050-8050-505050505050";
const domainsPath = "/dominios";
const shopPath = `/aplicaciones/${shopId}`;

interface MockDomain {
  id: string; name: string; recordName: string; recordValue: string; state: "Pending" | "Verified" | "Lost";
  verifiedAt: string | null; lostAt: string | null; failedChecks: number; nextCheckAt: string | null; losesOn: string | null;
}

let created = 0;
function domain(name: string, changes: Partial<MockDomain> = {}): MockDomain {
  created += 1;
  return {
    id: `d0d0d0d0-0000-4000-8000-${String(created).padStart(12, "0")}`, name, recordName: `_authcenter.${name}`, recordValue: `authcenter-domain-verification=example-of-${name.slice(0, 20)}`,
    state: "Pending", verifiedAt: null, lostAt: null, failedChecks: 0, nextCheckAt: null, losesOn: null, ...changes
  };
}
const verified = (name: string, changes: Partial<MockDomain> = {}) => domain(name, { state: "Verified", verifiedAt: "2026-12-20T10:00:00Z", nextCheckAt: "2026-12-27T10:00:00Z", ...changes });
const lost = (name: string) => domain(name, { state: "Lost", verifiedAt: "2026-11-02T10:00:00Z", lostAt: "2026-12-20T15:00:00Z", failedChecks: 3 });

interface MockApplication {
  id: string; name: string; type: "Web" | "Browser"; isActive: boolean; productionAt: string | null; people: number; entry: "Open" | "InviteOnly"; logoUrl: string | null;
  redirectUris: string[]; postLogoutRedirectUris: string[]; allowedOrigins: string[]; backchannelLogoutUri: string | null; version: number; connectionVersion: number;
}

function shop(changes: Partial<MockApplication> = {}): MockApplication {
  return {
    id: shopId, name: "Tienda web", type: "Web", isActive: true, productionAt: null, people: 3, entry: "Open", logoUrl: null, redirectUris: ["https://tienda.acme.com/signin-authcenter"],
    postLogoutRedirectUris: ["https://tienda.acme.com/signout-callback-authcenter"], allowedOrigins: [], backchannelLogoutUri: null, version: 4, connectionVersion: 9, ...changes
  };
}

function refusal(errorCode: string, details: string[] = []) {
  return { success: false, errorCode, message: `English text of ${errorCode} about Tienda web.`, details, traceId: "trace-7" };
}

/** The domains of an organization and the way of its application to production, as the server answers them. */
class DomainsApi {
  role: "Administrator" | "Reader" = "Administrator";
  status: "Active" | "Suspended" = "Active";
  member = true;
  maxDomains = 20;
  /** The names whose record is on the internet. */
  readonly published = new Set<string>();
  /** Those published with the domain repeated, and the name that they need. */
  readonly repeated = new Map<string, string>();
  readonly purposes: string[] = [];
  readonly changes: { method: string; path: string; body: unknown; proof: string | undefined }[] = [];
  readonly reads: string[] = [];

  constructor(public domains: MockDomain[] = [], public application: MockApplication = shop()) {}

  async install(page: Page) {
    await page.route("**/ui-api/session", (route) => json(route, {
      user: { id: me, name: "Ana Ruiz", email: "ana@acme.test", applications: ["AUTHCENTER_ORGANIZATIONS"], roles: [], permissions: [] }, csrfToken: "e2e-csrf"
    }));
    await mockStepUp(page, (purpose) => this.purposes.push(purpose));
    await page.route((url) => url.pathname.startsWith("/api/organizations"), (route) => this.answer(route));
  }

  private answer(route: Route) {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    const method = request.method();
    const [, , , organizationId, area, id, action] = path.split("/");
    if (method === "GET") this.reads.push(path);
    else this.changes.push({ method, path, body: request.postDataJSON() as unknown, proof: request.headers()["x-authcenter-reauthentication"] });
    const organization = { id: acmeId, name: "Acme", status: this.status, role: this.role };
    if (!organizationId) return json(route, { canCreate: true, creationBlockedCode: null, termsVersion: "1", termsUrl: null, dataProcessingUrl: null, organizations: [organization] });
    if (!this.member || organizationId !== acmeId) return json(route, refusal("ORGANIZATION_NOT_FOUND"), 404);
    if (!area) return json(route, { ...organization, statusReason: this.status === "Suspended" ? "Impago" : null, createdAt: "2026-12-20T10:00:00Z", version: 3 });
    if (method !== "GET" && this.role !== "Administrator") return json(route, refusal("ORGANIZATION_ROLE_REQUIRED"), 403);
    if (method !== "GET" && this.status !== "Active") return json(route, refusal("ORGANIZATION_SUSPENDED"), 409);
    if (area === "members" || area === "invitations") return json(route, []);
    return area === "domains" ? this.answerDomains(route, id, action) : this.answerApplications(route, id, action);
  }

  private answerDomains(route: Route, id: string | undefined, action: string | undefined) {
    const method = route.request().method();
    if (method === "GET") {
      const domains = [...this.domains].sort((one, other) => one.name.localeCompare(other.name));
      return json(route, { domains, canAdd: this.role === "Administrator" && this.status === "Active" && domains.length < this.maxDomains });
    }
    if (!id) {
      const { name } = route.request().postDataJSON() as { name: string };
      if (!/^[a-z0-9.-]+\.[a-z0-9-]+$/.test(name)) return json(route, refusal("VALIDATION_FAILED", ["The name must be a domain such as acme.com."]), 400);
      if (this.domains.some((item) => item.name === name)) return json(route, refusal("DOMAIN_ALREADY_ADDED"), 409);
      if (this.domains.length >= this.maxDomains) return json(route, refusal("DOMAIN_LIMIT_REACHED"), 409);
      const added = domain(name);
      this.domains.push(added);
      return json(route, added, 201);
    }
    const target = this.domains.find((item) => item.id === id);
    if (!target) return json(route, refusal("DOMAIN_NOT_FOUND"), 404);
    if (action === "check") {
      const right = this.repeated.get(target.name);
      if (right && !this.published.has(target.name)) return json(route, refusal("DOMAIN_RECORD_NAME_REPEATED", [right]), 409);
      if (!this.published.has(target.name)) return json(route, refusal("DOMAIN_RECORD_NOT_FOUND"), 409);
      Object.assign(target, { state: "Verified", verifiedAt: "2026-12-28T10:00:00Z", lostAt: null, failedChecks: 0, nextCheckAt: "2027-01-04T10:00:00Z", losesOn: null });
      return json(route, target);
    }
    if (this.application.productionAt && target.state !== "Pending" && this.addresses().some((address) => covers(target.name, address))) return json(route, refusal("DOMAIN_IN_USE"), 409);
    this.domains = this.domains.filter((item) => item !== target);
    return json(route, undefined);
  }

  private answerApplications(route: Route, id: string | undefined, action: string | undefined) {
    const request = route.request();
    const application = this.application;
    if (!id) return json(route, { applications: [this.describe()], maxPeopleInTesting: 25, maxApplicationsIncludingInactive: 50, canCreate: true });
    if (id !== application.id) return json(route, refusal("APPLICATION_NOT_FOUND"), 404);
    if (request.method() === "GET") return json(route, action === "invitations" ? [] : this.describe());
    if (action === "activate") {
      application.isActive = true;
      return json(route, this.describe());
    }
    if (action === "promote") {
      if (request.headers()["x-authcenter-reauthentication"] !== "single-use-proof") return json(route, refusal("REAUTHENTICATION_REQUIRED"), 403);
      if (application.productionAt) return json(route, this.describe());
      if (!application.isActive) return json(route, refusal("APPLICATION_INACTIVE"), 409);
      const seen = request.postDataJSON() as { connectionVersion: number; version: number };
      if (seen.connectionVersion !== application.connectionVersion || seen.version !== application.version) return json(route, refusal("CONCURRENCY_CONFLICT"), 409);
      const problems = this.problems(this.addresses());
      if (problems.length) return json(route, refusal("APPLICATION_NOT_READY", problems.map(detailOf)), 409);
      application.productionAt = "2026-12-28T10:00:00Z";
      application.version += 1;
      return json(route, this.describe());
    }
    const { version, ...values } = request.postDataJSON() as Partial<MockApplication>;
    if (version !== application.connectionVersion) return json(route, refusal("CONCURRENCY_CONFLICT"), 409);
    if (application.productionAt) {
      const problems = this.problems([...values.redirectUris!, ...values.postLogoutRedirectUris!, ...values.allowedOrigins!].filter((address) => !this.addresses().includes(address)));
      if (problems.length) return json(route, refusal("ADDRESS_NOT_IN_VERIFIED_DOMAIN", problems.map(detailOf)), 400);
    }
    Object.assign(application, values, { connectionVersion: application.connectionVersion + 1 });
    return json(route, this.describe());
  }

  private addresses() {
    const { redirectUris, postLogoutRedirectUris, allowedOrigins, backchannelLogoutUri, logoUrl } = this.application;
    return [...new Set([...redirectUris, ...postLogoutRedirectUris, ...allowedOrigins, backchannelLogoutUri, logoUrl].filter((address) => address !== null))];
  }

  private problems(addresses: string[]) {
    const proven = this.domains.filter((item) => item.state === "Verified");
    return addresses.flatMap((address) => {
      if (!address.startsWith("https://")) return [{ address, reason: "NotHttps" }];
      return proven.some(({ name }) => covers(name, address)) ? [] : [{ address, reason: "DomainNotVerified" }];
    });
  }

  private describe() {
    const { entry, logoUrl, ...application } = this.application;
    const { access, appearance } = signInSettings(application.name, entry);
    return {
      ...application, access, appearance: { ...appearance, logoUrl }, inTesting: !this.application.productionAt, clientId: "app-example", authority: "https://authcenter.example", scopes: ["openid", "email"],
      maxPeopleInTesting: 25, createdAt: "2026-12-20T10:00:00Z", productionProblems: this.problems(this.addresses())
    };
  }
}

const detailOf = ({ address }: { address: string }) => `'${address}' must use HTTPS in a verified domain of the organization.`;
function covers(name: string, address: string) {
  const { hostname } = new URL(address);
  return hostname === name || hostname.endsWith(`.${name}`);
}

async function open(page: Page, api: DomainsApi, path = domainsPath): Promise<DomainsApi> {
  await api.install(page);
  await page.goto(`/empresas/${acmeId}${path}`);
  return api;
}

async function expectAccessible(page: Page) {
  expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth), "the page does not scroll sideways").toBe(true);
}

async function confirmIdentity(page: Page, name: string, button: string) {
  const dialog = page.getByRole("dialog", { name });
  await dialog.getByLabel("Tu contraseña actual").fill("Secret123!");
  await dialog.getByRole("button", { name: button }).click();
}

/** As when coming back from the page of the provider. */
async function comeBack(page: Page) {
  await page.evaluate(() => {
    for (const state of ["hidden", "visible"]) {
      Object.defineProperty(document, "visibilityState", { value: state, configurable: true });
      window.dispatchEvent(new Event("visibilitychange"));
      document.dispatchEvent(new Event("visibilitychange"));
    }
  });
}

const card = (page: Page, name: string) => page.getByRole("listitem").filter({ has: page.getByRole("heading", { level: 2, name, exact: true }) });
const section = (page: Page, name: string) => page.getByRole("region", { name });
const heading = (page: Page, name: string) => page.getByRole("heading", { level: 1, name });
const checkButton = (page: Page, name: string) => page.getByRole("button", { name: `Comprobar ${name}`, exact: true });
const removeButton = (page: Page, name: string) => page.getByRole("button", { name: `Quitar ${name}`, exact: true });

const CHANGED = "No pasó a producción: alguien cambió la aplicación mientras tanto, aquí, en «Acceso» o en «Apariencia». Debajo ves cómo pasaría ahora: revísalo y vuelve a intentarlo.";
const NOT_FOUND = "Todavía no vemos el registro. Puede tardar en llegar a internet, a veces unas horas. No cambies el valor y vuelve a comprobarlo más tarde.";
const PROMISE = "Cualquiera que pueda entrar entrará sin límite de personas. No se puede volver a pruebas; para trabajar en tu equipo, crea otra aplicación.";

test("adds a domain from a pasted address and gives its record to copy", async ({ page, context }) => {
  await context.grantPermissions(["clipboard-read", "clipboard-write"], { origin: "http://127.0.0.1:5175" });
  const api = await open(page, new DomainsApi(), "/equipo");
  // After the team.
  await expect(page.getByRole("navigation", { name: "Empresa" }).getByRole("link")).toHaveText(["Aplicaciones", "Equipo", "Dominios", "Actividad", "Cambiar de empresa"]);
  await page.getByRole("link", { name: "Dominios" }).click();
  await expect(page).toHaveURL(`/empresas/${acmeId}/dominios`);
  await expect(heading(page, "Dominios")).toBeFocused();
  await expect(page.getByRole("link", { name: "Dominios" })).toHaveAttribute("aria-current", "page");
  await expect(page.getByText("Uno tuyo, como acme.com: sirve para todos sus subdominios. No vale el que te presta una plataforma, como azurewebsites.net.")).toBeVisible();
  await expectAccessible(page);

  const name = page.getByRole("textbox", { name: "Dominio" });
  const add = page.getByRole("button", { name: "Añadir dominio" });
  await add.click();
  await expect(page.locator(".field-error")).toHaveText("Escribe un dominio, como acme.com.");
  await expect(name).toBeFocused();
  await name.fill("http://localhost:5173/");
  await add.click();
  await expect(page.locator(".field-error")).toHaveText("Esto no es un dominio de internet. Escríbelo como acme.com.");
  await expectAccessible(page);
  expect(api.changes).toEqual([]);

  // What will be sent is seen before sending it.
  await name.fill("https://www.Acme.com/contacto?a=b");
  await expect(page.locator(".field-error")).toHaveCount(0);
  await expect(page.locator(".panel-domain-preview")).toHaveText("Se añadirá acme.com, que incluye www.acme.com.");
  await expect(page.getByRole("status")).toHaveText("Se añadirá acme.com, que incluye www.acme.com.");
  await expectAccessible(page);
  await add.dblclick();
  const acme = card(page, "acme.com");
  await expect(acme.getByRole("heading", { name: "acme.com" })).toBeFocused();
  expect(api.changes.map(({ body }) => body)).toEqual([{ name: "acme.com" }]);

  // The steps are open: it is what comes next.
  await expect(acme).toContainText("Sin comprobar");
  await expect(acme).toContainText("donde compraste o administras el dominio");
  await expect(acme).toContainText("TXT");
  // Both names weigh the same, and which one is seen before saving it.
  await expect(acme).toContainText("Mira los registros que ya tienes: si se llaman «@» o «www», sin tu dominio detrás, usa el corto; si lo llevan detrás, usa el completo.");
  await expect(acme.getByText("_authcenter.acme.com", { exact: true })).toBeVisible();
  await expect(acme.getByText("_authcenter", { exact: true })).toBeVisible();
  await acme.getByRole("button", { name: "Copiar Nombre corto" }).click();
  await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toBe("_authcenter");
  await acme.getByRole("button", { name: "Copiar Nombre completo" }).click();
  await expect(acme.getByRole("status")).toHaveText("Copiado");
  await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toBe("_authcenter.acme.com");
  await acme.getByRole("button", { name: "Copiar Valor" }).click();
  await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toBe("authcenter-domain-verification=example-of-acme.com");
  await expectAccessible(page);

  // Without permission, it is left selected.
  await page.evaluate(() => { navigator.clipboard.writeText = () => Promise.reject(new DOMException("No", "NotAllowedError")); });
  await acme.getByRole("button", { name: "Copiar Valor" }).click();
  await expect(acme.getByRole("status")).toContainText("Ctrl+C");
  expect(await page.evaluate(() => window.getSelection()?.toString())).toBe("authcenter-domain-verification=example-of-acme.com");
});

test("the form of another domain can be left", async ({ page }) => {
  const api = await open(page, new DomainsApi([verified("acme.com")]));
  await expect(page.getByRole("textbox")).toHaveCount(0);
  const button = page.getByRole("button", { name: "Añadir dominio" });
  await button.click();
  await expect(page.getByRole("textbox", { name: "Dominio" })).toBeFocused();
  await expectAccessible(page);
  await page.getByRole("button", { name: "Cancelar" }).click();
  await expect(button).toBeFocused();

  // For a subdomain, the short name depends on what is managed at the provider: each one is there.
  await button.click();
  await page.getByRole("textbox", { name: "Dominio" }).fill("tienda.otra.com.mx");
  await page.keyboard.press("Enter");
  await expect(card(page, "tienda.otra.com.mx").locator(".panel-names dt")).toHaveText([/si ahí administras otra\.com\.mx /, /si ahí administras tienda\.otra\.com\.mx /, /^Nombre completo/]);
  await expect(card(page, "tienda.otra.com.mx").locator(".panel-names code")).toHaveText(["_authcenter.tienda", "_authcenter", "_authcenter.tienda.otra.com.mx"]);
  await expect(page.getByRole("textbox")).toHaveCount(0);
  expect(api.domains).toHaveLength(2);
});

test("a domain that is already there is shown instead of added again", async ({ page }) => {
  const api = await open(page, new DomainsApi([verified("otra.mx")]));
  await page.getByRole("button", { name: "Añadir dominio" }).click();
  await page.getByRole("textbox", { name: "Dominio" }).fill("acme.com");
  // The answer is lost, or another administrator added it meanwhile.
  await routeOnce(page, (url) => url.pathname.endsWith("/domains"), async (route) => {
    if (route.request().method() !== "POST") return route.fallback();
    api.domains.push(domain("acme.com"));
    return route.abort("connectionreset");
  });
  await page.getByRole("button", { name: "Añadir dominio" }).click();
  await expect(page.getByRole("alert")).toContainText("No pudimos conectar");
  await page.getByRole("button", { name: "Añadir dominio" }).click();
  await expect(card(page, "acme.com").getByRole("heading", { name: "acme.com" })).toBeFocused();
  await expect(card(page, "acme.com").getByRole("status")).toHaveText("Ya estaba en la lista.");
  await expect(page.getByRole("alert")).toHaveCount(0);
  await expect(page.getByRole("textbox")).toHaveCount(0);
});

test("explains a domain that only the server refuses, next to it", async ({ page }) => {
  await open(page, new DomainsApi());
  await page.route((url) => url.pathname.endsWith("/domains"), (route) => route.request().method() === "POST" ? json(route, refusal("VALIDATION_FAILED", ["The name must be a domain."]), 400) : route.fallback());
  await page.getByRole("textbox", { name: "Dominio" }).fill("acme.com");
  await page.getByRole("button", { name: "Añadir dominio" }).click();
  await expect(page.locator(".field-error")).toHaveText("AuthCenter no acepta este dominio. Revisa que esté bien escrito.");
  await expect(page.getByRole("textbox", { name: "Dominio" })).toBeFocused();
  await expect(page.locator("main")).not.toContainText(/must|English/);
});

test("checks a domain until its record is seen", async ({ page }) => {
  const api = await open(page, new DomainsApi([domain("acme.com")]));
  const acme = card(page, "acme.com");
  await checkButton(page, "acme.com").click();
  await expect(acme.getByRole("alert")).toContainText(NOT_FOUND);
  await expect(acme.getByRole("alert")).toContainText("Si ya pasaron unas horas, revisa que el nombre y el valor sean exactamente estos.");
  await expect(acme).toContainText("Sin comprobar");
  await expect(checkButton(page, "acme.com")).toBeFocused();
  await expectAccessible(page);
  await acme.getByText("Cómo comprobarlo").click();
  await acme.getByRole("button", { name: "Ver el nombre y el valor" }).click();
  await expect(acme.getByText("Cómo comprobarlo")).toBeFocused();
  await expect(acme.getByText("_authcenter.acme.com", { exact: true })).toBeVisible();

  // It may take seconds: it says so, and more clicks do nothing.
  api.published.add("acme.com");
  let answer = () => undefined as void;
  const answered = new Promise<void>((resolve) => { answer = resolve; });
  await page.route((url) => url.pathname.endsWith("/check"), async (route) => { await answered; return route.fallback(); });
  await comeBack(page);
  await page.getByRole("button", { name: /^Comprobar/ }).dblclick();
  await expect(acme.getByRole("status")).toHaveText("Buscando el registro en internet. Puede tardar unos segundos.");
  const checking = acme.getByRole("button", { name: "Comprobando… acme.com" });
  await expect(checking).toBeDisabled();
  await expect(checking).toBeFocused();
  await expectAccessible(page);
  await page.keyboard.press("Enter");
  answer();
  await expect(acme.getByText("Comprobado", { exact: true })).toBeVisible();
  await expect(acme.getByRole("status")).toContainText("Deja puesto el registro");
  await expect(acme.getByRole("status")).toBeFocused();
  await expect(acme.getByRole("alert")).toHaveCount(0);
  await expect(checkButton(page, "acme.com")).toHaveCount(0);
  await expect(acme).not.toContainText("_authcenter");
  expect(api.changes.filter(({ path }) => path.endsWith("/check"))).toHaveLength(2);
  await expectAccessible(page);

  // What applications were missing is read again.
  await acme.getByRole("link", { name: "Ver las aplicaciones" }).click();
  await page.getByRole("link", { name: /Tienda web/ }).click();
  await expect(section(page, "Pasar a producción").getByRole("button", { name: "Pasar a producción" })).toBeVisible();
});

test("says how the name has to be when the provider repeated the domain", async ({ page, context }) => {
  await context.grantPermissions(["clipboard-read", "clipboard-write"], { origin: "http://127.0.0.1:5175" });
  const api = await open(page, new DomainsApi([domain("tienda.acme.com.mx")]));
  api.repeated.set("tienda.acme.com.mx", "_authcenter.tienda");
  await checkButton(page, "tienda.acme.com.mx").click();
  const tienda = card(page, "tienda.acme.com.mx");
  await expect(tienda.getByRole("alert")).toContainText("Encontramos el registro, pero con el dominio repetido en el nombre: tu proveedor lo añade por su cuenta. Edítalo y quita del final el dominio.");
  await expect(tienda.getByRole("alert")).not.toContainText("Todavía no vemos");
  await tienda.getByRole("button", { name: "Copiar Nombre", exact: true }).click();
  await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toBe("_authcenter.tienda");
  await expectAccessible(page);
  api.published.add("tienda.acme.com.mx");
  await checkButton(page, "tienda.acme.com.mx").click();
  // During the check there are two: what it is doing, and that the name was copied.
  await expect(tienda.getByRole("status").filter({ hasText: "quedó comprobado" })).toBeVisible();
});

test("the preview is not announced at every key press", async ({ page }) => {
  await open(page, new DomainsApi());
  await expect(page.getByRole("textbox", { name: "Dominio" })).toBeVisible();
  await page.evaluate(() => {
    const said: string[] = [];
    Object.assign(window, { said });
    new MutationObserver(() => said.push(document.querySelector("form [role=status]")!.textContent)).observe(document.querySelector("form [role=status]")!, { childList: true, characterData: true, subtree: true });
  });
  await page.getByRole("textbox", { name: "Dominio" }).pressSequentially("https://www.acme.com/contacto", { delay: 20 });
  await expect(page.locator(".panel-domain-preview")).toHaveText("Se añadirá acme.com, que incluye www.acme.com.");
  await expect(page.getByRole("status")).toHaveText("Se añadirá acme.com, que incluye www.acme.com.");
  expect(await page.evaluate(() => (window as unknown as { said: string[] }).said)).toHaveLength(1);
});

test("the keyboard goes through the page as it is seen", async ({ page }) => {
  await open(page, new DomainsApi([verified("acme.com")]));
  await expect(heading(page, "Dominios")).toBeVisible();
  const boxes = await Promise.all((await page.getByRole("navigation", { name: "Empresa" }).getByRole("link").all()).map(async (link) => (await link.boundingBox())!));
  for (const [index, box] of boxes.entries()) {
    const before = boxes[index - 1];
    if (before) expect(box.y > before.y + 5 || (Math.abs(box.y - before.y) <= 5 && box.x > before.x)).toBe(true);
  }
});

test("does not take the focus of whoever went on with something else during a check", async ({ page }) => {
  const api = await open(page, new DomainsApi([domain("acme.com")]));
  api.published.add("acme.com");
  let answer = () => undefined as void;
  const answered = new Promise<void>((resolve) => { answer = resolve; });
  await page.route((url) => url.pathname.endsWith("/check"), async (route) => { await answered; return route.fallback(); });
  await checkButton(page, "acme.com").click();
  await page.getByRole("button", { name: "Añadir dominio" }).click();
  await page.getByRole("textbox", { name: "Dominio" }).fill("otra");
  answer();
  await expect(card(page, "acme.com").getByText("Comprobado", { exact: true })).toBeVisible();
  await expect(page.getByRole("textbox", { name: "Dominio" })).toBeFocused();
  await expect(page.getByRole("textbox", { name: "Dominio" })).toHaveValue("otra");
});

test("explains why a domain could not be checked", async ({ page }) => {
  await open(page, new DomainsApi([domain("acme.com")]));
  const acme = card(page, "acme.com");
  let answer: (route: Route) => Promise<void> = (route) => json(route, refusal("DOMAIN_LOOKUP_FAILED"), 409);
  await page.route((url) => url.pathname.endsWith("/check"), (route) => answer(route));
  await checkButton(page, "acme.com").click();
  await expect(acme.getByRole("alert")).toContainText("No cambió nada");
  answer = (route) => json(route, refusal("DOMAIN_UNAVAILABLE"), 409);
  await checkButton(page, "acme.com").click();
  await expect(acme.getByRole("alert")).toContainText("Este dominio no se puede comprobar ahora. Escríbenos si es tuyo");
  await expect(acme.getByRole("alert").getByRole("link", { name: "hola@eduardocorona.org" })).toHaveAttribute("href", /^mailto:hola@eduardocorona\.org/);
  await expectAccessible(page);
  answer = (route) => json(route, refusal("RATE_LIMIT_EXCEEDED"), 429);
  await checkButton(page, "acme.com").click();
  await expect(acme.getByRole("alert")).toHaveText("Llegaste al límite de intentos. Vuelve a intentarlo más tarde.");
  answer = (route) => route.abort("connectionreset");
  await checkButton(page, "acme.com").click();
  await expect(acme.getByRole("alert")).toContainText("No pudimos conectar");
  await expect(page.locator("main")).not.toContainText("English");
});

test("removes a domain, except the one that an application in production needs", async ({ page }) => {
  const api = await open(page, new DomainsApi([verified("acme.com"), domain("otra.mx"), domain("vieja.mx")], shop({ productionAt: "2026-12-21T10:00:00Z" })));
  await removeButton(page, "acme.com").click();
  const dialog = page.getByRole("dialog", { name: "Quitar acme.com" });
  await expect(dialog).toContainText("otro valor");
  await expectAccessible(page);
  await dialog.getByRole("button", { name: "Cancelar" }).click();
  await expect(removeButton(page, "acme.com")).toBeFocused();
  expect(api.changes).toEqual([]);

  await removeButton(page, "acme.com").click();
  await dialog.getByRole("button", { name: "Quitar" }).click();
  await expect(dialog).toBeHidden();
  await expect(card(page, "acme.com").getByRole("alert")).toContainText("lo necesita al menos una aplicación en producción (también cuentan las desactivadas)");
  await expect(card(page, "acme.com")).not.toContainText("Tienda web");
  await expectAccessible(page);

  await removeButton(page, "otra.mx").click();
  await page.getByRole("dialog", { name: "Quitar otra.mx" }).getByRole("button", { name: "Quitar" }).click();
  await expect(card(page, "otra.mx")).toHaveCount(0);
  await expect(page.getByText("Quitaste otra.mx.")).toBeFocused();

  // Another administrator took it away before: it is what was asked.
  api.domains = api.domains.filter(({ name }) => name !== "vieja.mx");
  await removeButton(page, "vieja.mx").click();
  await page.getByRole("dialog", { name: "Quitar vieja.mx" }).getByRole("button", { name: "Quitar" }).click();
  await expect(card(page, "vieja.mx")).toHaveCount(0);
  await expect(page.getByText("Quitaste vieja.mx.")).toBeFocused();
});

test("shows what another administrator did meanwhile", async ({ page }) => {
  const api = await open(page, new DomainsApi([domain("acme.com"), domain("otra.mx")]));
  await checkButton(page, "acme.com").click();
  await expect(card(page, "acme.com").getByRole("alert")).toContainText(NOT_FOUND);
  api.domains = [{ ...api.domains[0]!, state: "Verified", verifiedAt: "2026-12-28T10:00:00Z" }];
  await checkButton(page, "otra.mx").click();
  await expect(page.getByRole("alert")).toHaveText("Ese dominio ya no está en la lista: alguien lo quitó.");
  await expect(page.getByRole("alert")).toBeFocused();
  await expect(card(page, "otra.mx")).toHaveCount(0);
  // What the check said of the other one is no longer true.
  await expect(card(page, "acme.com")).toContainText("Comprobado");
  await expect(card(page, "acme.com")).not.toContainText("Todavía no vemos");
  await expectAccessible(page);
});

test("warns of a domain that is being lost, and of a lost one", async ({ page }) => {
  const api = await open(page, new DomainsApi([
    verified("acme.com", { failedChecks: 1, losesOn: "2027-01-18T12:00:00Z" }), verified("bien.mx"), lost("otra.mx")
  ]));
  const acme = card(page, "acme.com");
  await expect(acme).toContainText("En la última revisión no pudimos ver el registro. Revisa que siga puesto y que el DNS del dominio conteste antes del 18 de enero de 2027, o dejará de estar comprobado.");
  const other = card(page, "otra.mx");
  await expect(other).toContainText("Dejó de estar comprobado el 20 de diciembre de 2026. Tus aplicaciones siguen funcionando, pero no puedes añadirles direcciones de este dominio.");
  // Neither says that all is well.
  await expect(acme.locator(".status-badge")).toHaveText("Por revisar");
  await expect(other.locator(".status-badge")).toHaveText("Ya no está comprobado");
  await expect(checkButton(page, "bien.mx")).toHaveCount(0);
  await expect(removeButton(page, "bien.mx")).toBeVisible();
  for (const [place, name] of [[acme, "acme.com"], [other, "otra.mx"]] as const) {
    await expect(checkButton(page, name)).toBeVisible();
    await place.getByText("Cómo volver a poner el registro").click();
    await expect(place.getByText(`_authcenter.${name}`, { exact: true })).toBeVisible();
  }
  await expectAccessible(page);

  for (const [place, name] of [[acme, "acme.com"], [other, "otra.mx"]] as const) {
    api.published.add(name);
    await checkButton(page, name).click();
    await expect(checkButton(page, name)).toHaveCount(0);
    await expect(place).not.toContainText(/revisión|Dejó de estar/);
  }
  await expect(acme.getByRole("status")).toContainText("acme.com sigue comprobado.");
  await expect(other.getByRole("status")).toContainText("otra.mx vuelve a estar comprobado. Tus aplicaciones no dejaron de funcionar");
});

test("twenty domains fit, and there is no room for another one", async ({ page }) => {
  const api = await open(page, new DomainsApi(Array.from({ length: 19 }, (_, index) => domain(`sucursal-${String(index + 1).padStart(2, "0")}.mx`))));
  // The steps of so many would hide the domains.
  await expect(page.getByRole("heading", { name: "sucursal-19.mx" })).toBeVisible();
  await expect(page.getByText("_authcenter.sucursal-19.mx", { exact: true })).toBeHidden();
  await page.getByRole("button", { name: "Añadir dominio" }).click();
  await page.getByRole("textbox", { name: "Dominio" }).fill("sucursal-100.mx");
  await page.getByRole("button", { name: "Añadir dominio" }).click();
  await expect(card(page, "sucursal-100.mx").getByRole("heading", { level: 2 })).toBeInViewport();
  await expect(page.getByText("_authcenter.sucursal-100.mx", { exact: true })).toBeVisible();
  await expect(page.locator("details[open]")).toHaveCount(1);
  // The one that comes next stands out among so many.
  await expect(page.locator(".panel-beside .button:not(.button--secondary)")).toHaveText("Comprobar sucursal-100.mx");
  const full = page.getByText("La empresa ya tiene el máximo de dominios (20). Para añadir otro, quita antes uno que no uses.");
  await expect(full).toBeVisible();
  await expect(page.getByRole("button", { name: "Añadir dominio" })).toHaveCount(0);
  await expectAccessible(page);

  await removeButton(page, "sucursal-05.mx").click();
  await page.getByRole("dialog").getByRole("button", { name: "Quitar" }).click();
  await expect(full).toHaveCount(0);
  // Another administrator takes the last place while the form is open.
  await page.getByRole("button", { name: "Añadir dominio" }).click();
  api.domains.push(domain("suya.mx"));
  await page.getByRole("textbox", { name: "Dominio" }).fill("mia.mx");
  await page.getByRole("button", { name: "Añadir dominio" }).click();
  await expect(page.getByRole("alert")).toHaveText("No se añadió el dominio: el último sitio se ocupó mientras tanto.");
  await expect(full).toBeVisible();
  await expect(card(page, "suya.mx")).toBeVisible();
  await expect(page.getByRole("textbox")).toHaveCount(0);
});

test("a reader sees the domains without controls", async ({ page }) => {
  const api = new DomainsApi([domain("acme.com"), lost("otra.mx"), verified("bien.mx")]);
  api.role = "Reader";
  await open(page, api);
  await expect(page.getByRole("list", { name: "Dominios" }).getByRole("heading")).toHaveText(["acme.com", "bien.mx", "otra.mx"]);
  await expect(page.locator("main")).not.toContainText("máximo");
  await expect(page.getByRole("button", { name: /Añadir|Comprobar|Quitar/ })).toHaveCount(0);
  await expect(page.getByRole("textbox")).toHaveCount(0);
  // They may be who creates it.
  await card(page, "acme.com").getByText("Cómo comprobarlo").click();
  await expect(card(page, "acme.com")).toContainText("quien administra la empresa podrá comprobarlo aquí");
  await expectAccessible(page);
  api.domains = [];
  await page.reload();
  await expect(page.getByText("Todavía no hay dominios")).toBeVisible();
  await expectAccessible(page);

  await page.goto(`/empresas/${acmeId}${shopPath}`);
  await expect(section(page, "Pasar a producción")).toContainText("su dominio no está comprobado");
  await expect(section(page, "Pasar a producción").getByRole("button")).toHaveCount(0);
});

test("a suspended organization cannot change its domains", async ({ page }) => {
  const api = await open(page, new DomainsApi([domain("acme.com"), verified("otra.mx", { failedChecks: 2, losesOn: "2026-12-20T10:00:00Z" })]));
  await expect(card(page, "otra.mx")).toContainText("La próxima revisión puede ser hoy mismo. Revisa que el registro siga puesto y que el DNS del dominio conteste, o dejará de estar comprobado.");
  // Suspended while the page was open.
  api.status = "Suspended";
  api.domains[1]!.losesOn = null;
  await checkButton(page, "acme.com").click();
  await expect(page.getByRole("alert")).toHaveText("No se hizo el cambio: la empresa está suspendida.");
  await expect(page.getByText("Impago")).toBeVisible();
  await expect(page.getByRole("button", { name: /Añadir|Comprobar|Quitar/ })).toHaveCount(0);
  // Nobody looks for its record meanwhile: how many times it was missing means nothing once it is active again.
  await expect(card(page, "otra.mx").locator(".status-badge")).toHaveText("Comprobado");
  await expect(card(page, "otra.mx")).not.toContainText("revisión");
  await expect(page.locator("main")).not.toContainText("máximo");
  await expectAccessible(page);
  await page.goto(`/empresas/${acmeId}${shopPath}`);
  await expect(section(page, "Pasar a producción")).toBeVisible();
  await expect(section(page, "Pasar a producción").getByRole("button")).toHaveCount(0);
});

test("says it when the person no longer belongs to the organization", async ({ page }) => {
  const api = await open(page, new DomainsApi([domain("acme.com")]));
  await expect(checkButton(page, "acme.com")).toBeVisible();
  api.member = false;
  await checkButton(page, "acme.com").click();
  await expect(page.getByText("No encontramos esta empresa")).toBeVisible();
});

test("a failed load can be tried again, without the server's text", async ({ page }) => {
  const api = new DomainsApi([domain("acme.com")]);
  await api.install(page);
  let failing = true;
  await page.route((url) => url.pathname.endsWith("/domains"), (route) => failing ? json(route, refusal("INTERNAL_ERROR"), 500) : route.fallback());
  await page.goto(`/empresas/${acmeId}/dominios`);
  await expect(page.getByText("No pudimos cargar los dominios")).toBeVisible();
  await expect(page.locator("main")).not.toContainText("English");
  failing = false;
  await page.getByRole("button", { name: "Reintentar" }).click();
  await expect(card(page, "acme.com")).toBeVisible();
});

test("a name of 240 characters fits everywhere", async ({ page }) => {
  const long = `${Array.from({ length: 4 }, () => "sucursal-de-regalos-y-papeleria-del-centro-de-la-ciudad-uno").join(".").slice(0, 235)}x.com`;
  expect(long).toHaveLength(240);
  const api = await open(page, new DomainsApi([], shop({ redirectUris: [`https://${long}/signin-authcenter`], postLogoutRedirectUris: [] })));
  await page.getByRole("textbox", { name: "Dominio" }).fill(`https://${long}/`);
  await expect(page.locator(".panel-domain-preview")).toContainText(long);
  await expectAccessible(page);
  await page.getByRole("button", { name: "Añadir dominio" }).click();
  await expect(card(page, long).getByText(`_authcenter.${long}`, { exact: true })).toBeVisible();
  await expectAccessible(page);
  await removeButton(page, long).click();
  await expectAccessible(page);
  await page.getByRole("dialog").getByRole("button", { name: "Cancelar" }).click();
  await page.goto(`/empresas/${acmeId}${shopPath}`);
  await expect(section(page, "Pasar a producción")).toContainText(long);
  await expectAccessible(page);
  Object.assign(api.application, { productionAt: "2026-12-21T10:00:00Z" });
  api.domains = [lost(long)];
  await page.reload();
  await expect(page.getByText(`El dominio ${long} dejó de estar comprobado.`)).toBeVisible();
  await expectAccessible(page);
});

test("says what an application is missing, and takes it to production without a way back", async ({ page }) => {
  const api = await open(page, new DomainsApi([domain("acme.com")], shop({ redirectUris: ["https://tienda.acme.com/entrar", "http://localhost:5000/entrar"], postLogoutRedirectUris: [] })), shopPath);
  const production = section(page, "Pasar a producción");
  await expect(production).toContainText("hasta 25 personas");
  const missing = production.getByRole("listitem");
  await expect(missing).toHaveCount(2);
  await expect(missing.nth(0)).toHaveText("https://tienda.acme.com/entrar: su dominio no está comprobado");
  await expect(missing.nth(1)).toHaveText("http://localhost:5000/entrar: es de tu equipo; quítala, en producción no vale");
  await expect(production.getByRole("button")).toHaveCount(0);
  // Right after the addresses that have to be corrected.
  const addresses = (await section(page, "Direcciones").boundingBox())!;
  expect((await production.boundingBox())!.y).toBeGreaterThan(addresses.y);
  expect((await production.boundingBox())!.y).toBeLessThan((await section(page, "Secreto").boundingBox())!.y);
  await expectAccessible(page);

  await page.getByLabel("Direcciones de regreso").fill("https://tienda.acme.com/entrar");
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(missing).toHaveCount(1);
  api.published.add("acme.com");
  await production.getByRole("link", { name: "Ir a Dominios" }).click();
  await checkButton(page, "acme.com").click();
  await expect(card(page, "acme.com").getByRole("status")).toContainText("quedó comprobado");
  await page.goBack();
  await expect(heading(page, "Tienda web")).toBeVisible();

  await production.getByRole("button", { name: "Pasar a producción" }).click();
  const dialog = page.getByRole("dialog", { name: "Pasar Tienda web a producción" });
  await expect(dialog).toContainText(PROMISE);
  // What nobody can take back is read before the password.
  const going = dialog.getByRole("group", { name: "Así pasará a producción" });
  await expect(going).toBeFocused();
  await expect(going).toBeInViewport();
  await expect(going.locator("dl > div")).toHaveText(["Quién entraCualquiera con cuenta", "Con qué entranContraseña", "NombreTienda web", "Colores#2563EB en los botones y #F8FAFC en el fondo", "LogoNinguno", "Página de ayudaNinguna", "Página de privacidadNinguna", "Página de términosNinguna"]);
  await expect(going.getByRole("link")).toHaveText(["Cambiar el acceso", "Cambiar la apariencia"]);
  await expectAccessible(page);
  await dialog.getByRole("button", { name: "Cancelar" }).click();
  await expect(production.getByRole("button", { name: "Pasar a producción" })).toBeFocused();
  await production.getByRole("button", { name: "Pasar a producción" }).click();
  await confirmIdentity(page, "Pasar Tienda web a producción", "Pasar a producción");
  const done = page.getByText("Tienda web ya está en producción.");
  await expect(done).toBeFocused();
  await expect(dialog).toHaveCount(0);
  await expect(production).toHaveCount(0);
  await expect(page.locator(".page-description")).toHaveText("Web con servidor · En producción");
  expect(api.purposes).toEqual(["organization.application.promote"]);
  expect(api.changes.at(-1)).toMatchObject({ method: "POST", path: `/api/organizations/${acmeId}/applications/${shopId}/promote`, body: { connectionVersion: 10, version: 4 }, proof: "single-use-proof" });

  // Nothing on the page speaks of trying it any more.
  await expect(page.locator("main")).not.toContainText(/en pruebas|25 personas|dotnet run|user-secrets|[Ee]n tu equipo, con|añade también las de localhost|mientras trabajas/);
  await expect(section(page, "Direcciones")).toContainText("En producción sólo valen las que empiezan por https:// y están en un dominio comprobado");
  await expectAccessible(page);
  await page.goto(`/empresas/${acmeId}`);
  await expect(page.getByRole("link", { name: /Tienda web/ })).toContainText("En producción");
});

test("does not promote what changed while the question was open", async ({ page }) => {
  const api = await open(page, new DomainsApi([verified("acme.com")]), shopPath);
  const production = section(page, "Pasar a producción");
  const ask = production.getByRole("button", { name: "Pasar a producción" });
  await ask.click();
  const suffix = "https://tienda.acme.com/suya";
  Object.assign(api.application, { redirectUris: [suffix], connectionVersion: 10 });
  // The page behind is read again meanwhile, and nobody has seen it.
  const reads = api.reads.length;
  await page.clock.install();
  await page.clock.fastForward(60_000);
  await comeBack(page);
  await expect.poll(() => api.reads.length).toBeGreaterThan(reads);
  await confirmIdentity(page, "Pasar Tienda web a producción", "Pasar a producción");
  await expect(production.getByRole("alert")).toHaveText(CHANGED);
  await expect(production.getByRole("alert")).toBeFocused();
  expect(api.application.productionAt).toBeNull();
  await expect(page.getByLabel("Direcciones de regreso")).toHaveValue(suffix);
  await expectAccessible(page);

  // How it looks is also what was seen.
  await ask.click();
  Object.assign(api.application, { logoUrl: "https://tienda.acme.com/logo.png", entry: "InviteOnly", version: 5 });
  const seen = api.reads.length;
  await page.clock.fastForward(60_000);
  await comeBack(page);
  await expect.poll(() => api.reads.length).toBeGreaterThan(seen);
  await expect(production).toContainText("y se ve su logo.");
  // What is on screen is still what was asked for, and it is what is sent.
  const going = page.getByRole("dialog").getByRole("group", { name: "Así pasará a producción" });
  await expect(going).toContainText("LogoNinguno");
  await expect(going).toContainText("Cualquiera con cuenta");
  await confirmIdentity(page, "Pasar Tienda web a producción", "Pasar a producción");
  await expect(production.getByRole("alert")).toContainText("alguien cambió la aplicación mientras tanto");
  expect(api.application.productionAt).toBeNull();
  await expect(production).toContainText("En producción no hay límite ni aviso, y se ve su logo.");
  // Now it is all in sight, before asking for anything.
  await expect(page.getByRole("dialog")).toHaveCount(0);
  const now = production.getByRole("group", { name: "Así pasará a producción" });
  await expect(now).toContainText("https://tienda.acme.com/logo.png");
  await expect(now).toContainText("Sólo con invitación");
  await expectAccessible(page);
  Object.assign(api.application, { logoUrl: null });

  // The domain was lost meanwhile.
  await ask.click();
  Object.assign(api.domains[0]!, { state: "Lost", lostAt: "2026-12-28T10:00:00Z" });
  await confirmIdentity(page, "Pasar Tienda web a producción", "Pasar a producción");
  await expect(production.getByRole("alert")).toHaveText("No pasó a producción: alguna de sus direcciones ya no vale. Aquí ves cuáles.");
  await expect(production.getByRole("listitem")).toHaveCount(2);
  await expect(ask).toHaveCount(0);

  // The refusal goes with its cause.
  Object.assign(api.domains[0]!, { state: "Verified", lostAt: null });
  await page.clock.fastForward(60_000);
  await comeBack(page);
  await expect(ask).toBeVisible();
  await expect(production.getByRole("alert")).toHaveCount(0);

  // It was turned off meanwhile.
  await ask.click();
  api.application.isActive = false;
  await confirmIdentity(page, "Pasar Tienda web a producción", "Pasar a producción");
  await expect(production.getByRole("alert")).toContainText("la aplicación está desactivada");
  await expect(production).toContainText("Reactívala antes de pasarla a producción.");
  await expect(ask).toHaveCount(0);
  await page.getByRole("button", { name: "Reactivar" }).click();
  await expect(ask).toBeVisible();
  await expect(production.getByRole("alert")).toHaveCount(0);
});

test("does not go to production with addresses that are not saved", async ({ page }) => {
  await open(page, new DomainsApi([verified("acme.com")]), shopPath);
  const ask = section(page, "Pasar a producción").getByRole("button", { name: "Pasar a producción" });
  await expect(ask).toBeEnabled();
  const returns = page.getByLabel("Direcciones de regreso");
  // A blank line is not a change.
  await returns.fill("https://tienda.acme.com/signin-authcenter\n");
  await expect(ask).toBeEnabled();
  await returns.fill("https://tienda.acme.com/otra");
  await expect(ask).toBeDisabled();
  await expect(ask).toHaveAccessibleDescription("Guarda antes las direcciones.");
  await expect(section(page, "Pasar a producción")).toContainText("Guarda antes las direcciones.");
  await expectAccessible(page);
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(ask).toBeEnabled();
  await expect(section(page, "Pasar a producción")).not.toContainText("Guarda antes");
});

test("nobody follows a link while the application is going to production", async ({ page }) => {
  await open(page, new DomainsApi([verified("acme.com")]), shopPath);
  let release = () => undefined as void;
  const held = new Promise<void>((resolve) => { release = resolve; });
  await page.route((url) => url.pathname.endsWith("/promote"), async (route) => { await held; await route.fallback(); });
  await section(page, "Pasar a producción").getByRole("button", { name: "Pasar a producción" }).click();
  const change = page.getByRole("dialog").getByRole("link", { name: "Cambiar el acceso" });
  await expect(change).toHaveAttribute("aria-disabled", "false");
  await confirmIdentity(page, "Pasar Tienda web a producción", "Pasar a producción");
  await expect(change).toHaveAttribute("aria-disabled", "true");
  const address = page.url();
  // Playwright waits for what is disabled; a person does not.
  for (const name of ["Cambiar el acceso", "Cambiar la apariencia"]) await page.getByRole("dialog").getByRole("link", { name }).click({ force: true });
  await expectAccessible(page);
  expect(page.url()).toBe(address);
  release();
  await expect(page.getByText("Tienda web ya está en producción.")).toBeFocused();
});

test("whoever cancels after a lost answer sees how the application is", async ({ page }) => {
  const api = await open(page, new DomainsApi([verified("acme.com")]), shopPath);
  await page.route((url) => url.pathname.endsWith("/promote"), async (route) => {
    api.application.productionAt = "2026-12-28T10:00:00Z";
    return route.abort("connectionreset");
  });
  await section(page, "Pasar a producción").getByRole("button", { name: "Pasar a producción" }).click();
  await confirmIdentity(page, "Pasar Tienda web a producción", "Pasar a producción");
  await expect(page.getByRole("dialog").getByRole("alert")).toContainText("No pudimos conectar");
  await page.getByRole("dialog").getByRole("button", { name: "Cancelar" }).click();
  await expect(page.getByText("Tienda web ya está en producción.")).toBeFocused();
  await expect(page.locator(".page-description")).toHaveText("Web con servidor · En producción");
});

test("a promotion whose answer was lost is asked for again without harm", async ({ page }) => {
  const api = await open(page, new DomainsApi([verified("acme.com")]), shopPath);
  await routeOnce(page, (url) => url.pathname.endsWith("/promote"), async (route) => {
    api.application.productionAt = "2026-12-28T10:00:00Z";
    return route.abort("connectionreset");
  });
  await section(page, "Pasar a producción").getByRole("button", { name: "Pasar a producción" }).click();
  await confirmIdentity(page, "Pasar Tienda web a producción", "Pasar a producción");
  await expect(page.getByRole("dialog").getByRole("alert")).toContainText("No pudimos conectar");
  await confirmIdentity(page, "Pasar Tienda web a producción", "Pasar a producción");
  await expect(page.getByText("Tienda web ya está en producción.")).toBeFocused();
  expect(api.purposes).toHaveLength(2);
});

test("refuses in its field an address that production does not admit", async ({ page }) => {
  const api = await open(page, new DomainsApi([verified("acme.com")], shop({ productionAt: "2026-12-21T10:00:00Z", entry: "InviteOnly", people: 0 })), shopPath);
  await expect(page.getByText("Todavía no puede entrar nadie. Invita a la primera persona o, en Acceso, elige «Cualquiera con cuenta» y guarda.")).toBeVisible();
  const connection = section(page, "Direcciones");
  const returns = page.getByLabel("Direcciones de regreso");
  const save = page.getByRole("button", { name: "Guardar direcciones" });
  const wrong = connection.locator(".field-error");
  await returns.fill("https://tienda.acme.com/signin-authcenter\nhttp://localhost:5000/entrar");
  await save.click();
  await expect(wrong).toHaveText("«http://localhost:5000/entrar»: es de tu equipo, y en producción sólo valen las de internet.");
  expect(api.changes).toEqual([]);
  await returns.fill("https://tienda.acme.com/signin-authcenter\nhttps://ñandú.mx/entrar\nhttps://acme.com.malo.net/entrar");
  await page.getByLabel("Direcciones de salida").fill("https://tienda.acme.com/adios");
  await routeOnce(page, (url) => url.pathname.endsWith("/connection"), (route) => json(route, refusal("ADDRESS_NOT_IN_VERIFIED_DOMAIN", [
    detailOf({ address: `${new URL("https://ñandú.mx").origin}/entrar` }), detailOf({ address: "https://acme.com.malo.net/entrar" })
  ]), 400));
  await save.click();
  await expect(wrong).toHaveText("«https://ñandú.mx/entrar»: su dominio no está comprobado.\n«https://acme.com.malo.net/entrar»: su dominio no está comprobado.");
  await expect(returns).toBeFocused();
  await expect(returns).toHaveValue(/malo/);
  await expect(page.locator("main")).not.toContainText(/must|English/);
  await expectAccessible(page);
  await connection.getByRole("link", { name: "dominio comprobado" }).click();
  await page.getByRole("button", { name: "Salir sin guardar" }).click();
  await expect(heading(page, "Dominios")).toBeVisible();
});

test("says which domain an application in production lost", async ({ page }) => {
  const api = await open(page, new DomainsApi([lost("acme.com")], shop({ productionAt: "2026-12-21T10:00:00Z", redirectUris: ["https://tienda.acme.com/entrar"] })), shopPath);
  const notice = page.getByText("El dominio acme.com dejó de estar comprobado.");
  await expect(notice).toBeVisible();
  expect((await notice.boundingBox())!.y).toBeLessThan((await section(page, "Conecta tu aplicación").boundingBox())!.y);
  await expectAccessible(page);
  // What it had goes on.
  await page.getByLabel("Direcciones de salida").fill("");
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(section(page, "Direcciones").getByRole("status")).toHaveText("Guardado.");
  api.published.add("acme.com");
  await page.getByRole("link", { name: "Ir a Dominios" }).click();
  await checkButton(page, "acme.com").click();
  await expect(card(page, "acme.com").getByRole("status")).toContainText("vuelve a estar comprobado");
  await page.goBack();
  await expect(heading(page, "Tienda web")).toBeVisible();
  await expect(notice).toHaveCount(0);

  // Without the list of domains nobody can say that one was lost.
  Object.assign(api.domains[0]!, { state: "Lost" });
  await page.route((url) => url.pathname.endsWith("/domains"), (route) => json(route, refusal("INTERNAL_ERROR"), 500));
  await page.reload();
  await expect(page.getByText("Esta dirección no está en un dominio comprobado: quítala o comprueba su dominio.")).toBeVisible();
  await expect(notice).toHaveCount(0);
});

test("names the addresses of an application in production that never were in a proven domain", async ({ page }) => {
  // An earlier version of AuthCenter, which knew nothing of domains, let them in.
  const long = `https://${"sucursal-de-regalos-y-papeleria-del-centro.".repeat(4)}ejemplo.mx/entrar`;
  const api = await open(page, new DomainsApi([lost("acme.com"), domain("nueva.mx")], shop({
    productionAt: "2026-12-21T10:00:00Z", redirectUris: ["https://tienda.acme.com/entrar", "http://localhost:5000/entrar"], postLogoutRedirectUris: []
  })), shopPath);
  const notice = page.locator(".alert--warning");
  await expect(notice).toContainText("El dominio acme.com dejó de estar comprobado.");
  await expect(notice).toContainText("Esta dirección no está en un dominio comprobado: quítala o comprueba su dominio.");
  await expect(notice.getByRole("listitem")).toHaveText(["http://localhost:5000/entrar"]);
  await expect(notice).not.toContainText("El dominio localhost");
  await expectAccessible(page);

  api.domains = [domain("nueva.mx")];
  api.application.redirectUris = ["http://localhost:5000/entrar", "https://nueva.mx/entrar", long];
  await page.reload();
  await expect(notice).toContainText("Estas direcciones no están en un dominio comprobado: quítalas o comprueba sus dominios.");
  await expect(notice.getByRole("listitem")).toHaveText(["http://localhost:5000/entrar", "https://nueva.mx/entrar", long]);
  await expect(notice).not.toContainText("dejó de estar");
  await expect(notice.getByRole("link", { name: "Ir a Dominios" })).toBeVisible();
  await expectAccessible(page);
});

test("sends to «Apariencia» for the addresses that are changed there", async ({ page }) => {
  const logoUrl = "https://imagenes.example/logo.png";
  const api = await open(page, new DomainsApi([verified("acme.com")], shop({ logoUrl })), shopPath);
  const production = section(page, "Pasar a producción");
  await expect(production.getByRole("listitem")).toHaveText([`${logoUrl} (el logo, en «Apariencia»): su dominio no está comprobado`]);
  await expect(production.getByRole("link", { name: "Ir a Dominios" })).toBeVisible();
  await expectAccessible(page);
  await production.getByRole("link", { name: "Ir a Apariencia" }).click();
  await expect(page.getByLabel("Dirección del logo")).toHaveValue(logoUrl);

  api.application.productionAt = "2026-12-28T10:00:00Z";
  api.application.redirectUris = ["https://tienda.acme.com/entrar", "https://otra.example/entrar"];
  await page.reload();
  const notice = page.locator(".alert--warning").filter({ hasText: "no están en un dominio comprobado" });
  await expect(notice.getByRole("listitem")).toHaveText(["https://otra.example/entrar", `${logoUrl} (el logo, en «Apariencia»)`]);
  await expect(notice.getByRole("link", { name: "Ir a Apariencia" })).toBeVisible();
  await expectAccessible(page);
});
