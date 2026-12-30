import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page, type Route } from "@playwright/test";
import { json, mockStepUp, routeOnce, signInSettings } from "./support";

// The organizations panel is its own build, served by its own development server.
test.use({ baseURL: "http://127.0.0.1:5175", timezoneId: "America/Mexico_City" });

const me = "a0a0a0a0-a0a0-4a0a-8a0a-a0a0a0a0a0a0";
const acmeId = "c1c1c1c1-c1c1-4c1c-8c1c-c1c1c1c1c1c1";
const shopId = "50505050-5050-4050-8050-505050505050";
const otherId = "60606060-6060-4060-8060-606060606060";
const shopPath = `/aplicaciones/${shopId}`;
const accessPath = `${shopPath}/acceso`;
const appearancePath = `${shopPath}/apariencia`;

type Settings = ReturnType<typeof signInSettings>;
interface MockPerson { kind: "Person" | "Gone" | "AuthCenter"; name: string | null; email: string | null }
interface MockEvent { id: string; at: string; kind: string; succeeded: boolean; applicationName: string | null; actor: MockPerson | null; person: MockPerson | null; detail: string | null }

const ana: MockPerson = { kind: "Person", name: "Ana Ruiz", email: "ana@acme.test" };
const luis: MockPerson = { kind: "Person", name: "Luis Pérez", email: "luis@cliente.test" };
const gone: MockPerson = { kind: "Gone", name: null, email: null };
let made = 0;
const happened = (kind: string, at: string, changes: Partial<MockEvent> = {}): MockEvent =>
  ({ id: `e0e0e0e0-0000-4000-8000-${String(made += 1).padStart(12, "0")}`, at, kind, succeeded: true, applicationName: "Tienda web", actor: null, person: null, detail: null, ...changes });

function refusal(errorCode: string, details: string[] = []) {
  return { success: false, errorCode, message: `English text of ${errorCode} about Tienda web.`, details, traceId: "trace-7" };
}

/** How people sign in to an application, how it looks and what happened, as the server answers them. */
class AccessApi {
  role: "Administrator" | "Reader" = "Administrator";
  status: "Active" | "Suspended" = "Active";
  settings: Settings = signInSettings("Tienda web", "InviteOnly");
  people = 3;
  productionAt: string | null = null;
  isActive = true;
  redirectUris = ["https://tienda.acme.com/signin-authcenter"];
  version = 4;
  connectionVersion = 9;
  roles = [{ id: "70707070-0000-4000-8000-000000000001", name: "Cajero", people: 1, isDefault: false }, { id: "70707070-0000-4000-8000-000000000002", name: "Gerente", people: 0, isDefault: false }];
  events: MockEvent[] = [];
  readonly changes: { path: string; body: Record<string, unknown> }[] = [];
  readonly pages: string[] = [];

  async install(page: Page) {
    await page.route("**/ui-api/session", (route) => json(route, {
      user: { id: me, name: "Ana Ruiz", email: "ana@acme.test", applications: ["AUTHCENTER_ORGANIZATIONS"], roles: [], permissions: [] }, csrfToken: "e2e-csrf"
    }));
    await mockStepUp(page);
    await page.route((url) => url.pathname.startsWith("/api/organizations"), (route) => this.answer(route));
  }

  private answer(route: Route) {
    const request = route.request();
    const url = new URL(request.url());
    const [, , , organizationId, area, id, part] = url.pathname.split("/");
    const organization = { id: acmeId, name: "Acme", status: this.status, role: this.role };
    if (!organizationId) return json(route, { canCreate: true, creationBlockedCode: null, termsVersion: "1", termsUrl: null, dataProcessingUrl: null, organizations: [organization] });
    if (!area) return json(route, { ...organization, statusReason: this.status === "Suspended" ? "Impago" : null, createdAt: "2026-12-20T18:00:00Z", version: 3 });
    if (area === "activity") return this.answerActivity(route, url.searchParams);
    if (area === "domains") return json(route, { domains: [], canAdd: true });
    if (area === "members") return json(route, []);
    if (request.method() === "GET") {
      if (!id) return json(route, { applications: [this.describe(), { ...this.describe(), id: otherId, name: "Almacén" }], maxPeopleInTesting: 25, maxApplicationsIncludingInactive: 50, canCreate: true });
      if (part === "people") return json(route, { people: [], total: 0, page: 1, pageSize: 50 });
      return json(route, part === "roles" ? this.roles.map((role) => ({ ...role, isDefault: role.id === this.settings.access.defaultRoleId })) : part === "invitations" ? [] : this.describe());
    }
    const body = request.postDataJSON() as Record<string, unknown> & { version: number };
    this.changes.push({ path: part!, body });
    if (this.role !== "Administrator") return json(route, refusal("ORGANIZATION_ROLE_REQUIRED"), 403);
    if (this.status !== "Active") return json(route, refusal("ORGANIZATION_SUSPENDED"), 409);
    return this.change(route, part!, body);
  }

  private change(route: Route, part: string, { version, ...values }: Record<string, unknown> & { version: number }) {
    if (version !== (part === "connection" ? this.connectionVersion : this.version)) return json(route, refusal("CONCURRENCY_CONFLICT"), 409);
    if (part === "connection") {
      this.redirectUris = values.redirectUris as string[];
      this.connectionVersion += 1;
      return json(route, this.describe());
    }
    if (part === "access") {
      if (values.defaultRoleId && !this.roles.some(({ id }) => id === values.defaultRoleId)) return json(route, refusal("ROLE_NOT_FOUND"), 404);
      this.settings.access = values as Settings["access"];
    } else {
      // The name is also in the connection.
      if (this.settings.appearance.name !== values.name) this.connectionVersion += 1;
      this.settings.appearance = values as Settings["appearance"];
    }
    this.version += 1;
    return json(route, this.describe());
  }

  private answerActivity(route: Route, asked: URLSearchParams) {
    const [applicationId, before] = [asked.get("applicationId"), asked.get("before")];
    this.pages.push(before ?? "");
    const name = applicationId === shopId ? "Tienda web" : applicationId ? "Almacén" : null;
    const events = this.events.filter((event) => !name || event.applicationName === name);
    const from = before ? events.findIndex(({ id }) => id === before) + 1 : 0;
    const page = events.slice(from, from + 50);
    return json(route, { events: page, before: events.length > from + 50 ? page.at(-1)!.id : null });
  }

  describe() {
    return {
      id: shopId, type: "Web", isActive: this.isActive, clientId: "app-example", authority: "https://authcenter.example", scopes: ["openid", "email"], redirectUris: this.redirectUris,
      postLogoutRedirectUris: [], allowedOrigins: [], backchannelLogoutUri: null, ...this.settings, name: this.settings.appearance.name, inTesting: !this.productionAt, productionAt: this.productionAt,
      people: this.people, maxPeopleInTesting: 25, createdAt: "2026-12-20T18:00:00Z", productionProblems: [], version: this.version, connectionVersion: this.connectionVersion
    };
  }
}

async function open(page: Page, path: string, changes: Partial<AccessApi> = {}): Promise<AccessApi> {
  const api = Object.assign(new AccessApi(), changes);
  await api.install(page);
  await page.goto(`/empresas/${acmeId}${path}`);
  return api;
}

async function expectAccessible(page: Page) {
  expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth), "the page does not scroll sideways").toBe(true);
}

/** Somebody else, or another tab, changes the application behind the page. */
function meanwhile(api: AccessApi, change: (settings: Settings) => void) {
  const { name } = api.settings.appearance;
  change(api.settings);
  api.version += 1;
  if (api.settings.appearance.name !== name) api.connectionVersion += 1;
}

/** It advances the version of the application, and not that of its connection. */
function goToProduction(api: AccessApi) {
  api.productionAt = "2026-12-29T18:00:00Z";
  api.version += 1;
}

const accessForm = (page: Page) => page.getByRole("form", { name: "Acceso" });
const appearanceForm = (page: Page) => page.getByRole("form", { name: "Apariencia" });
const saveAccess = (page: Page) => page.getByRole("button", { name: "Guardar acceso" });
const saveAppearance = (page: Page) => page.getByRole("button", { name: "Guardar apariencia" });
const color = (page: Page, name: string) => page.getByRole("textbox", { name: new RegExp(`^${name}`) });
const consequences = (page: Page) => page.locator(".panel-consequences li");
const wrong = (page: Page) => page.locator(".field-error");
const tab = (page: Page, name: string) => page.getByRole("navigation", { name: "Aplicación" }).getByRole("link", { name, exact: true });

// --- Access ---------------------------------------------------------------------------------

test("says what each choice does to people before saving it", async ({ page }) => {
  const api = await open(page, shopPath, { people: 0 });
  await page.getByRole("link", { name: "Acceso", exact: true }).first().click();
  const form = accessForm(page);
  await expect(form.getByRole("radio", { name: "Sólo con invitación" })).toBeChecked();
  await expect(form).toContainText("Las passkeys funcionan siempre.");
  await expect(consequences(page)).toHaveCount(0);
  await expectAccessible(page);

  await form.getByRole("radio", { name: "Cualquiera con cuenta" }).check();
  await expect(form).toContainText("Hasta 25 personas mientras esté en pruebas.");
  await form.getByRole("checkbox", { name: "Enlace por correo" }).check();
  await form.getByRole("checkbox", { name: /^Contraseña/ }).uncheck();
  await form.getByRole("checkbox", { name: "Pedirlo a todos" }).check();
  await form.getByLabel("Rol habitual").selectOption("Cajero");
  await expect(consequences(page)).toHaveText([
    "Podrá entrar cualquiera que ya tenga una cuenta de AuthCenter.",
    "Nadie escribirá su contraseña: para entrar, cada persona recibirá un enlace en su correo.",
    "Quien no tenga cuenta en AuthCenter sólo podrá entrar si le invitas.",
    "Quien no tenga un segundo factor lo preparará la próxima vez que entre, con una app de códigos en su teléfono. Quien entre con una passkey ya lo cumple.",
    "Quien entre por primera vez desde ahora recibirá el rol Cajero, si su invitación no le da otro. Quien ya está dentro sigue con los suyos."
  ]);
  await expectAccessible(page);
  await saveAccess(page).click();
  await expect(form.getByRole("status")).toBeFocused();
  await expect(form.getByRole("status")).toHaveText("Guardado.");
  await expect(consequences(page)).toHaveCount(0);
  expect(api.changes).toEqual([{ path: "access", body: { entry: "Open", allowPassword: false, allowEmailLink: true, requireMfa: true, emailDomains: [], defaultRoleId: api.roles[0]!.id, version: 4 } }]);

  // Somebody can enter now.
  await tab(page, "Conexión").click();
  await expect(page.getByRole("heading", { name: "Conecta tu aplicación" })).toBeVisible();
  await expect(page.getByText("Todavía no puede entrar nadie.")).toHaveCount(0);
});

test("the last way in is not turned off, and it says why", async ({ page }) => {
  const api = await open(page, accessPath);
  const form = accessForm(page);
  const [password, link] = [form.getByRole("checkbox", { name: /^Contraseña/ }), form.getByRole("checkbox", { name: "Enlace por correo" })];
  await password.click();
  await expect(password).toBeChecked();
  await expect(form.getByRole("alert")).toHaveText("La contraseña es ahora la única forma de entrar. Activa antes el enlace por correo.");
  await expectAccessible(page);
  await link.check();
  await expect(form.getByRole("alert")).toHaveCount(0);
  await password.uncheck();
  await link.click();
  await expect(link).toBeChecked();
  await expect(form.getByRole("alert")).toContainText("Activa antes la contraseña.");
  await password.check();
  await link.uncheck();
  // As it was.
  await expect(consequences(page)).toHaveCount(0);
  expect(api.changes).toEqual([]);
});

test("whoever has no password is told what to do when the link is turned off", async ({ page }) => {
  await open(page, accessPath, { settings: { ...signInSettings("Tienda web", "InviteOnly"), access: { ...signInSettings("", "InviteOnly").access, allowEmailLink: true } } });
  await accessForm(page).getByRole("checkbox", { name: "Enlace por correo" }).uncheck();
  await expect(consequences(page)).toHaveText(["Quien no tenga contraseña tendrá que crearla con «¿Olvidaste tu contraseña?», en la página de entrada, si su cuenta lo permite, o usar su passkey."]);
});

test("takes the domains as people write them", async ({ page }) => {
  const api = await open(page, accessPath);
  const domains = page.getByLabel("Correos que se admiten");
  await domains.fill("ana@acme.com\nacme");
  await saveAccess(page).click();
  await expect(wrong(page)).toHaveText("«ana@acme.com» es un correo: escribe sólo lo que va detrás de la @, acme.com.\n«acme» no es un dominio. Escríbelo como acme.com.");
  await expect(domains).toBeFocused();
  await expect(domains).toHaveAttribute("aria-invalid", "true");
  await expectAccessible(page);
  expect(api.changes).toEqual([]);

  await domains.fill("@Acme.com, peñafiel.example");
  await expect(wrong(page)).toHaveCount(0);
  await expect(consequences(page)).toContainText(["Sólo podrás invitar a gente con un correo de acme.com o peñafiel.example. Las invitaciones pendientes a otros correos dejan de servir. Quien ya está dentro sigue."]);
  await saveAccess(page).click();
  await expect(accessForm(page).getByRole("status")).toHaveText("Guardado.");
  expect(api.changes[0]!.body.emailDomains).toEqual(["acme.com", new URL("https://peñafiel.example").host]);
  await expect(domains).toHaveValue("acme.com\npeñafiel.example");
  await page.reload();
  await expect(domains).toHaveValue("acme.com\npeñafiel.example");

  // One that only the server refuses.
  await page.route((url) => url.pathname.endsWith("/access"), (route) => json(route, refusal("VALIDATION_FAILED", ["The domains must be at most 20, such as acme.com, and not be too long together."]), 400));
  await domains.fill("otra.example");
  await saveAccess(page).click();
  await expect(wrong(page)).toHaveText("AuthCenter no acepta alguno de estos dominios. Revisa que estén bien escritos.");
  await expect(domains).toBeFocused();
});

test("a role that was deleted meanwhile is not given", async ({ page }) => {
  const api = await open(page, accessPath);
  const role = page.getByLabel("Rol habitual");
  await role.selectOption("Gerente");
  api.roles.pop();
  await saveAccess(page).click();
  await expect(accessForm(page).getByRole("alert")).toHaveText("No se guardó: alguien borró ese rol mientras tanto. Elige otro.");
  await expect(role.locator("option:checked")).toHaveText("Un rol que se borró");
  await role.selectOption("Ninguno");
  await expect(accessForm(page).getByRole("alert")).toHaveCount(0);
});

test("whoever is invited right after changing the usual role is offered the new one", async ({ page }) => {
  const settings = signInSettings("Tienda web", "InviteOnly");
  await open(page, accessPath, { settings: { ...settings, access: { ...settings.access, defaultRoleId: "70707070-0000-4000-8000-000000000001" } } });
  await page.getByLabel("Rol habitual").selectOption("Gerente");
  // From here the roles are not answered: what is seen has to be right before they are.
  let asked = 0;
  await page.route((url) => url.pathname.endsWith("/roles"), () => { asked += 1; });
  await saveAccess(page).click();
  await expect(accessForm(page).getByRole("status")).toHaveText("Guardado.");

  await tab(page, "Personas").click();
  await page.getByRole("button", { name: "Invitar a alguien" }).click();
  const options = page.getByRole("form", { name: "Invitar a alguien" }).getByLabel("Rol").locator("option");
  await expect(options).toHaveCount(2);
  expect(await options.allTextContents()).toEqual(["Gerente (el habitual)", "Cajero"]);
  await expect(page.getByRole("listitem").filter({ hasText: "Lo recibe quien entra" })).toContainText("Gerente");
  // They are read again, too.
  expect(asked).toBeGreaterThan(0);
});

test("says how many fit, and how to have roles", async ({ page }) => {
  await open(page, accessPath, { people: 25, roles: [] });
  await expect(accessForm(page)).toContainText("Ya entraron 25 de 25 personas: nadie más puede entrar mientras esté en pruebas.");
  await accessForm(page).getByRole("link", { name: "Personas" }).click();
  await expect(page.getByRole("heading", { level: 2, name: "Roles" })).toBeVisible();
});

// --- Conflicts ------------------------------------------------------------------------------

test("a change of the other form is nobody's conflict, and one of the same form is", async ({ page }) => {
  const api = await open(page, accessPath);
  const form = accessForm(page);
  const mfa = form.getByRole("checkbox", { name: "Pedirlo a todos" });
  await mfa.check();
  // The appearance has the same version.
  meanwhile(api, ({ appearance }) => { appearance.name = "Tienda de Acme"; });
  await saveAccess(page).click();
  await expect(form.getByRole("status")).toHaveText("Guardado.");
  await expect(page.getByRole("alert")).toHaveCount(0);
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Tienda de Acme");
  expect(api.changes.map(({ body }) => body.version)).toEqual([4, 5]);
  expect(api.settings.access.requireMfa).toBe(true);

  await form.getByRole("radio", { name: "Cualquiera con cuenta" }).check();
  meanwhile(api, ({ access }) => { access.requireMfa = false; });
  await saveAccess(page).click();
  await expect(form.getByRole("alert")).toContainText("Alguien cambió el acceso mientras escribías.");
  await expect(saveAccess(page)).toBeDisabled();
  expect(api.settings.access.entry).toBe("InviteOnly");
  await expectAccessible(page);
  await form.getByRole("button", { name: "Cargar lo actual" }).click();
  await expect(form.getByRole("radio", { name: "Sólo con invitación" })).toBeFocused();
  await expect(mfa).not.toBeChecked();
});

test("the appearance is saved over a change of the access, and a lost answer is recognized", async ({ page }) => {
  const api = await open(page, appearancePath);
  await page.getByLabel("Nombre de la aplicación").fill("Tienda de Acme");
  meanwhile(api, ({ access }) => { access.requireMfa = true; });
  await saveAppearance(page).click();
  await expect(appearanceForm(page).getByRole("status").filter({ hasText: "Guardado." })).toContainText("hasta 5 minutos más");
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Tienda de Acme");

  await routeOnce(page, (url) => url.pathname.endsWith("/appearance"), async (route) => {
    api.settings.appearance = { ...api.settings.appearance, primaryColor: "#0B5D3B" };
    api.version += 1;
    await route.abort("connectionreset");
  });
  await color(page, "Color de los botones").fill("0b5d3b");
  await saveAppearance(page).click();
  await expect(appearanceForm(page).getByRole("alert")).toContainText("Revisa tu conexión");
  await saveAppearance(page).click();
  await expect(appearanceForm(page).getByRole("status").filter({ hasText: "Guardado." })).toBeVisible();
  await expect(page.getByRole("alert")).toHaveCount(0);
});

test("what goes to production meanwhile is not saved without being looked at", async ({ page }) => {
  const api = await open(page, accessPath);
  const form = accessForm(page);
  await form.getByRole("radio", { name: "Cualquiera con cuenta" }).check();
  await expect(form).toContainText("Hasta 25 personas mientras esté en pruebas.");
  goToProduction(api);
  await saveAccess(page).click();
  await expect(form.getByRole("alert")).toContainText("No se guardó: alguien cambió la aplicación mientras tanto.");
  await expect(form).toContainText("Mientras escribías, la aplicación pasó a producción: ya no hay límite de personas ni aviso de que es una prueba, y su gente usará lo que guardes aquí.");
  await expect(form).not.toContainText("Hasta 25 personas");
  expect(api.changes).toHaveLength(1);
  expect(api.settings.access.entry).toBe("InviteOnly");
  await expectAccessible(page);
  // Having seen it, it is what they want.
  await expect(form.getByRole("radio", { name: "Cualquiera con cuenta" })).toBeChecked();
  await saveAccess(page).click();
  await expect(form.getByRole("status")).toHaveText("Guardado.");
  await expect(form).not.toContainText("Mientras escribías");
  expect(api.settings.access.entry).toBe("Open");

  // The same in the other form, and when it is turned off.
  await tab(page, "Apariencia").click();
  await page.getByLabel("Nombre de la aplicación").fill("Tienda de Acme");
  api.isActive = false;
  api.version += 1;
  await saveAppearance(page).click();
  await expect(appearanceForm(page).getByRole("alert")).toContainText("No se guardó");
  await expect(appearanceForm(page)).toContainText("Mientras escribías, alguien desactivó la aplicación");
  expect(api.changes).toHaveLength(3);
});

test("the addresses are not saved again by themselves in an application that is in production now", async ({ page }) => {
  const api = await open(page, shopPath);
  await page.getByLabel("Direcciones de salida").fill("https://tienda.acme.com/adios");
  goToProduction(api);
  meanwhile(api, ({ appearance }) => { appearance.name = "Tienda de Acme"; });
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(page.getByRole("region", { name: "Direcciones" }).getByRole("alert")).toContainText("No se guardó");
  await expect(page.getByRole("region", { name: "Direcciones" })).toContainText("la aplicación pasó a producción");
  expect(api.changes).toHaveLength(1);
});

test("addresses saved over a promotion that the page had not read say that people use them", async ({ page }) => {
  const api = await open(page, shopPath);
  const form = page.getByRole("region", { name: "Direcciones" });
  await page.getByLabel("Direcciones de salida").fill("https://tienda.acme.com/adios");
  goToProduction(api);
  // The version of the connection is the same: the server takes them.
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(form.getByRole("status")).toHaveText("Guardado. Mientras escribías, la aplicación pasó a producción: su gente ya usa estas direcciones.");
  await expect(form.getByRole("status")).toBeFocused();
  await expect(page.locator(".page-description")).toContainText("En producción");
  await expectAccessible(page);
  // The next time there is nothing new to tell.
  await page.getByLabel("Direcciones de salida").fill("https://tienda.acme.com/hasta-luego");
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(form.getByRole("status")).toHaveText("Guardado.");
});

test("addresses refused by a promotion that the page had not read say that it went to production", async ({ page }) => {
  const api = await open(page, shopPath);
  const form = page.getByRole("region", { name: "Direcciones" });
  await page.getByLabel("Direcciones de salida").fill("https://otra.example/adios");
  goToProduction(api);
  await page.route((url) => url.pathname.endsWith("/connection"), (route) => json(route, refusal("ADDRESS_NOT_IN_VERIFIED_DOMAIN", ["'https://otra.example/adios' must use HTTPS in a verified domain of the organization."]), 400));
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(form).toContainText("Mientras escribías, la aplicación pasó a producción: ya no hay límite de personas ni aviso de que es una prueba, y su gente usará lo que guardes aquí.");
  await expect(page.getByLabel("Direcciones de salida")).toHaveValue("https://otra.example/adios");
  await expect(page.getByLabel("Direcciones de salida")).toHaveAttribute("aria-invalid", "true");
  await expectAccessible(page);
});

test("says who enters with the domains that are already there", async ({ page }) => {
  const settings = signInSettings("Tienda web", "InviteOnly");
  settings.access.emailDomains = ["acme.com"];
  await open(page, accessPath, { settings });
  const form = accessForm(page);
  await form.getByRole("radio", { name: "Cualquiera con cuenta" }).check();
  await expect(consequences(page)).toHaveText(["Podrá entrar cualquiera con un correo de acme.com: quien no tenga cuenta de AuthCenter la creará al entrar."]);
  await expect(form.locator("label").filter({ hasText: "Cualquiera con cuenta" })).toContainText("Con un correo de los que se admiten");
  // One that can be taken for another shows how it is written on the internet.
  await page.getByLabel("Correos que se admiten").fill("асме.com");
  await expect(form).toContainText(`«асме.com» mezcla letras de varios alfabetos. En internet es ${new URL("https://асме.com").host}.`);
});

// --- Appearance -----------------------------------------------------------------------------

test("shows the sign-in with what is chosen, and what cannot be read", async ({ page }) => {
  const api = await open(page, appearancePath);
  const form = appearanceForm(page);
  const [buttons, background] = [color(page, "Color de los botones"), color(page, "Color del fondo")];
  const preview = page.locator(".panel-preview__page");
  await expect(form).toContainText("El logo se verá cuando la aplicación pase a producción.");
  await expect(preview).toContainText("Tienda web");
  // Plainly: what people see now is not that.
  await expect(page.locator(".panel-preview")).toContainText("Así se verá en producción");
  await expect(page.locator(".panel-preview")).toContainText("Mientras esté en pruebas, sale el escudo en lugar del logo y un aviso de que es una prueba.");
  await expect(preview).toContainText("Usar una passkey");
  await expect(preview).toContainText("¿Olvidaste tu contraseña?");
  await expect(preview).not.toContainText("Envíame un enlace de acceso");
  await expect(preview).not.toContainText("Crear cuenta");
  await expectAccessible(page);

  await buttons.fill("#FACC15");
  await expect(wrong(page)).toHaveText("Con este color no se leen bien los botones. Elige uno más oscuro.");
  await expect(preview.locator(".panel-preview__button")).toHaveCSS("background-color", "rgb(250, 204, 21)");
  await buttons.fill("#0b5d3b");
  await background.fill("#7d7d7d");
  await expect(wrong(page)).toHaveText("Con este fondo no se lee bien el texto. Elige uno más claro.");
  await saveAppearance(page).click();
  await expect(background).toBeFocused();
  expect(api.changes).toEqual([]);

  // With the picker too.
  await page.getByLabel("Elegir el color del fondo").fill("#fffdf5");
  await expect(background).toHaveValue("#FFFDF5");
  await expect(preview).toHaveCSS("background-color", "rgb(255, 253, 245)");
  await page.getByLabel("Nombre de la aplicación").fill("Tienda de Acme");
  await page.getByLabel("Página de ayuda").fill("acme.com/ayuda");
  await saveAppearance(page).click();
  await expect(wrong(page)).toHaveText("Debe empezar por https://.");
  await expect(page.getByLabel("Página de ayuda")).toBeFocused();
  await expectAccessible(page);
  await page.getByLabel("Página de ayuda").fill("https://acme.com/ayuda#correo");
  await expect(preview).toContainText("Soporte");
  await expect(preview).toContainText("Tienda de Acme");
  await saveAppearance(page).click();
  await expect(form.getByRole("status").filter({ hasText: "Guardado." })).toBeFocused();
  expect(api.changes).toEqual([{ path: "appearance", body: {
    name: "Tienda de Acme", primaryColor: "#0B5D3B", backgroundColor: "#FFFDF5", logoUrl: null, supportUrl: "https://acme.com/ayuda#correo", privacyUrl: null, termsUrl: null, version: 4
  } }]);
  await expectAccessible(page);
});

test("tells in its field what the server refuses", async ({ page }) => {
  const api = await open(page, appearancePath, { productionAt: "2026-12-21T18:00:00Z" });
  await expect(appearanceForm(page)).not.toContainText("cuando la aplicación pase a producción");
  await expect(page.locator(".panel-preview")).toContainText("Así se verá al entrar");
  await page.getByLabel("Dirección del logo").fill("https://ñandú.mx/logo.png");
  await page.getByLabel("Página de términos").fill("https://acme.com/terminos");
  await routeOnce(page, (url) => url.pathname.endsWith("/appearance"), (route) => json(route, refusal("ADDRESS_NOT_IN_VERIFIED_DOMAIN", [`'https://${new URL("https://ñandú.mx").host}/logo.png' must use HTTPS in a verified domain of the organization.`]), 400));
  await saveAppearance(page).click();
  await expect(wrong(page)).toHaveText("Su dominio no está comprobado.");
  await expect(page.getByLabel("Dirección del logo")).toBeFocused();
  await expect(page.locator("main")).not.toContainText(/must|English/);
  await expectAccessible(page);

  await page.getByLabel("Dirección del logo").fill("");
  await routeOnce(page, (url) => url.pathname.endsWith("/appearance"), (route) => json(route, refusal("VALIDATION_FAILED", ["The name must have 2 to 100 characters, without links or the word AuthCenter."]), 400));
  await page.getByLabel("Nombre de la aplicación").fill("AuthCenter");
  await saveAppearance(page).click();
  await expect(wrong(page)).toHaveText("Usa de 2 a 100 caracteres, sin enlaces ni la palabra AuthCenter.");
  await expect(page.getByLabel("Nombre de la aplicación")).toBeFocused();
  expect(api.changes).toEqual([]);
});

test("says when the logo does not load or is too big", async ({ page }) => {
  const asked: string[] = [];
  const picture = (side: number) => `<svg xmlns="http://www.w3.org/2000/svg" width="${side}" height="${side}"><rect width="100%" height="100%" fill="#0b5d3b"/></svg>`;
  await page.route("https://imagenes.example/**", (route) => {
    asked.push(new URL(route.request().url()).pathname);
    expect(route.request().headers().referer).toBeUndefined();
    if (asked.at(-1) === "/pagina") return route.fulfill({ contentType: "text/html", body: "<p>Una página</p>" });
    return route.fulfill({ contentType: "image/svg+xml", body: picture(asked.at(-1) === "/enorme.svg" ? 6000 : 200) });
  });
  await open(page, appearancePath);
  const logo = page.getByLabel("Dirección del logo");
  const image = page.locator(".panel-preview__page img");
  const warning = page.locator(".panel-link").getByRole("status");
  await logo.pressSequentially("https://imagenes.example/logo.svg");
  await expect(image).toBeVisible();
  await expect(warning).toHaveCount(0);
  // Not at every key.
  expect(asked.length).toBeLessThan(5);
  await logo.fill("https://imagenes.example/enorme.svg");
  await expect(warning).toContainText("Esta imagen es muy grande");
  await expect(image).toHaveCSS("width", "40px");
  await logo.fill("https://imagenes.example/pagina");
  await expect(warning).toContainText("No pudimos cargar esta imagen");
  await expect(image).toBeHidden();
  await expect(page.locator(".panel-preview__mark")).toBeVisible();
  await expectAccessible(page);
  // It may be a fault of a moment: it can be saved.
  await saveAppearance(page).click();
  await expect(page.getByText("Guardado.")).toBeVisible();
  await logo.fill("");
  await expect(warning).toHaveCount(0);
});

// --- Leaving without saving -----------------------------------------------------------------

test("asks before leaving what was written in any of the tabs", async ({ page }) => {
  const api = await open(page, shopPath, { people: 0 });
  const question = page.getByRole("dialog", { name: "¿Salir sin guardar?" });
  const stay = question.getByRole("button", { name: "Seguir aquí" });
  const written = "https://tienda.acme.com/una\nhttps://tienda.acme.com/dos";
  const returns = page.getByLabel("Direcciones de regreso");
  await returns.fill(written);
  // The tabs, the links of the notices and those of the panel.
  for (const link of [page.getByRole("link", { name: "Invitar a alguien" }), tab(page, "Personas"), tab(page, "Acceso"), page.getByRole("navigation", { name: "Empresa" }).getByRole("link", { name: "Equipo" })]) {
    await link.click();
    await expect(question).toContainText("Se perderá lo que cambiaste en esta página.");
    await stay.click();
    await expect(question).toHaveCount(0);
    await expect(returns).toHaveValue(written);
  }
  await expectAccessible(page);
  // The tab that is open loses nothing.
  await tab(page, "Conexión").click();
  await expect(question).toHaveCount(0);

  // Once saved, or with nothing changed, nobody asks.
  await page.getByRole("button", { name: "Guardar direcciones" }).click();
  await expect(page.getByText("Guardado.")).toBeVisible();
  await tab(page, "Acceso").click();
  await expect(accessForm(page)).toBeVisible();
  await page.goBack();
  await expect(returns).toHaveValue(written);
  await page.goForward();

  const mfa = accessForm(page).getByRole("checkbox", { name: "Pedirlo a todos" });
  await mfa.check();
  await page.goBack();
  await expect(question).toBeVisible();
  await stay.click();
  await expect(page).toHaveURL(/acceso$/);
  await expect(mfa).toBeChecked();
  await tab(page, "Apariencia").click();
  await question.getByRole("button", { name: "Salir sin guardar" }).click();
  await expect(appearanceForm(page)).toBeVisible();
  await expect(question).toHaveCount(0);

  // It asks again in the next one, which the same shell has.
  await page.getByLabel("Nombre de la aplicación").fill("Otra");
  await tab(page, "Conexión").click();
  await stay.click();
  await page.getByLabel("Nombre de la aplicación").fill("Tienda web ");
  await tab(page, "Conexión").click();
  await expect(returns).toBeVisible();
  expect(api.changes).toHaveLength(1);
});

test("signing out asks before the session ends", async ({ page }) => {
  let logouts = 0;
  await open(page, accessPath);
  await page.route("**/ui-api/session/logout", (route) => { logouts += 1; return json(route, undefined); });
  await page.route((url) => url.pathname === "/login", (route) => route.fulfill({ contentType: "text/html", body: "<!doctype html><title>Login</title>" }));
  const browserQuestions: string[] = [];
  page.on("dialog", (question) => { browserQuestions.push(question.type()); void question.accept(); });
  const signOut = page.getByRole("button", { name: "Cerrar sesión" });
  const question = page.getByRole("dialog", { name: "¿Salir sin guardar?" });
  const mfa = accessForm(page).getByRole("checkbox", { name: "Pedirlo a todos" });
  await mfa.check();
  await signOut.click();
  await expect(question).toBeVisible();
  await question.getByRole("button", { name: "Seguir aquí" }).click();
  await expect(signOut).toBeFocused();
  expect(logouts).toBe(0);
  await saveAccess(page).click();
  await expect(page.getByText("Guardado.")).toBeVisible();
  await mfa.uncheck();
  await signOut.click();
  await question.getByRole("button", { name: "Salir sin guardar" }).click();
  await expect(page).toHaveURL(/\/login/);
  expect(logouts).toBe(1);
  expect(browserQuestions).toEqual([]);
});

test("a sign-out that fails leaves what was written, and leaving asks again", async ({ page }) => {
  await open(page, accessPath);
  const answers = [500, 204];
  await page.route("**/ui-api/session/logout", (route) => {
    const status = answers.shift()!;
    return status === 204 ? route.fulfill({ status }) : json(route, refusal("INTERNAL_ERROR"), status);
  });
  await page.route((url) => url.pathname === "/login", (route) => route.fulfill({ contentType: "text/html", body: "<!doctype html><title>Login</title>" }));
  const signOut = page.getByRole("button", { name: "Cerrar sesión" });
  const question = page.getByRole("dialog", { name: "¿Salir sin guardar?" });
  const mfa = accessForm(page).getByRole("checkbox", { name: "Pedirlo a todos" });
  await mfa.check();
  await signOut.click();
  await question.getByRole("button", { name: "Salir sin guardar" }).click();
  await expect(page.getByRole("alert").filter({ hasText: "Tu sesión sigue abierta" })).toBeVisible();
  await expect(mfa).toBeChecked();

  await tab(page, "Personas").click();
  await expect(question).toBeVisible();
  await question.getByRole("button", { name: "Seguir aquí" }).click();
  await signOut.click();
  await question.getByRole("button", { name: "Salir sin guardar" }).click();
  await expect(page).toHaveURL(/\/login/);
});

test("what was being written when the session ended is there after signing in again", async ({ page }) => {
  const api = await open(page, accessPath);
  await page.route((url) => url.pathname === "/login", (route) => route.fulfill({ contentType: "text/html", body: "<!doctype html><title>Login</title>" }));
  const domains = page.getByLabel("Correos que se admiten");
  await domains.fill("acme.com\npeñafiel.example\n");
  let ended = true;
  await page.route((url) => url.pathname.endsWith("/access"), (route) => ended ? json(route, refusal("UNAUTHORIZED"), 401) : route.fallback());
  await saveAccess(page).click();
  await expect(page).toHaveURL(/\/login/);
  ended = false;
  await page.goto(`/empresas/${acmeId}${accessPath}`);
  await expect(accessForm(page)).toContainText("Tu sesión terminó antes de guardar. Esto es lo que habías escrito: revísalo y guarda.");
  await expect(domains).toHaveValue("acme.com\npeñafiel.example\n");
  await expectAccessible(page);
  await saveAccess(page).click();
  await expect(accessForm(page).getByRole("status")).toHaveText("Guardado.");
  await expect(accessForm(page)).not.toContainText("Tu sesión terminó");
  expect(api.settings.access.emailDomains).toHaveLength(2);
  // What is written now is not what was there.
  await domains.fill("acme.com\n");
  await expect(accessForm(page).getByRole("status")).toHaveCount(0);
  await expect(accessForm(page)).not.toContainText("Tu sesión terminó");
  await domains.fill("acme.com\npeñafiel.example");
  // Once.
  await page.reload();
  await expect(domains).toHaveValue("acme.com\npeñafiel.example");
  await expect(accessForm(page)).not.toContainText("Tu sesión terminó");
});

test("what was there after signing in again is forgotten once the present is loaded", async ({ page }) => {
  const api = await open(page, accessPath);
  await page.route((url) => url.pathname === "/login", (route) => route.fulfill({ contentType: "text/html", body: "<!doctype html><title>Login</title>" }));
  const domains = page.getByLabel("Correos que se admiten");
  await domains.fill("acme.com");
  let ended = true;
  await page.route((url) => url.pathname.endsWith("/access"), (route) => ended ? json(route, refusal("UNAUTHORIZED"), 401) : route.fallback());
  await saveAccess(page).click();
  await expect(page).toHaveURL(/\/login/);
  ended = false;
  await page.goto(`/empresas/${acmeId}${accessPath}`);
  await expect(accessForm(page)).toContainText("Tu sesión terminó antes de guardar.");

  meanwhile(api, ({ access }) => { access.emailDomains = ["acme.mx"]; });
  await saveAccess(page).click();
  await page.getByRole("button", { name: "Cargar lo actual" }).click();
  await expect(domains).toHaveValue("acme.mx");
  await domains.fill("acme.mx\nacme.com");
  await expect(accessForm(page)).toContainText("Cuando guardes:");
  await expect(accessForm(page)).not.toContainText("Tu sesión terminó");
});

test("what somebody else was writing is not shown to whoever signs in after them", async ({ page }) => {
  await open(page, accessPath);
  await page.route((url) => url.pathname === "/login", (route) => route.fulfill({ contentType: "text/html", body: "<!doctype html><title>Login</title>" }));
  await page.getByLabel("Correos que se admiten").fill("secreto.example");
  await page.route((url) => url.pathname.endsWith("/access"), (route) => json(route, refusal("UNAUTHORIZED"), 401));
  await saveAccess(page).click();
  await expect(page).toHaveURL(/\/login/);
  await page.route("**/ui-api/session", (route) => json(route, { user: { id: otherId, name: "Eva", email: "eva@acme.test", applications: ["AUTHCENTER_ORGANIZATIONS"], roles: [], permissions: [] }, csrfToken: "e2e-csrf" }));
  await page.goto(`/empresas/${acmeId}${accessPath}`);
  await expect(page.getByLabel("Correos que se admiten")).toHaveValue("");
  await expect(accessForm(page)).not.toContainText("Tu sesión terminó");
});

test("whoever leaves right after a change is asked too", async ({ page }) => {
  await open(page, shopPath);
  await tab(page, "Acceso").click();
  await expect(accessForm(page)).toBeVisible();
  // In the same turn of the page, before anything else can run.
  await accessForm(page).getByRole("checkbox", { name: "Pedirlo a todos" }).evaluate((input: HTMLInputElement) => { input.click(); history.back(); });
  await expect(page.getByRole("dialog", { name: "¿Salir sin guardar?" })).toBeVisible();
});

test("a question about the secret does not take away the one about the addresses", async ({ page }) => {
  const api = await open(page, `${shopPath}/personas`);
  await tab(page, "Conexión").click();
  await page.getByLabel("Direcciones de salida").fill("https://tienda.acme.com/adios");
  await page.route((url) => url.pathname.endsWith("/rotate-secret"), (route) => json(route, { clientSecret: "an-example-secret-for-tests" }));
  await page.getByRole("button", { name: "Cambiar el secreto" }).click();
  const identity = page.getByRole("dialog", { name: "Cambiar el secreto de Tienda web" });
  await identity.getByLabel("Tu contraseña actual").fill("Secret123!");
  await identity.getByRole("button", { name: "Cambiar el secreto" }).click();
  await page.getByRole("button", { name: "Ya guardé el secreto" }).click();
  await page.goBack();
  await expect(page.getByRole("dialog", { name: "¿Salir sin guardar?" })).toBeVisible();
  await page.getByRole("button", { name: "Seguir aquí" }).click();
  await expect(page.getByLabel("Direcciones de salida")).toHaveValue("https://tienda.acme.com/adios");
  expect(api.changes).toEqual([]);
});

// --- Activity -------------------------------------------------------------------------------

test("tells by days what happened, also of whoever is not there any more", async ({ page }) => {
  await page.clock.setFixedTime("2026-12-29T18:00:00Z");
  const events = [
    // Still the 29th in Mexico, already the 30th in Greenwich.
    happened("PersonEntered", "2026-12-30T05:30:00Z", { person: luis }),
    happened("SomethingNew", "2026-12-29T17:00:00Z", { person: luis }),
    happened("SignInFailed", "2026-12-29T16:00:00Z", { person: luis, succeeded: false }),
    happened("PersonEntered", "2026-12-28T16:00:00Z", { person: gone }),
    happened("PersonRemoved", "2026-12-28T15:00:00Z", { actor: ana, person: { kind: "Person", name: "Eva Soto", email: null } }),
    happened("MemberJoined", "2026-12-20T15:00:00Z", { applicationName: null, person: ana, detail: "Administrator" })
  ];
  await open(page, "/actividad", { events });
  const day = (name: string) => page.getByRole("region", { name }).getByRole("listitem");
  await expect(day("Hoy, 29 de diciembre de 2026")).toHaveText([/11:30.*Luis Pérez entró en Tienda web\.luis@cliente\.test$/, /10:00.*No se completó un inicio de sesión en Tienda web con la cuenta de Luis Pérez\./]);
  await expect(day("Ayer, 28 de diciembre de 2026")).toHaveText([/Persona que ya no está entró en Tienda web\.$/, /Ana Ruiz quitó a Eva Soto de Tienda web\.$/]);
  await expect(day("20 de diciembre de 2026")).toHaveText([/Ana Ruiz entró en el equipo, con el papel de Administrador\./]);
  await expect(page.getByRole("listitem")).toHaveCount(5);
  await expect(page.locator("main")).not.toContainText(/SomethingNew|null|undefined/);
  await expect(page.getByRole("button", { name: "Ver más" })).toHaveCount(0);
  await expectAccessible(page);

  await page.getByLabel("Mostrar").focus();
  await page.getByLabel("Mostrar").selectOption("Almacén");
  await expect(page.getByText("Aquí verás los cambios de esta aplicación y quién entra en ella.")).toBeVisible();
  await expect(page.getByLabel("Mostrar")).toBeFocused();
  await page.getByLabel("Mostrar").selectOption("Tienda web");
  await expect(page.getByRole("listitem")).toHaveCount(4);
});

test("loads the older ones fifty at a time, and a failure keeps those on screen", async ({ page }) => {
  const events = Array.from({ length: 120 }, (_, index) => happened("PersonEntered", new Date(Date.UTC(2026, 11, 28, 18) - index * 3_600_000).toISOString(), { person: { ...luis, name: `Persona ${index + 1}` } }));
  const api = await open(page, "/actividad", { events });
  const rows = page.getByRole("listitem");
  const more = page.getByRole("button", { name: "Ver más" });
  await expect(rows).toHaveCount(50);
  await more.click();
  await expect(rows).toHaveCount(100);
  await expect(rows.filter({ hasText: "Persona 51 " })).toBeFocused();

  await routeOnce(page, (url) => url.pathname.endsWith("/activity"), (route) => json(route, refusal("RATE_LIMIT_EXCEEDED"), 429));
  await more.click();
  await expect(page.getByRole("alert")).toHaveText("Pediste muchas páginas seguidas. Espera un minuto y vuelve a intentarlo.");
  await expect(rows).toHaveCount(100);
  await expectAccessible(page);
  // Nor is it read again whole when somebody comes back to the tab.
  const read = api.pages.length;
  await page.evaluate(() => document.dispatchEvent(new Event("visibilitychange", { bubbles: true })));
  await more.click();
  await expect(rows).toHaveCount(120);
  await expect(page.getByRole("alert")).toHaveCount(0);
  await expect(more).toHaveCount(0);
  await expect(rows.nth(100)).toBeFocused();
  expect(api.pages.length).toBe(read + 1);
});

test("a page where everything is unknown does not end the list, and an empty one says what will be there", async ({ page }) => {
  const api = await open(page, "/actividad", { events: [...Array.from({ length: 50 }, () => happened("SomethingNew", "2026-12-28T18:00:00Z")), happened("RoleCreated", "2026-12-27T18:00:00Z", { actor: ana, detail: "Cajero" })] });
  await page.getByRole("button", { name: "Ver más" }).click();
  await expect(page.getByRole("listitem")).toContainText("Ana Ruiz creó el rol Cajero en Tienda web.");
  api.events = [];
  await page.reload();
  await expect(page.getByText("Aquí verás los cambios de tu equipo y las entradas a tus aplicaciones.")).toBeVisible();
  await expectAccessible(page);

  let limited = true;
  await page.route((url) => url.pathname.endsWith("/activity"), (route) => limited ? json(route, refusal("RATE_LIMIT_EXCEEDED"), 429) : route.fallback());
  await page.reload();
  await expect(page.getByRole("heading", { name: "No pudimos cargar la actividad" })).toBeVisible();
  await expect(page.locator("main")).toContainText("Espera un minuto");
  limited = false;
  await page.getByRole("button", { name: "Reintentar" }).click();
  await expect(page.getByText("Todavía no hay actividad")).toBeVisible();
});

// --- Who can change it, and what fits -------------------------------------------------------

test("a reader and a suspended organization see everything and change nothing", async ({ page }) => {
  const settings = signInSettings("Tienda web", "Open");
  Object.assign(settings.access, { allowEmailLink: true, requireMfa: true, emailDomains: ["acme.com", "xn--peafiel-5za.example"], defaultRoleId: "70707070-0000-4000-8000-000000000001" });
  Object.assign(settings.appearance, { termsUrl: "https://acme.com/terminos" });
  const api = await open(page, accessPath, { role: "Reader", settings, events: [happened("PersonEntered", "2026-12-28T18:00:00Z", { person: luis })] });
  for (const [role, status] of [["Reader", "Active"], ["Administrator", "Suspended"]] as const) {
    Object.assign(api, { role, status });
    await page.goto(`/empresas/${acmeId}${accessPath}`);
    const access = page.getByRole("region", { name: "Acceso" });
    for (const text of ["Cualquiera con cuenta", "Contraseña o enlace por correo. Las passkeys funcionan siempre.", "Se pide a todos", "acme.com", "peñafiel.example", "Cajero"]) await expect(access).toContainText(text);
    await expect(page.locator("main").locator("input, textarea, select, main button")).toHaveCount(0);
    await expectAccessible(page);
    await tab(page, "Apariencia").click();
    const appearance = page.getByRole("region", { name: "Apariencia" });
    await expect(appearance).toContainText("https://acme.com/terminos");
    // As the page has them with both ways in and open to anybody.
    for (const text of ["¿Olvidaste tu contraseña?", "Envíame un enlace de acceso", "Crear cuenta"]) await expect(page.locator(".panel-preview__page")).toContainText(text);
    await expect(page.locator("main").locator("input, textarea, select")).toHaveCount(0);
    await expect(page.getByRole("button", { name: /Guardar/ })).toHaveCount(0);
    await expectAccessible(page);
    await page.getByRole("navigation", { name: "Empresa" }).getByRole("link", { name: "Actividad" }).click();
    await expect(page.getByRole("listitem").filter({ hasText: "Luis Pérez entró en Tienda web." })).toBeVisible();
  }
});

test("whoever stops administering is told why nothing was saved", async ({ page }) => {
  const api = await open(page, accessPath);
  await accessForm(page).getByRole("checkbox", { name: "Pedirlo a todos" }).check();
  api.role = "Reader";
  await saveAccess(page).click();
  await expect(page.getByRole("region", { name: "Acceso" }).getByRole("alert")).toContainText("Ya no administras esta empresa");
  // There is nothing to lose any more.
  await tab(page, "Apariencia").click();
  await expect(page.getByRole("region", { name: "Apariencia" })).toBeVisible();
});

test("the longest and the strangest names fit", async ({ page }) => {
  const long = `${"Papelería y regalos ".repeat(5)}`.trim().slice(0, 100);
  const unbroken = "W".repeat(100);
  const settings = signInSettings(unbroken, "Open");
  const longest = `${"a".repeat(60)}.`.repeat(3) + "example";
  Object.assign(settings.access, { emailDomains: [longest, "acme.com"], defaultRoleId: "70707070-0000-4000-8000-000000000001" });
  Object.assign(settings.appearance, { termsUrl: `https://acme.com/${"x".repeat(400)}` });
  const named = { kind: "Person", name: "דנה <b>כהן</b>", email: `${"m".repeat(64)}@${"n".repeat(60)}.example` } as const;
  const api = await open(page, accessPath, {
    settings, roles: [{ id: "70707070-0000-4000-8000-000000000001", name: "R".repeat(50), people: 1, isDefault: true }],
    events: [happened("PersonRolesChanged", "2026-12-28T18:00:00Z", { applicationName: unbroken, actor: { ...ana, name: long }, person: named, detail: Array.from({ length: 20 }, () => "R".repeat(50)).join(", ") })]
  });
  await accessForm(page).getByRole("checkbox", { name: "Pedirlo a todos" }).check();
  await page.getByLabel("Correos que se admiten").fill(longest);
  await expectAccessible(page);
  await saveAccess(page).click();
  await expect(page.getByText("Guardado.")).toBeVisible();
  await tab(page, "Apariencia").click();
  await expect(page.locator(".panel-preview__page")).toContainText(unbroken);
  await expectAccessible(page);
  api.role = "Reader";
  await page.reload();
  await expect(page.getByRole("region", { name: "Apariencia" })).toBeVisible();
  await expectAccessible(page);
  await page.goto(`/empresas/${acmeId}/actividad`);
  await expect(page.getByRole("listitem")).toContainText("<b>");
  await expectAccessible(page);
});

test("the tabs and the pages fit in a narrow phone", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await open(page, accessPath, { events: [happened("PersonEntered", "2026-12-28T18:00:00Z", { person: luis })] });
  await expect(accessForm(page)).toBeVisible();
  await expectAccessible(page);
  await tab(page, "Apariencia").click();
  await expect(appearanceForm(page)).toBeVisible();
  await expectAccessible(page);
  await page.getByRole("link", { name: "Actividad" }).click();
  await expect(page.getByRole("listitem").filter({ hasText: "Luis Pérez entró" })).toBeVisible();
  await expectAccessible(page);
});
