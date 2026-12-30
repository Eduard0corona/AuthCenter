import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Locator, type Page, type Route } from "@playwright/test";
import { json, mockStepUp, routeOnce, routeUntilTold, signInSettings } from "./support";

// The organizations panel is its own build, served by its own development server.
test.use({ baseURL: "http://127.0.0.1:5175", timezoneId: "America/Mexico_City" });

const me = "a0a0a0a0-a0a0-4a0a-8a0a-a0a0a0a0a0a0";
const acmeId = "c1c1c1c1-c1c1-4c1c-8c1c-c1c1c1c1c1c1";
const shopId = "50505050-5050-4050-8050-505050505050";
const shopPath = `/aplicaciones/${shopId}`;
const peoplePath = `${shopPath}/personas`;

type Role = "Administrator" | "Reader";
interface MockRole { id: string; name: string; isDefault: boolean }
interface MockPerson { userId: string; fullName: string; email: string; roles: string[]; joinedAt: string; lastEntryAt: string | null }
interface MockInvitation { id: string; to: "team" | "shop"; email: string; state: "Pending" | "Accepted" | "Expired"; role: string | null; sentAt: string; expiresAt: string; acceptedAt: string | null }

/** What the clock of the browser says, and that of the server. */
const NOW = "2026-12-29T18:00:00Z";
let made = 0;
const newId = (kind: string) => `${kind.repeat(8)}-0000-4000-8000-${String(made += 1).padStart(12, "0")}`;
const role = (name: string, isDefault = false): MockRole => ({ id: newId("7"), name, isDefault });
function person(fullName: string, changes: Partial<MockPerson> = {}): MockPerson {
  return { userId: newId("9"), fullName, email: `${fullName.split(" ")[0]!.toLowerCase()}@cliente.test`, roles: [], joinedAt: "2026-12-20T18:00:00Z", lastEntryAt: "2026-12-27T18:30:00Z", ...changes };
}
const crowd = (count: number) => Array.from({ length: count }, (_, index) => person(`Persona ${String(index + 1).padStart(4, "0")}`, { email: `p${index + 1}@cliente.test` }));
function invitation(to: "team" | "shop", email: string, changes: Partial<MockInvitation> = {}): MockInvitation {
  return { id: newId("6"), to, email, state: "Pending", role: to === "team" ? "Reader" : null, sentAt: "2026-12-26T18:00:00Z", expiresAt: "2027-01-02T18:00:00Z", acceptedAt: null, ...changes };
}

function refusal(errorCode: string) {
  return { success: false, errorCode, message: `English text of ${errorCode} about Tienda web.`, details: ["English detail."], traceId: "trace-7" };
}

/** The team, the people of an application, its roles and the invitations to both, as the server answers them. */
class PeopleApi {
  role: Role = "Administrator";
  status: "Active" | "Suspended" = "Active";
  member = true;
  organizationName = "Acme";
  maxMembers = 20;
  application = { name: "Tienda web", isActive: true, productionAt: null as string | null, entry: "InviteOnly" as "InviteOnly" | "Open" };
  members = [{ userId: me, fullName: "Ana Ruiz", email: "ana@acme.test", role: "Administrator" as Role, isActive: true, canOpenPanel: true, joinedAt: "2026-12-20T18:00:00Z", version: 7 }];
  people: MockPerson[] = [];
  roles: MockRole[] = [];
  invitations: MockInvitation[] = [];
  /** Codes to refuse the next changes with, whatever they are. */
  readonly refusals: [string, number][] = [];
  readonly purposes: string[] = [];
  readonly changes: { method: string; path: string; body: unknown; proof: string | undefined }[] = [];
  readonly searches: string[] = [];

  async install(page: Page) {
    await page.route("**/ui-api/session", (route) => json(route, {
      user: { id: me, name: "Ana Ruiz", email: "ana@acme.test", applications: ["AUTHCENTER_ORGANIZATIONS"], roles: [], permissions: [] }, csrfToken: "e2e-csrf"
    }));
    await mockStepUp(page, (purpose) => this.purposes.push(purpose));
    await page.route((url) => url.pathname.startsWith("/api/organizations"), (route) => this.answer(route));
  }

  private answer(route: Route) {
    const request = route.request();
    const url = new URL(request.url());
    const method = request.method();
    const [, , , organizationId, area, id, part, partId] = url.pathname.split("/");
    if (method !== "GET") this.changes.push({ method, path: url.pathname, body: request.postDataJSON() as unknown, proof: request.headers()["x-authcenter-reauthentication"] });
    const organization = { id: acmeId, name: this.organizationName, status: this.status, role: this.role };
    if (!organizationId) return json(route, { canCreate: true, creationBlockedCode: null, termsVersion: "1", termsUrl: null, dataProcessingUrl: null, organizations: [organization] });
    if (!this.member || organizationId !== acmeId) return json(route, refusal("ORGANIZATION_NOT_FOUND"), 404);
    if (!area) return json(route, { ...organization, statusReason: this.status === "Suspended" ? "Impago" : null, createdAt: "2026-12-20T18:00:00Z", version: 3 });
    if (method !== "GET" && this.role !== "Administrator") return json(route, refusal("ORGANIZATION_ROLE_REQUIRED"), 403);
    if (method !== "GET" && this.status !== "Active") return json(route, refusal("ORGANIZATION_SUSPENDED"), 409);
    const refused = method === "GET" ? undefined : this.refusals.shift();
    if (refused) return json(route, refusal(refused[0]), refused[1]);
    if (area === "members") return json(route, this.members);
    if (area === "invitations") return id ? this.changeInvitation(route, id) : this.answerInvitations(route, "team");
    if (!id) return json(route, { applications: [this.describe()], maxPeopleInTesting: 25, maxApplicationsIncludingInactive: 50, canCreate: true });
    if (id !== shopId) return json(route, refusal("APPLICATION_NOT_FOUND"), 404);
    if (part === "activate") this.application.isActive = true;
    if (!part || part === "activate") return json(route, this.describe());
    if (part === "invitations") return this.answerInvitations(route, "shop");
    return part === "roles" ? this.answerRoles(route, partId) : this.answerPeople(route, url, partId);
  }

  private answerInvitations(route: Route, to: "team" | "shop") {
    const request = route.request();
    if (request.method() === "GET") return json(route, this.shown(to));
    if (to === "team" && request.headers()["x-authcenter-reauthentication"] !== "single-use-proof") return json(route, refusal("REAUTHENTICATION_REQUIRED"), 403);
    const { email, role: memberRole, roleId } = request.postDataJSON() as { email: string; role?: Role; roleId?: string };
    if (!/^[A-Za-z0-9._+-]+@[A-Za-z0-9.-]+$/.test(email)) return json(route, refusal("VALIDATION_FAILED"), 400);
    if (to === "shop" && !this.application.isActive) return json(route, refusal("APPLICATION_INACTIVE"), 409);
    const given = this.roles.find((item) => item.id === roleId);
    if (roleId && !given) return json(route, refusal("ROLE_NOT_FOUND"), 404);
    return this.send(route, to, email, to === "team" ? memberRole! : given?.name ?? null);
  }

  /** Also what sending it again does. */
  private send(route: Route, to: "team" | "shop", email: string, roleName: string | null, replaced?: MockInvitation) {
    const same = (item: { email: string }) => item.email.toLowerCase() === email.toLowerCase();
    if (to === "team" ? this.members.some(same) : this.people.some(same)) return json(route, refusal(to === "team" ? "ALREADY_A_MEMBER" : "ALREADY_IN_APPLICATION"), 409);
    const others = this.invitations.filter((item) => item.to === to && item !== replaced && item.state !== "Accepted");
    if (others.some((item) => same(item) && item.state === "Pending")) return json(route, refusal("ALREADY_INVITED"), 409);
    if (to === "team" && this.members.length + others.filter((item) => item.state === "Pending").length >= this.maxMembers) return json(route, refusal("MEMBER_LIMIT_REACHED"), 409);
    const sent = invitation(to, email, { role: roleName, sentAt: NOW, expiresAt: "2027-01-05T18:00:00Z" });
    this.invitations = [sent, ...this.invitations.filter((item) => item.to !== to || !same(item) || item.state === "Accepted")];
    return json(route, dto(sent), replaced ? 200 : 201);
  }

  /** Another administrator sends it again, from another page. */
  resendElsewhere(email: string, sentAt = "2026-12-29T17:30:00Z", roleName?: string) {
    const old = this.invitations.find((item) => item.email === email)!;
    this.invitations = [...this.invitations.filter((item) => item !== old), { ...old, id: newId("6"), role: roleName ?? old.role, state: "Pending", sentAt, expiresAt: "2027-01-05T17:30:00Z" }];
  }

  private changeInvitation(route: Route, id: string) {
    const target = this.invitations.find((item) => item.id === id);
    if (!target) return json(route, refusal("INVITATION_NOT_FOUND"), 404);
    if (target.state === "Accepted") return json(route, refusal(target.to === "team" ? "ALREADY_A_MEMBER" : "ALREADY_IN_APPLICATION"), 409);
    if (route.request().method() === "POST") return this.send(route, target.to, target.email, target.role, target);
    this.invitations = this.invitations.filter((item) => item !== target);
    return json(route, undefined);
  }

  private answerPeople(route: Route, url: URL, userId: string | undefined) {
    const request = route.request();
    if (request.method() === "GET" && userId) {
      const found = this.people.find((item) => item.userId === userId);
      return found ? json(route, this.describePerson(found)) : json(route, refusal("PERSON_NOT_FOUND"), 404);
    }
    if (request.method() === "GET") {
      const [search, page] = [url.searchParams.get("search") ?? "", Number(url.searchParams.get("page") ?? 1)];
      this.searches.push(search);
      const found = [...this.people].sort((one, other) => one.fullName < other.fullName ? -1 : 1).filter((item) => `${item.fullName} ${item.email}`.toLowerCase().includes(search.toLowerCase()));
      return json(route, { people: found.slice((page - 1) * 50, page * 50).map((item) => this.describePerson(item)), total: found.length, page, pageSize: 50 });
    }
    const target = this.people.find((item) => item.userId === userId);
    if (!target) return json(route, refusal("PERSON_NOT_FOUND"), 404);
    if (request.method() === "DELETE") {
      this.people = this.people.filter((item) => item !== target);
      // Those that are pending end with the access, and an accepted one is only listed while the person is in.
      this.invitations = this.invitations.filter((item) => item.to !== "shop" || item.state === "Expired" || item.email.toLowerCase() !== target.email.toLowerCase());
      return json(route, undefined);
    }
    const { roleIds, expectedRoleIds } = request.postDataJSON() as { roleIds: string[]; expectedRoleIds: string[] };
    const same = (one: string[], other: string[]) => JSON.stringify([...one].sort()) === JSON.stringify([...other].sort());
    if (roleIds.some((wanted) => !this.roles.some((item) => item.id === wanted))) return json(route, refusal("ROLE_NOT_FOUND"), 404);
    if (!same(target.roles, roleIds) && !same(target.roles, expectedRoleIds)) return json(route, refusal("CONCURRENCY_CONFLICT"), 409);
    target.roles = roleIds;
    return json(route, this.describePerson(target));
  }

  private answerRoles(route: Route, roleId: string | undefined) {
    const request = route.request();
    if (request.method() === "GET") return json(route, [...this.roles].sort((one, other) => one.name < other.name ? -1 : 1).map((item) => this.describeRole(item)));
    if (request.method() === "POST") {
      const name = (request.postDataJSON() as { name: string }).name.trim();
      if (this.roles.some((item) => item.name.toLowerCase() === name.toLowerCase())) return json(route, refusal("ROLE_EXISTS"), 409);
      if (this.roles.length >= 20) return json(route, refusal("ROLE_LIMIT_REACHED"), 409);
      const created = role(name);
      this.roles.push(created);
      return json(route, this.describeRole(created), 201);
    }
    const target = this.roles.find((item) => item.id === roleId);
    if (!target) return json(route, refusal("ROLE_NOT_FOUND"), 404);
    if (target.isDefault || this.people.some((item) => item.roles.includes(target.id)) || this.invitations.some((item) => item.state === "Pending" && item.role === target.name)) return json(route, refusal("ROLE_IN_USE"), 409);
    this.roles = this.roles.filter((item) => item !== target);
    for (const item of this.invitations) if (item.to === "shop" && item.role === target.name) item.role = null;
    return json(route, undefined);
  }

  shown(to: "team" | "shop") {
    return this.invitations.filter((item) => item.to === to).sort((one, other) => one.sentAt < other.sentAt ? 1 : -1).map(dto);
  }

  private describeRole(item: MockRole) {
    return { ...item, people: this.people.filter((holder) => holder.roles.includes(item.id)).length };
  }

  private describePerson(item: MockPerson) {
    return { ...item, roles: item.roles.map((id) => this.roles.find((given) => given.id === id)!).map(({ id, name }) => ({ id, name })) };
  }

  private describe() {
    const { entry, ...application } = this.application;
    return {
      id: shopId, type: "Web", clientId: "app-example", authority: "https://authcenter.example", scopes: ["openid", "email"], redirectUris: ["https://tienda.acme.com/signin-authcenter"],
      postLogoutRedirectUris: [], allowedOrigins: [], backchannelLogoutUri: null, ...application, ...signInSettings(application.name, entry), inTesting: !this.application.productionAt, people: this.people.length, maxPeopleInTesting: 25,
      createdAt: "2026-12-20T18:00:00Z", productionProblems: [], version: 4, connectionVersion: 9
    };
  }
}

const dto = ({ id, email, state, role: given, sentAt, expiresAt, acceptedAt }: MockInvitation) => ({ id, email, state, role: given, sentAt, expiresAt, acceptedAt });

async function open(page: Page, path: string, changes: Partial<PeopleApi> = {}): Promise<PeopleApi> {
  const api = Object.assign(new PeopleApi(), changes);
  await page.clock.setFixedTime(new Date(NOW));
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

/** The answer of the next change to that path is lost, once the server made it. */
async function loseAnswer(page: Page, path: RegExp, method: string) {
  let lost = false;
  await page.route((url) => path.test(url.pathname), async (route) => {
    if (lost || route.request().method() !== method) return route.fallback();
    lost = true;
    // Through the page itself, so that the simulated API answers it.
    const headers = route.request().headers();
    await page.evaluate(([url, init]) => fetch(url, init), [`${route.request().url()}`, { method, headers, body: route.request().postData() }] as const);
    return route.abort("connectionreset");
  });
}

/** The answers to that path wait until they are released. */
async function hold(page: Page, path: RegExp, method: string): Promise<() => void> {
  let release = () => undefined as void;
  const held = new Promise<void>((resolve) => { release = resolve; });
  await page.route(path, async (route) => {
    if (route.request().method() === method) await held;
    await route.fallback();
  });
  return release;
}

const heading = (page: Page, name: string) => page.getByRole("heading", { level: 1, name });
const section = (page: Page, name: string) => page.getByRole("region", { name, exact: true });
const listed = (page: Page, list: string) => page.getByRole("list", { name: list, exact: true }).getByRole("listitem");
const row = (page: Page, list: string, text: string | RegExp) => listed(page, list).filter({ hasText: text });
const form = (page: Page) => page.getByRole("form", { name: "Invitar a alguien" });
const wrong = (scope: Page | Locator) => scope.locator(".field-error");

async function invite(page: Page, email: string) {
  await form(page).getByLabel("Correo").fill(email);
  await form(page).getByRole("button", { name: "Enviar la invitación" }).click();
}

const ALREADY = "ya tiene una invitación pendiente";

test("invites somebody to an application, sends it again and cancels it", async ({ page }) => {
  const cashier = role("Cajero");
  const api = await open(page, shopPath, { roles: [cashier] });
  // Whoever has just registered it is taken to where people are invited.
  await expect(page.getByText("Todavía no puede entrar nadie.")).toBeVisible();
  await expect(page.locator("main")).not.toContainText("aún no están disponibles");
  await page.getByRole("link", { name: "Invitar a alguien" }).click();
  await expect(page).toHaveURL(`/empresas/${acmeId}${peoplePath}`);
  // The link is gone with its page.
  await expect(page.getByRole("heading", { level: 2, name: "Personas" })).toBeFocused();
  await expect(page.getByRole("navigation", { name: "Aplicación" }).getByRole("link")).toHaveText(["Conexión", "Personas", "Acceso", "Apariencia"]);
  await expect(page.getByRole("link", { name: "Personas" })).toHaveAttribute("aria-current", "page");
  await expect(page.getByRole("link", { name: "Conexión" })).not.toHaveAttribute("aria-current", "page");
  await expect(section(page, "Personas")).toContainText("Ahora no hay nadie");
  await expectAccessible(page);

  // The form is there: it is what comes next. What is wrong is said before sending.
  const send = form(page).getByRole("button", { name: "Enviar la invitación" });
  await send.click();
  await expect(wrong(page)).toHaveText("Escribe un correo, como ana@acme.com.");
  await expect(form(page).getByLabel("Correo")).toBeFocused();
  await invite(page, "josé@cliente.test");
  await expect(wrong(page)).toContainText("letras sin acentos ni eñes");
  await expectAccessible(page);
  expect(api.changes).toEqual([]);

  await form(page).getByLabel("Rol").selectOption("Cajero");
  await form(page).getByLabel("Correo").fill(" Luis@cliente.test ");
  await send.dblclick();
  const sent = page.getByRole("status").filter({ hasText: "Enviamos" });
  await expect(sent).toHaveText("Enviamos la invitación a Luis@cliente.test. Caduca el 5 de enero de 2027.");
  await expect(sent).toBeFocused();
  expect(api.changes).toEqual([{ method: "POST", path: `/api/organizations/${acmeId}/applications/${shopId}/invitations`, body: { email: "Luis@cliente.test", roleId: cashier.id }, proof: undefined }]);
  // Ready for the next one, with the same role.
  await expect(form(page).getByLabel("Correo")).toHaveValue("");
  await expect(form(page).getByLabel("Rol")).toHaveValue(cashier.id);
  const invited = row(page, "Invitaciones", "Luis@cliente.test");
  await expect(invited).toContainText("Pendiente");
  await expect(invited).toContainText("Cajero");
  await expect(invited).toContainText("Enviada el 29 de diciembre de 2026. Caduca el 5 de enero de 2027.");
  await expectAccessible(page);

  await invited.getByRole("button", { name: "Reenviar" }).click();
  await expect(invited.getByRole("status")).toHaveText("Enviamos otra vez la invitación a Luis@cliente.test. Caduca el 5 de enero de 2027. El enlace anterior ya no sirve.");
  await expect(invited.getByRole("status")).toBeFocused();
  await expect(listed(page, "Invitaciones")).toHaveCount(1);

  await invited.getByRole("button", { name: "Cancelar" }).click();
  const question = page.getByRole("dialog", { name: "Cancelar la invitación a Luis@cliente.test" });
  await expect(question).toContainText("El enlace que recibió dejará de servir.");
  await expectAccessible(page);
  await question.getByRole("button", { name: "Volver" }).click();
  await expect(invited.getByRole("button", { name: "Cancelar" })).toBeFocused();
  expect(api.changes).toHaveLength(2);
  await invited.getByRole("button", { name: "Cancelar" }).click();
  await question.getByRole("button", { name: "Cancelar la invitación" }).click();
  await expect(section(page, "Invitaciones").getByRole("status")).toHaveText("Cancelaste la invitación a Luis@cliente.test.");
  await expect(section(page, "Invitaciones").getByRole("status")).toBeFocused();
  await expect(page.getByRole("button", { name: "Reenviar" })).toHaveCount(0);
  expect(api.invitations).toEqual([]);
});

test("the notice that nobody can enter goes away once somebody is invited", async ({ page }) => {
  const api = await open(page, shopPath, { invitations: [invitation("shop", "luis@cliente.test")] });
  await expect(section(page, "Conecta tu aplicación")).toBeVisible();
  await expect(page.getByText("Todavía no puede entrar nadie")).toHaveCount(0);
  api.invitations[0]!.state = "Expired";
  await page.reload();
  await expect(page.getByText("Todavía no puede entrar nadie")).toBeVisible();
});

test("an address that is already invited can be sent its invitation again", async ({ page }) => {
  const [cashier, manager] = [role("Cajero"), role("Gerente")];
  const api = await open(page, peoplePath, { roles: [cashier, manager], invitations: [invitation("shop", "luis@cliente.test", { role: "Cajero" })] });
  await page.getByRole("button", { name: "Invitar a alguien" }).click();
  await expect(form(page).getByLabel("Correo")).toBeFocused();
  await form(page).getByLabel("Rol").selectOption("Gerente");
  await invite(page, "LUIS@cliente.test");
  const box = form(page).getByRole("alert");
  await expect(box).toContainText(`luis@cliente.test ${ALREADY}, con el rol «Cajero», que caduca el 2 de enero de 2027.`);
  await expect(box).toContainText("Para darle otro rol, cancélala y hazle una nueva.");
  await expectAccessible(page);
  await form(page).getByRole("button", { name: "Reenviar" }).click();
  await expect(form(page).getByRole("status")).toContainText("Enviamos otra vez la invitación a luis@cliente.test. Caduca el 5 de enero de 2027.");
  await expect(form(page).getByRole("alert")).toHaveCount(0);
  await expect(listed(page, "Invitaciones")).toHaveCount(1);
  expect(api.invitations.map((item) => item.role)).toEqual(["Cajero"]);

  // Whatever it said of an invitation goes with it.
  await invite(page, "luis@cliente.test");
  await expect(form(page).getByRole("alert")).toBeVisible();
  await row(page, "Invitaciones", "luis@cliente.test").getByRole("button", { name: "Cancelar" }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Cancelar la invitación" }).click();
  await expect(form(page).getByRole("alert")).toHaveCount(0);
  await form(page).getByRole("button", { name: "Enviar la invitación" }).click();
  await expect(form(page).getByRole("status")).toBeVisible();
  await row(page, "Invitaciones", "luis@cliente.test").getByRole("button", { name: "Cancelar" }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Cancelar la invitación" }).click();
  await expect(form(page).getByRole("status")).toHaveCount(0);

  // It was opened by its button, which has the focus again.
  await form(page).getByRole("button", { name: "Cerrar" }).click();
  await expect(form(page)).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Invitar a alguien" })).toBeFocused();
});

test("an invitation whose answer was lost is not blamed on anybody, and is sent once", async ({ page }) => {
  const api = await open(page, peoplePath);
  await loseAnswer(page, /\/invitations$/, "POST");
  await invite(page, "luis@cliente.test");
  await expect(form(page).getByRole("alert")).toContainText("No pudimos conectar");
  await expect(form(page).getByLabel("Correo")).toHaveValue("luis@cliente.test");
  await form(page).getByRole("button", { name: "Enviar la invitación" }).click();
  await expect(form(page).getByRole("status")).toHaveText("Enviamos la invitación a luis@cliente.test. Caduca el 5 de enero de 2027.");
  await expect(form(page).getByRole("alert")).toHaveCount(0);
  expect(api.invitations).toHaveLength(1);

  // The same with one that is sent again: its row had another identifier.
  await loseAnswer(page, /\/resend$/, "POST");
  const invited = row(page, "Invitaciones", "luis@cliente.test");
  await invited.getByRole("button", { name: "Reenviar" }).click();
  await expect(invited.getByRole("alert")).toContainText("No pudimos conectar");
  await invited.getByRole("button", { name: "Reenviar" }).click();
  await expect(invited.getByRole("status")).toContainText("Enviamos otra vez la invitación a luis@cliente.test.");
  await loseAnswer(page, /\/invitations\/[^/]+$/, "DELETE");
  await invited.getByRole("button", { name: "Cancelar" }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Cancelar la invitación" }).click();
  await expect(invited.getByRole("alert")).toContainText("No pudimos conectar");
  await invited.getByRole("button", { name: "Cancelar" }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Cancelar la invitación" }).click();
  await expect(section(page, "Invitaciones").getByRole("status")).toHaveText("Cancelaste la invitación a luis@cliente.test.");
});

test("each refusal of an invitation is explained where it can be corrected", async ({ page }) => {
  const api = await open(page, peoplePath, { people: [person("Eva Soto")] });
  await page.getByRole("button", { name: "Invitar a alguien" }).click();
  await invite(page, "EVA@cliente.test");
  await expect(wrong(page)).toHaveText("Esta persona ya está dentro: la verás en la lista.");
  for (const [code, status, text] of [
    ["VALIDATION_FAILED", 400, "AuthCenter no acepta este correo. Revisa que esté bien escrito."],
    ["EMAIL_DOMAIN_NOT_ALLOWED", 400, "La aplicación sólo admite correos de algunos dominios, y el de este no está entre ellos. Los cambias en «Correos que se admiten», en «Acceso»."],
    ["INVITATION_RECIPIENT_LIMIT", 409, "Esta dirección ya recibió hoy todas las invitaciones que puede recibir en un día. Vuelve a intentarlo mañana."]
  ] as const) {
    api.refusals.push([code, status]);
    await invite(page, "luis@cliente.test");
    await expect(wrong(page)).toHaveText(text);
    await expect(form(page).getByLabel("Correo")).toBeFocused();
  }
  for (const [code, status, text] of [
    ["INVITATION_LIMIT_REACHED", 409, "Tu empresa ya envió hoy todas las invitaciones que puede enviar en un día. Vuelve a intentarlo mañana."],
    ["RATE_LIMIT_EXCEEDED", 429, "Llegaste al límite de intentos. Vuelve a intentarlo más tarde."],
    ["INTERNAL_ERROR", 500, "AuthCenter no está disponible en este momento. Inténtalo de nuevo en unos minutos. Referencia: trace-7"]
  ] as const) {
    api.refusals.push([code, status]);
    await invite(page, "luis@cliente.test");
    await expect(form(page).getByRole("alert")).toHaveText(text);
    await expect(wrong(page)).toHaveCount(0);
    await expect(form(page).getByLabel("Correo")).toHaveValue("luis@cliente.test");
  }
  await expectAccessible(page);
  await expect(page.locator("main")).not.toContainText("English");

  // The page was not up to date: it is read again.
  api.application.isActive = false;
  await invite(page, "luis@cliente.test");
  await expect(page.getByRole("alert")).toContainText("La aplicación está desactivada.");
  await expect(form(page)).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Invitar a alguien" })).toHaveCount(0);
  expect(api.invitations).toEqual([]);
  // Once it is on again, the refusal is not true.
  await page.getByRole("button", { name: "Reactivar" }).click();
  await expect(page.getByText("Vuelve a funcionar")).toBeVisible();
  await expect(page.getByText("Reactívala antes")).toHaveCount(0);
});

test("invites to the team after confirming the identity", async ({ page }) => {
  const api = await open(page, "/equipo");
  await expect(heading(page, "Equipo")).toBeFocused();
  await expect(page.getByText("Quiénes ven Acme y quiénes la administran.")).toBeVisible();
  await expect(section(page, "Invitaciones")).toContainText("Ahora no hay ninguna.");
  await page.getByRole("button", { name: "Invitar a alguien" }).click();
  await expect(form(page).getByRole("radio", { name: /^Lector/ })).toBeChecked();
  await expectAccessible(page);
  await invite(page, "no-es-un-correo");
  await expect(wrong(page)).toHaveText("Esto no es un correo. Escríbelo como ana@acme.com.");
  await expect(page.getByRole("dialog")).toHaveCount(0);

  await form(page).getByRole("radio", { name: /^Administrador/ }).check();
  await invite(page, "eva@acme.test");
  const dialog = page.getByRole("dialog", { name: "Invitar a eva@acme.test" });
  await expect(dialog).toContainText("Si acepta, podrá cambiar el equipo y las aplicaciones de Acme, y cerrar la empresa.");
  await expectAccessible(page);
  await page.keyboard.press("Escape");
  await expect(dialog).toBeHidden();
  expect(api.changes).toEqual([]);
  await form(page).getByRole("button", { name: "Enviar la invitación" }).click();
  // A wrong password is told in the dialog.
  await routeOnce(page, "**/api/auth/reauth/password", (route) => json(route, refusal("INVALID_REAUTHENTICATION"), 401));
  await confirmIdentity(page, "Invitar a eva@acme.test", "Enviar la invitación");
  await expect(dialog.getByRole("alert")).toHaveText("La contraseña no es correcta.");
  await confirmIdentity(page, "Invitar a eva@acme.test", "Enviar la invitación");
  await expect(form(page).getByRole("status")).toHaveText("Enviamos la invitación a eva@acme.test. Caduca el 5 de enero de 2027.");
  await expect(form(page).getByRole("status")).toBeFocused();
  expect(api.purposes).toEqual(["organization.member.change"]);
  expect(api.changes).toEqual([{ method: "POST", path: `/api/organizations/${acmeId}/invitations`, body: { email: "eva@acme.test", role: "Administrator" }, proof: "single-use-proof" }]);
  await expect(row(page, "Invitaciones", "eva@acme.test")).toContainText("Administrador");
  // She is not in the team until she accepts.
  await expect(listed(page, "Personas del equipo")).toHaveCount(1);
  await expectAccessible(page);

  // Sending it again and canceling it ask for nothing.
  await row(page, "Invitaciones", "eva@acme.test").getByRole("button", { name: "Reenviar" }).click();
  await expect(row(page, "Invitaciones", "eva@acme.test").getByRole("status")).toContainText("Enviamos otra vez");
  expect(api.purposes).toHaveLength(1);
});

test("a refusal of an invitation to the team closes the question and is told in the form", async ({ page }) => {
  const api = await open(page, "/equipo", { maxMembers: 3, invitations: [invitation("team", "eva@acme.test"), invitation("team", "leo@acme.test"), invitation("team", "old@acme.test", { state: "Expired" })] });
  await page.getByRole("button", { name: "Invitar a alguien" }).click();
  await invite(page, "luis@acme.test");
  await confirmIdentity(page, "Invitar a luis@acme.test", "Enviar la invitación");
  const limit = "Tu equipo ya tiene 3 personas, contando las invitadas. Para invitar a alguien más, quita antes a alguien o cancela una invitación.";
  await expect(form(page).getByRole("alert")).toHaveText(limit);
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await expectAccessible(page);
  await row(page, "Invitaciones", "old@acme.test").getByRole("button", { name: "Reenviar" }).click();
  await expect(row(page, "Invitaciones", "old@acme.test").getByRole("alert")).toHaveText(limit);
  // Until there is room.
  await row(page, "Invitaciones", "leo@acme.test").getByRole("button", { name: "Cancelar" }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Cancelar la invitación" }).click();
  await expect(page.getByRole("alert")).toHaveCount(0);

  await invite(page, "ana@acme.test");
  await confirmIdentity(page, "Invitar a ana@acme.test", "Enviar la invitación");
  await expect(wrong(page)).toHaveText("Esta persona ya está en el equipo.");
  await expect(form(page).getByLabel("Correo")).toBeFocused();

  // The answer is lost: the question stays, to try again from it.
  api.maxMembers = 20;
  await loseAnswer(page, /\/invitations$/, "POST");
  await invite(page, "luis@acme.test");
  await confirmIdentity(page, "Invitar a luis@acme.test", "Enviar la invitación");
  await expect(page.getByRole("dialog").getByRole("alert")).toContainText("No pudimos conectar");
  await confirmIdentity(page, "Invitar a luis@acme.test", "Enviar la invitación");
  await expect(form(page).getByRole("status")).toContainText("Enviamos la invitación a luis@acme.test.");
  expect(api.invitations.filter((item) => item.email === "luis@acme.test")).toHaveLength(1);
});

test("the invitations say which ones wait, which expired and which were accepted", async ({ page }) => {
  const api = await open(page, peoplePath, {
    people: [person("Eva Soto")], invitations: [
      invitation("shop", "eva@cliente.test", { state: "Accepted", acceptedAt: "2026-12-27T18:00:00Z", sentAt: "2026-12-28T18:00:00Z" }),
      invitation("shop", "vieja@cliente.test", { state: "Expired", expiresAt: "2026-12-24T18:00:00Z", sentAt: "2026-12-17T18:00:00Z" }), invitation("shop", "luis@cliente.test")
    ]
  });
  await expect(listed(page, "Invitaciones")).toHaveText([/luis@cliente\.test.*Pendiente/, /vieja@cliente\.test.*Caducada/, /eva@cliente\.test.*Aceptada/]);
  const [pending, expired, accepted] = ["luis@cliente.test", "vieja@cliente.test", "eva@cliente.test"].map((email) => row(page, "Invitaciones", email)) as [Locator, Locator, Locator];
  await expect(expired).toContainText("Caducó el 24 de diciembre de 2026. Su enlace ya no sirve.");
  await expect(accepted).toContainText("Aceptada el 27 de diciembre de 2026.");
  await expect(accepted.getByRole("button")).toHaveCount(0);
  await expectAccessible(page);

  // Nobody can use an expired one: taking it out of the list asks nothing.
  await expired.getByRole("button", { name: "Borrar" }).click();
  await expect(section(page, "Invitaciones").getByRole("status")).toHaveText("Borraste la invitación a vieja@cliente.test.");
  // They accept while it is being canceled.
  Object.assign(api.invitations.find((item) => item.email === "luis@cliente.test")!, { state: "Accepted", acceptedAt: "2026-12-29T18:00:00Z" });
  api.people.push(person("Luis Paz"));
  await pending.getByRole("button", { name: "Cancelar" }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Cancelar la invitación" }).click();
  await expect(pending.getByRole("alert")).toHaveText("Esta persona ya está dentro: la verás en la lista.");
  await expect(pending).toContainText("Aceptada");
  await expect(row(page, "Personas de la aplicación", "luis@cliente.test")).toBeVisible();

  // Somebody else took it away.
  api.invitations = [invitation("shop", "leo@cliente.test")];
  await page.reload();
  await expect(row(page, "Invitaciones", "leo@cliente.test")).toBeVisible();
  api.invitations = [];
  await page.getByRole("button", { name: "Reenviar" }).click();
  await expect(page.getByRole("alert")).toHaveText("Esa invitación ya no vale: alguien la envió otra vez o la canceló, o la persona ya la aceptó.");
  await expect(section(page, "Invitaciones")).toContainText("Ahora no hay ninguna.");
});

test("what a colleague did to an invitation meanwhile is told, and nothing is said to be sent that was not", async ({ page }) => {
  const api = await open(page, peoplePath, { people: [person("Eva Soto")], invitations: [invitation("shop", "luis@cliente.test")] });
  const invited = row(page, "Invitaciones", "luis@cliente.test");
  await expect(invited).toContainText("Caduca el 2 de enero de 2027.");
  api.resendElsewhere("luis@cliente.test");
  await invited.getByRole("button", { name: "Reenviar" }).click();
  await expect(invited.getByRole("alert")).toHaveText("No se envió nada ahora: luis@cliente.test ya tiene una invitación pendiente, que caduca el 5 de enero de 2027. Puedes enviársela otra vez.");
  await expect(invited.getByRole("alert")).toBeFocused();
  await expect(page.getByText("Enviamos otra vez")).toHaveCount(0);
  await expectAccessible(page);
  await invited.getByRole("button", { name: "Reenviar" }).click();
  await expect(invited.getByRole("status")).toContainText("Enviamos otra vez la invitación");

  // It is not taken away from under the colleague who has just sent it.
  api.resendElsewhere("luis@cliente.test");
  await invited.getByRole("button", { name: "Cancelar" }).click();
  const cancel = page.getByRole("dialog").getByRole("button", { name: "Cancelar la invitación" });
  await cancel.click();
  await expect(invited.getByRole("alert")).toHaveText("No se canceló: alguien le envió otra vez la invitación a luis@cliente.test y sigue pendiente. Cancélala de nuevo si no quieres que entre.");
  expect(api.invitations).toHaveLength(1);
  await invited.getByRole("button", { name: "Cancelar" }).click();
  await cancel.click();
  await expect(section(page, "Invitaciones").getByRole("status")).toHaveText("Cancelaste la invitación a luis@cliente.test.");

  // Already canceled is as good as canceling it.
  api.invitations = [invitation("shop", "leo@cliente.test")];
  await page.reload();
  await page.getByRole("button", { name: "Cancelar" }).click();
  api.invitations = [];
  await cancel.click();
  await expect(section(page, "Invitaciones").getByRole("status")).toHaveText("Cancelaste la invitación a leo@cliente.test.");
});

test("an invitation of a colleague is not taken for the one that was lost", async ({ page }) => {
  const api = await open(page, peoplePath, { roles: [role("Cajero"), role("Gerente")] });
  // It never left.
  const reconnect = await routeUntilTold(page, /\/invitations$/, (route) => route.request().method() === "POST" ? route.abort("connectionreset") : route.fallback());
  await form(page).getByLabel("Rol").selectOption("Cajero");
  await invite(page, "luis@cliente.test");
  await expect(form(page).getByRole("alert")).toContainText("No pudimos conectar");
  reconnect();
  api.invitations = [invitation("shop", "luis@cliente.test", { role: "Gerente", sentAt: NOW })];
  await form(page).getByRole("button", { name: "Enviar la invitación" }).click();
  await expect(form(page).getByRole("alert")).toContainText(`luis@cliente.test ${ALREADY}, con el rol «Gerente»`);
  await expect(form(page).getByRole("status")).toHaveCount(0);
});

test("a role that was deleted while it was chosen has to be chosen again", async ({ page }) => {
  const api = await open(page, peoplePath, { roles: [role("Cajero"), role("Cliente", true)] });
  const choice = form(page).getByLabel("Rol");
  await expect(choice.locator("option")).toHaveText(["Cliente (el habitual)", "Cajero"]);
  await choice.selectOption("Cajero");
  api.roles = api.roles.filter((item) => item.isDefault);
  await invite(page, "luis@cliente.test");
  await expect(page.getByRole("alert")).toHaveText("No se hizo el cambio: ese rol ya no existe. Aquí ves los que quedan.");
  await expect(wrong(page)).toHaveText("El rol que elegiste ya no existe. Elige otro.");
  await expectAccessible(page);
  const sent = api.changes.length;
  await form(page).getByRole("button", { name: "Enviar la invitación" }).click();
  await expect(choice).toBeFocused();
  expect(api.changes).toHaveLength(sent);
  await choice.selectOption("Cliente (el habitual)");
  await form(page).getByRole("button", { name: "Enviar la invitación" }).click();
  await expect(form(page).getByRole("status")).toContainText("Enviamos la invitación a luis@cliente.test.");
  expect(api.changes.at(-1)!.body).toEqual({ email: "luis@cliente.test" });
});

test("many invitations are shown little by little", async ({ page }) => {
  await open(page, peoplePath, { people: [person("Eva Soto")], invitations: Array.from({ length: 45 }, (_, index) => invitation("shop", `p${index}@cliente.test`)) });
  await expect(section(page, "Invitaciones")).toContainText("45 pendientes");
  await expect(listed(page, "Invitaciones")).toHaveCount(20);
  await page.getByRole("button", { name: "Ver más invitaciones" }).click();
  await expect(listed(page, "Invitaciones")).toHaveCount(40);
  await page.getByRole("button", { name: "Ver más invitaciones" }).click();
  await expect(listed(page, "Invitaciones")).toHaveCount(45);
  await expect(page.getByRole("button", { name: "Ver más invitaciones" })).toHaveCount(0);
});

test("fifty people fit in a page, and more are looked for on the server", async ({ page }) => {
  const api = await open(page, peoplePath, { people: crowd(50), application: { name: "Tienda web", isActive: true, productionAt: "2026-12-21T18:00:00Z", entry: "Open" } });
  const people = listed(page, "Personas de la aplicación");
  await expect(people).toHaveCount(50);
  await expect(page.getByRole("navigation", { name: "Paginación" })).toHaveCount(0);
  await expect(section(page, "Personas").getByRole("status")).toHaveText("50 personas");

  api.people = crowd(120);
  await page.reload();
  await expect(people).toHaveCount(50);
  await expect(section(page, "Personas").getByRole("status")).toHaveText("120 personas");
  const pages = page.getByRole("navigation", { name: "Paginación" });
  await expect(pages).toContainText("1–50 de 120");
  // The server decides how many go in each page.
  await expect(pages.getByRole("combobox")).toHaveCount(0);
  await pages.getByRole("button", { name: "Siguiente" }).click();
  await expect(people.first()).toContainText("Persona 0051");
  await expect(page.getByRole("heading", { name: "Personas" })).toBeFocused();
  await pages.getByRole("button", { name: "Siguiente" }).click();
  await expect(people).toHaveCount(20);
  await expectAccessible(page);
  // The address keeps where they were.
  await expect(page).toHaveURL(/personas\?pagina=3$/);
  await page.reload();
  await expect(people.first()).toContainText("Persona 0101");
  await page.goBack();
  await expect(people.first()).toContainText("Persona 0051");
  await page.goForward();
  await expect(people.first()).toContainText("Persona 0101");

  // Looking for somebody goes back to the first page, and asks once for what was written.
  await page.getByLabel("Buscar por nombre o correo").fill("persona 0");
  await expect(section(page, "Personas").getByRole("status")).toHaveText("120 personas con «persona 0»");
  await expect(people.first()).toContainText("Persona 0001");
  await page.getByLabel("Buscar por nombre o correo").fill("");
  await expect(section(page, "Personas").getByRole("status")).toHaveText("120 personas");
  const asked = api.searches.length;
  await page.getByLabel("Buscar por nombre o correo").pressSequentially("persona 01", { delay: 20 });
  await expect(section(page, "Personas").getByRole("status")).toHaveText("21 personas con «persona 01»");
  await expect(people.first()).toContainText("Persona 0100");
  await expect(page.getByLabel("Buscar por nombre o correo")).toBeFocused();
  expect(new Set(api.searches.slice(asked))).toEqual(new Set(["persona 01"]));
  await expect(page).toHaveURL(/personas\?buscar=persona\+01$/);
  // The count is not that of the previous search.
  const release = await hold(page, /\/people\?/, "GET");
  await page.getByLabel("Buscar por nombre o correo").fill("P120@");
  await expect(section(page, "Personas").getByRole("status")).toHaveText("Buscando…");
  await release();
  await expect(people).toHaveCount(1);
  await expect(section(page, "Personas").getByRole("status")).toHaveText("1 persona con «P120@»");

  await page.getByLabel("Buscar por nombre o correo").fill("nadie & 100%");
  await expect(section(page, "Personas")).toContainText("No encontramos a nadie con «nadie & 100%».");
  await page.reload();
  await expect(page.getByLabel("Buscar por nombre o correo")).toHaveValue("nadie & 100%");
  await expect(section(page, "Personas")).toContainText("No encontramos a nadie con «nadie & 100%».");
  await expect(people).toHaveCount(0);
  await expectAccessible(page);
  await page.getByLabel("Buscar por nombre o correo").fill("");
  await expect(people).toHaveCount(50);
});

test("the last person of the last page leaves the one before it on screen", async ({ page }) => {
  await open(page, peoplePath, { people: crowd(51), application: { name: "Tienda web", isActive: true, productionAt: "2026-12-21T18:00:00Z", entry: "Open" } });
  await page.getByRole("button", { name: "Siguiente" }).click();
  await page.getByRole("button", { name: "Quitar a Persona 0051" }).click();
  // Until the list arrives, nobody can say that there is nobody.
  const release = await hold(page, /\/people\?/, "GET");
  await page.getByRole("dialog").getByRole("button", { name: "Quitar" }).click();
  await expect(section(page, "Personas").getByText("Persona 0051 ya no está en «Tienda web».")).toBeVisible();
  await expect(page.getByText("Ahora no hay nadie")).toHaveCount(0);
  await release();
  await expect(row(page, "Personas de la aplicación", "Persona 0050")).toBeVisible();
  await expect(section(page, "Personas").getByText("Persona 0051 ya no está en «Tienda web».")).toBeVisible();
});

test("the address of a page that does not exist shows the last one", async ({ page }) => {
  await open(page, `${peoplePath}?pagina=9`, { people: crowd(51) });
  await expect(listed(page, "Personas de la aplicación")).toHaveCount(1);
  await expect(page).toHaveURL(/pagina=2$/);
  for (const wrongPage of ["0", "-1", "dos", "99999999999"]) {
    await page.goto(`/empresas/${acmeId}${peoplePath}?pagina=${wrongPage}`);
    await expect(listed(page, "Personas de la aplicación")).toHaveCount(50);
  }
});

test("a search that fails keeps what was written, and can be tried again", async ({ page }) => {
  await open(page, peoplePath, { people: crowd(3) });
  await expect(listed(page, "Personas de la aplicación")).toHaveCount(3);
  let failing = true;
  await page.route((url) => url.pathname.endsWith("/people"), (route) => failing ? json(route, refusal("INTERNAL_ERROR"), 500) : route.fallback());
  await page.getByLabel("Buscar por nombre o correo").fill("persona 0002");
  await expect(section(page, "Personas")).toContainText("No pudimos cargar las personas", { timeout: 10_000 });
  await expect(page.getByLabel("Buscar por nombre o correo")).toHaveValue("persona 0002");
  await expect(page.locator("main")).not.toContainText("English");
  failing = false;
  await page.getByRole("button", { name: "Reintentar" }).click();
  await expect(listed(page, "Personas de la aplicación")).toHaveCount(1);
});

test("changes the roles of a person", async ({ page }) => {
  const [cashier, manager] = [role("Cajero"), role("Gerente")];
  const eva = person("Eva Soto", { roles: [cashier.id], lastEntryAt: null });
  const api = await open(page, peoplePath, { people: [eva, person("Leo Paz")], roles: [cashier, manager] });
  const card = row(page, "Personas de la aplicación", "eva@cliente.test");
  await expect(card).toContainText("Cajero");
  await expect(card).toContainText("Tiene acceso desde20 dic 2026");
  await expect(card).toContainText("Última entradaNinguna registrada");
  await expect(row(page, "Personas de la aplicación", "leo@cliente.test")).toContainText("Sin rol");
  await expect(row(page, "Personas de la aplicación", "leo@cliente.test")).toContainText("Última entrada27 dic 2026, 12:30");
  await card.getByRole("button", { name: "Cambiar roles de Eva Soto" }).click();
  const dialog = page.getByRole("dialog", { name: "Roles de Eva Soto" });
  await expect(dialog.getByRole("checkbox", { name: "Cajero" })).toBeChecked();
  await expect(dialog.getByRole("checkbox", { name: "Gerente" })).not.toBeChecked();
  await expect(dialog).toContainText("Si ahora tiene abierta Tienda web, puede seguir como estaba hasta que la aplicación vuelva a comprobarlo.");
  await expectAccessible(page);
  await dialog.getByRole("checkbox", { name: "Cajero" }).uncheck();
  await dialog.getByRole("checkbox", { name: "Gerente" }).check();
  api.refusals.push(["RATE_LIMIT_EXCEEDED", 429]);
  await dialog.getByRole("button", { name: "Guardar" }).click();
  await expect(dialog.getByRole("alert")).toHaveText("Llegaste al límite de intentos. Vuelve a intentarlo más tarde.");
  await expect(dialog.getByRole("checkbox", { name: "Gerente" })).toBeChecked();
  await dialog.getByRole("button", { name: "Guardar" }).click();
  await expect(dialog).toBeHidden();
  await expect(card.getByRole("status")).toHaveText("Los roles de Eva Soto ahora son: Gerente.");
  await expect(card.getByRole("status")).toBeFocused();
  expect(api.changes.at(-1)).toEqual({ method: "PUT", path: `/api/organizations/${acmeId}/applications/${shopId}/people/${eva.userId}/roles`, body: { roleIds: [manager.id], expectedRoleIds: [cashier.id] }, proof: undefined });
  await expect(row(page, "Roles", "Gerente")).toContainText("1 persona");
  await expect(row(page, "Roles", "Cajero")).toContainText("Nadie lo tiene");

  // The role was deleted meanwhile: the page is read again, and nothing changes.
  await card.getByRole("button", { name: "Cambiar roles de Eva Soto" }).click();
  await dialog.getByRole("checkbox", { name: "Cajero" }).check();
  api.roles = [manager];
  await dialog.getByRole("button", { name: "Guardar" }).click();
  await expect(page.getByRole("alert")).toHaveText("No se hizo el cambio: ese rol ya no existe. Aquí ves los que quedan.");
  await expect(page.getByRole("alert")).toBeFocused();
  await expect(listed(page, "Roles")).toHaveCount(1);
  await card.getByRole("button", { name: "Cambiar roles de Eva Soto" }).click();
  await dialog.getByRole("checkbox", { name: "Gerente" }).uncheck();
  await dialog.getByRole("button", { name: "Guardar" }).click();
  await expect(card.getByRole("status")).toHaveText("Eva Soto ya no tiene ningún rol.");
});

test("the roles that a colleague gave meanwhile are not taken away", async ({ page }) => {
  const [cashier, manager] = [role("Cajero"), role("Gerente")];
  const eva = person("Eva Soto", { roles: [cashier.id] });
  const api = await open(page, peoplePath, { people: [eva], roles: [cashier, manager] });
  const card = row(page, "Personas de la aplicación", "eva@cliente.test");
  await expect(card).toContainText("Cajero");
  // Before it is opened: a role that is new, too.
  const auditor = role("Auditora");
  api.roles.push(auditor);
  eva.roles = [cashier.id, auditor.id];
  const release = await hold(page, /\/people\/[^/]+$/, "GET");
  await card.getByRole("button", { name: "Cambiar roles de Eva Soto" }).click();
  const dialog = page.getByRole("dialog", { name: "Roles de Eva Soto" });
  await expect(dialog.getByRole("status")).toHaveText("Mirando qué roles tiene ahora…");
  await expect(dialog.getByRole("checkbox")).toHaveCount(0);
  await dialog.getByRole("button", { name: "Guardar" }).click({ force: true });
  expect(api.changes).toEqual([]);
  await release();
  await expect(dialog.getByRole("checkbox", { name: "Auditora" })).toBeChecked();

  // And while it is open.
  await dialog.getByRole("checkbox", { name: "Cajero" }).uncheck();
  eva.roles = [cashier.id, auditor.id, manager.id];
  await dialog.getByRole("button", { name: "Guardar" }).click();
  await expect(dialog.getByRole("alert")).toHaveText("No se guardó: alguien cambió sus roles mientras tanto. Ahora tiene: Cajero, Auditora, Gerente. Revísalos y vuelve a guardar.");
  await expect(dialog.getByRole("alert")).toBeFocused();
  for (const name of ["Cajero", "Auditora", "Gerente"]) await expect(dialog.getByRole("checkbox", { name })).toBeChecked();
  expect(eva.roles).toHaveLength(3);
  await expectAccessible(page);
  await dialog.getByRole("checkbox", { name: "Cajero" }).uncheck();
  // What went wrong now is the only reason that is told.
  await loseAnswer(page, /\/roles$/, "PUT");
  await dialog.getByRole("button", { name: "Guardar" }).click();
  await expect(dialog.getByRole("alert")).toHaveText([/No pudimos conectar/]);
  await dialog.getByRole("button", { name: "Guardar" }).click();
  await expect(card.getByRole("status")).toHaveText("Los roles de Eva Soto ahora son: Auditora, Gerente.");
  expect(new Set(eva.roles)).toEqual(new Set([auditor.id, manager.id]));

  // A reading that fails can be tried again; and she may have left.
  let limited = true;
  await page.route(/\/people\/[^/]+$/, (route) => limited && route.request().method() === "GET" ? json(route, refusal("RATE_LIMIT_EXCEEDED"), 429) : route.fallback());
  await card.getByRole("button", { name: "Cambiar roles de Eva Soto" }).click();
  await expect(dialog.getByRole("alert")).toHaveText("Llegaste al límite de intentos. Vuelve a intentarlo más tarde.");
  limited = false;
  await dialog.getByRole("button", { name: "Reintentar" }).click();
  await expect(dialog.getByRole("checkbox", { name: "Gerente" })).toBeChecked();
  await dialog.getByRole("button", { name: "Cancelar" }).click();
  api.people = [];
  await card.getByRole("button", { name: "Cambiar roles de Eva Soto" }).click();
  await expect(section(page, "Personas").getByRole("alert")).toHaveText("No se cambió nada: Eva Soto ya no está en «Tienda web».");
  await expect(card.getByRole("button")).toHaveCount(0);
});

test("the roles of a person open among many others whose address holds theirs", async ({ page }) => {
  const others = Array.from({ length: 51 }, (_, index) => person(`Persona ${index + 100}`, { email: `p${index}ana@cliente.test` }));
  const zoe = person("Zoe Mar", { email: "ana@cliente.test" });
  await open(page, `${peoplePath}?pagina=2`, { people: [...others, zoe], roles: [role("Cajero")], application: { name: "Tienda web", isActive: true, productionAt: "2026-12-21T18:00:00Z", entry: "Open" } });
  // Also with another address since the list was read.
  for (const email of ["ana@cliente.test", "zoe@cliente.test"]) {
    zoe.email = email;
    await page.getByRole("button", { name: "Cambiar roles de Zoe Mar" }).click();
    await expect(page.getByRole("dialog", { name: "Roles de Zoe Mar" }).getByRole("checkbox", { name: "Cajero" })).toBeVisible();
    await page.keyboard.press("Escape");
  }
  await expect(row(page, "Personas de la aplicación", "zoe@cliente.test")).toBeVisible();
});

test("takes a person out of the application", async ({ page }) => {
  const eva = person("Eva Soto");
  const api = await open(page, peoplePath, { people: [eva, person("Leo Paz"), person("Zoe Mar")] });
  const leave = (name: string) => page.getByRole("button", { name: `Quitar a ${name}` });
  await expect(page.getByRole("button", { name: /Cambiar roles/ })).toHaveCount(0);
  await leave("Eva Soto").click();
  const question = page.getByRole("dialog", { name: "Quitar a Eva Soto de Tienda web" });
  await expect(question).toContainText("No podrá volver a entrar si no le envías otra invitación. Si ahora la tiene abierta, puede seguir dentro hasta que la aplicación vuelva a comprobarlo. Su cuenta de AuthCenter y sus otras aplicaciones no cambian.");
  await expectAccessible(page);
  await question.getByRole("button", { name: "Cancelar" }).click();
  await expect(leave("Eva Soto")).toBeFocused();
  expect(api.changes).toEqual([]);

  api.refusals.push(["RATE_LIMIT_EXCEEDED", 429]);
  await leave("Eva Soto").click();
  await question.getByRole("button", { name: "Quitar" }).click();
  await expect(row(page, "Personas de la aplicación", "eva@cliente.test").getByRole("alert")).toHaveText("Llegaste al límite de intentos. Vuelve a intentarlo más tarde.");
  await loseAnswer(page, /\/people\/[^/]+$/, "DELETE");
  await leave("Eva Soto").click();
  await question.getByRole("button", { name: "Quitar" }).click();
  await expect(row(page, "Personas de la aplicación", "eva@cliente.test").getByRole("alert")).toContainText("No pudimos conectar");
  await leave("Eva Soto").click();
  await question.getByRole("button", { name: "Quitar" }).click();
  // Where she was, so that whoever takes several out does not lose their place.
  const said = section(page, "Personas").getByRole("status").filter({ hasText: "Eva Soto" });
  await expect(said).toHaveText("Eva Soto ya no está en «Tienda web».");
  await expect(said).toBeFocused();
  await expect(leave("Eva Soto")).toHaveCount(0);
  await expect(page.locator(".page-description")).toContainText("2 de 25 personas");
  await leave("Zoe Mar").click();
  await page.getByRole("dialog").getByRole("button", { name: "Quitar" }).click();
  await expect(section(page, "Personas").getByText("Zoe Mar ya no está en «Tienda web».")).toBeFocused();
  await expect(said).toHaveCount(0);
  expect(api.people.map((item) => item.fullName)).toEqual(["Leo Paz"]);
  await leave("Leo Paz").click();
  await page.getByRole("dialog").getByRole("button", { name: "Quitar" }).click();
  await expect(section(page, "Personas").getByText("Leo Paz ya no está en «Tienda web».")).toBeFocused();
  await expect(section(page, "Personas")).toContainText("Ahora no hay nadie");
  await expect(form(page)).toHaveCount(0);
  await expectAccessible(page);
});

test("creates and deletes a role, except one that is in use", async ({ page }) => {
  const [cashier, everybody] = [role("Cajero"), role("Cliente", true)];
  const api = await open(page, peoplePath, { people: [person("Eva Soto", { roles: [cashier.id] })], roles: [cashier, everybody] });
  const roles = section(page, "Roles");
  await expect(roles).toContainText("Tu aplicación recibe este nombre tal cual, en el dato «role». No se puede cambiar después");
  await expect(row(page, "Roles", "Cliente")).toContainText("Lo recibe quien entra si no le diste otro.");
  const name = roles.getByLabel("Nombre del rol nuevo");
  const create = roles.getByRole("button", { name: "Crear rol" });
  await create.click();
  await expect(wrong(roles)).toHaveText("Usa de 1 a 50 letras, números, espacios, guiones o guiones bajos, sin dos espacios seguidos.");
  await expect(name).toBeFocused();
  await name.fill("cajero");
  await create.click();
  await expect(wrong(roles)).toHaveText("La aplicación ya tiene un rol con ese nombre: está en la lista.");
  await expectAccessible(page);
  await name.fill(" Jefa de caja ");
  await create.dblclick();
  await expect(row(page, "Roles", "Jefa de caja").getByRole("status")).toHaveText("Creaste el rol Jefa de caja.");
  await expect(row(page, "Roles", "Jefa de caja").getByRole("status")).toBeFocused();
  await expect(name).toHaveValue("");
  expect(api.changes.map(({ body }) => body)).toEqual([{ name: "cajero" }, { name: "Jefa de caja" }]);
  api.refusals.push(["ROLE_LIMIT_REACHED", 409]);
  await name.fill("Otro");
  await create.click();
  await expect(roles.getByRole("alert")).toHaveText("La aplicación ya tiene el máximo de roles. Borra antes uno que nadie use.");

  for (const inUse of ["Cajero", "Cliente"]) {
    await roles.getByRole("button", { name: `Borrar ${inUse}` }).click();
    await page.getByRole("dialog", { name: `Borrar el rol ${inUse}` }).getByRole("button", { name: "Borrar" }).click();
    await expect(row(page, "Roles", inUse).getByRole("alert")).toHaveText("No se borró: alguien lo tiene, es el habitual o lo da una invitación pendiente. Antes, quítaselo a esas personas, elige otro habitual en «Acceso» y cancela esas invitaciones.");
  }
  await expectAccessible(page);
  await roles.getByRole("button", { name: "Borrar Jefa de caja" }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Borrar" }).click();
  await expect(roles.getByRole("status")).toHaveText("Borraste el rol Jefa de caja.");
  await expect(roles.getByRole("status")).toBeFocused();
  expect(api.roles).toHaveLength(2);
});

test("says how many fit while the application is in testing", async ({ page }) => {
  const api = await open(page, peoplePath, { people: crowd(23), invitations: [invitation("shop", "luis@cliente.test"), invitation("shop", "vieja@cliente.test", { state: "Expired" })] });
  await expect(listed(page, "Personas de la aplicación")).toHaveCount(23);
  await expect(page.locator("main")).not.toContainText("caben 25");
  await page.getByRole("button", { name: "Invitar a alguien" }).click();
  await invite(page, "eva@cliente.test");
  await expect(page.getByText("En pruebas caben 25 personas: hay 23 dentro y 2 invitaciones pendientes. Quien llegue cuando esté llena no podrá entrar.")).toBeVisible();
  await expectAccessible(page);
  api.people = crowd(25);
  await page.reload();
  await expect(page.getByText("Ya entraron 25 de 25 personas: nadie más puede entrar mientras esté en pruebas. Quien invites tendrá que esperar a que haya sitio.")).toBeVisible();
  await page.getByRole("button", { name: "Ver las invitaciones" }).click();
  await expect(page.getByRole("heading", { name: "Invitaciones" })).toBeFocused();
  await expect(page.getByRole("heading", { name: "Invitaciones" })).toBeInViewport();
  // It is still possible to invite.
  await expect(page.getByRole("button", { name: "Invitar a alguien" })).toBeVisible();
  // Whoever cannot is only told that it is full.
  api.role = "Reader";
  await page.reload();
  await expect(page.getByText("Ya entraron 25 de 25 personas: nadie más puede entrar mientras esté en pruebas. En producción no hay límite.")).toBeVisible();
});

test("a reader sees everything and changes nothing", async ({ page }) => {
  const cashier = role("Cajero");
  const api = await open(page, peoplePath, { role: "Reader", people: [person("Eva Soto", { roles: [cashier.id] })], roles: [cashier], invitations: [invitation("shop", "luis@cliente.test"), invitation("team", "leo@acme.test")] });
  for (const path of [peoplePath, "/equipo"]) {
    await page.goto(`/empresas/${acmeId}${path}`);
    await expect(row(page, "Invitaciones", /@/)).toHaveCount(1);
    await expect(page.locator("main").getByRole("button")).toHaveCount(0);
    await expect(page.locator("main").locator("form, select")).toHaveCount(0);
    await expectAccessible(page);
  }
  await page.goto(`/empresas/${acmeId}${peoplePath}`);
  await expect(row(page, "Personas de la aplicación", "Eva Soto")).toContainText("Cajero");
  await expect(row(page, "Roles", "Cajero")).toContainText("1 persona");
  api.people = [];
  api.invitations = [];
  api.roles = [];
  await page.reload();
  await expect(section(page, "Personas")).toContainText("Ahora no hay nadie");
  await expect(section(page, "Invitaciones")).toContainText("Ahora no hay ninguna.");
  await expect(section(page, "Roles")).toContainText("La aplicación todavía no tiene roles.");
  await expect(page.locator("main")).not.toContainText(/[Ii]nvita a|Crea /);
  await expectAccessible(page);
});

test("a suspended organization shows everything and changes nothing", async ({ page }) => {
  const api = await open(page, peoplePath, { people: [person("Eva Soto")], invitations: [invitation("shop", "luis@cliente.test")], roles: [role("Cajero")] });
  // Suspended while the page was open.
  await page.getByRole("button", { name: "Quitar a Eva Soto" }).click();
  api.status = "Suspended";
  await page.getByRole("dialog").getByRole("button", { name: "Quitar" }).click();
  await expect(page.getByRole("alert")).toHaveText("No se hizo el cambio: la empresa está suspendida.");
  await expect(page.getByText("Impago")).toBeVisible();
  await expect(row(page, "Personas de la aplicación", "Eva Soto")).toBeVisible();
  await expect(row(page, "Invitaciones", "luis@cliente.test")).toBeVisible();
  await expect(page.locator("main").getByRole("button")).toHaveCount(0);
  await expectAccessible(page);
});

test("whoever stops administering, or is taken out of the organization, is told", async ({ page }) => {
  const api = await open(page, peoplePath, { people: [person("Eva Soto")], roles: [role("Cajero")] });
  await page.getByRole("button", { name: "Cambiar roles de Eva Soto" }).click();
  api.role = "Reader";
  await page.getByRole("dialog").getByRole("button", { name: "Guardar" }).click();
  await expect(page.getByRole("alert")).toContainText("Ya no administras esta empresa");
  await expect(page.locator("main").getByRole("button")).toHaveCount(0);
  api.role = "Administrator";
  await page.reload();
  await page.getByRole("button", { name: "Invitar a alguien" }).click();
  api.member = false;
  await invite(page, "luis@cliente.test");
  await expect(page.getByRole("heading", { name: "No encontramos esta empresa" })).toBeVisible();
  await expect(page.getByText("Eva Soto")).toHaveCount(0);
});

test("an application that is off keeps its people, and nobody is invited to it", async ({ page }) => {
  const api = await open(page, peoplePath, { people: [person("Eva Soto")], invitations: [invitation("shop", "luis@cliente.test")], application: { name: "Tienda web", isActive: false, productionAt: null, entry: "InviteOnly" } });
  await expect(page.getByText("Esta aplicación está desactivada.")).toBeVisible();
  await expect(page.getByRole("button", { name: "Invitar a alguien" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Reenviar" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Cancelar" })).toBeVisible();
  await page.getByRole("button", { name: "Quitar a Eva Soto" }).click();
  await page.getByRole("dialog").getByRole("button", { name: "Quitar" }).click();
  await expect(section(page, "Personas").getByText("Eva Soto ya no está en «Tienda web».")).toBeVisible();
  expect(api.people).toEqual([]);
});

test("the longest and the strangest names fit, and are only text", async ({ page }) => {
  const long = "Papelería y regalos del centro histórico ".repeat(3).slice(0, 100);
  const address = `${"a".repeat(247)}@acme.com`;
  const roles = Array.from({ length: 20 }, (_, index) => role(`${"Encargado".repeat(5)}${index + 10}`));
  const arabic = "\u202eشركة التجارة <b>الحديثة</b>";
  const api = await open(page, peoplePath, {
    organizationName: long, application: { name: long.trim(), isActive: true, productionAt: null, entry: "Open" }, roles,
    people: [person("N".repeat(120), { email: address, roles: roles.map(({ id }) => id) }), person(arabic, { email: "arab@cliente.test" })],
    invitations: [invitation("shop", `b${address.slice(1)}`, { role: roles[0]!.name }), invitation("team", `b${address.slice(1)}`)]
  });
  await expect(listed(page, "Personas de la aplicación")).toHaveCount(2);
  expect(address).toHaveLength(256);
  await expect(page.locator("main b")).toHaveCount(0);
  await expectAccessible(page);
  await page.getByRole("button", { name: "Invitar a alguien" }).click();
  await invite(page, `c${address.slice(1)}`);
  await expect(form(page).getByRole("status")).toContainText("Caduca el 5 de enero de 2027.");
  await expectAccessible(page);
  await invite(page, `${address}m`);
  await expect(wrong(page)).toHaveText("Es demasiado largo: caben 256 caracteres.");
  await page.getByRole("button", { name: /^Cambiar roles de N/ }).click();
  await expect(page.getByRole("dialog").getByRole("checkbox")).toHaveCount(20);
  await expectAccessible(page);
  await page.keyboard.press("Escape");
  // The rest of the sentence keeps its order.
  await page.getByRole("button", { name: /^Quitar a .*شركة/ }).click();
  const detail = await page.getByRole("dialog").textContent();
  expect(detail).toContain("\u2068شركة التجارة <b>الحديثة</b>\u2069 de");
  expect(detail).not.toContain("\u202e");
  await expectAccessible(page);
  await page.keyboard.press("Escape");
  await page.goto(`/empresas/${acmeId}/equipo`);
  await expect(listed(page, "Invitaciones")).toHaveCount(1);
  await expectAccessible(page);
  expect(api.changes).toHaveLength(1);
});
