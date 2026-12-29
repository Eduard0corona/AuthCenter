import { randomBytes } from "node:crypto";
import { expect, test } from "@playwright/test";
import {
  adminToken, baseURL, createApplication, createExternalApplication, expectPortal, registerUser, required, signInWithPassword
} from "./support.mjs";

// The dates that SQL Server keeps in UTC, in a browser six hours behind it: whoever looks at the
// console, the portal or the panel reads the hour of their own clock. A browser in UTC, as those of
// the other tests, would show the right hour even for a date that does not say its zone.

const timeZone = "America/Mexico_City";
test.use({ timezoneId: timeZone });

const admin = { email: process.env.HOSTED_UI_ADMIN_EMAIL, password: process.env.HOSTED_UI_ADMIN_PASSWORD };
let token;

test.beforeAll(async ({ playwright }) => {
  const request = await playwright.request.newContext({ baseURL });
  token = await adminToken(request);
  await request.dispose();
});

/** Any of the minutes between both instants, as the pages write them in Mexico City. */
function between(from, to, locale) {
  const format = new Intl.DateTimeFormat(locale, { dateStyle: "medium", timeStyle: "short", timeZone });
  const texts = new Set();
  for (let time = from; time < to + 60_000; time += 60_000) texts.add(format.format(Math.min(time, to)));
  // Node and the browser may not write the same kind of space.
  return new RegExp([...texts].map(text => text.replace(/[.*+?^${}()|[\]\\]/g, "\\$&").replace(/\s/g, "\\s")).join("|"));
}

/** A review of the access to a new application, due at 10:00 UTC in some days: at 4:00 in Mexico City. */
async function createReview(request, owner) {
  const application = await createApplication(request, token);
  const person = await registerUser(request, application.code, { fullName: owner });
  const users = await required(request, "GET", `/api/users?search=${encodeURIComponent(person.email)}`, { token });
  const { version } = await required(request, "GET", `/api/governance/applications/${application.id}`, { token });
  await required(request, "PUT", `/api/governance/applications/${application.id}`, {
    token, data: { accessRequestsEnabled: false, ownerUserIds: [users.items[0].id], version }
  });
  const dueAt = new Date(Date.now() + 5 * 86_400_000);
  dueAt.setUTCHours(10, 0, 0, 0);
  const name = `Revisión ${randomBytes(4).toString("hex")}`;
  await required(request, "POST", "/api/governance/access-reviews", {
    token, data: { name, applicationSystemId: application.id, dueAt: dueAt.toISOString(), revokeUnreviewed: false }
  });
  return { application, person, name, dueAt };
}

test("the console shows the local hour of a review, and marks it overdue when it is", async ({ page, request }) => {
  const { application, name, dueAt } = await createReview(request, "Olga Consola");
  const path = `/admin-v2/access-reviews?application=${application.id}`;
  await signInWithPassword(page, admin, `/login?application=AUTHCENTER&return_url=${encodeURIComponent(path)}`);
  const row = page.getByRole("row", { name: new RegExp(name) });
  await expect(row).toContainText(/ 4:00\s*a\.\s*m\./);
  await expect(row).not.toContainText("Vencida");

  // Within the six hours in which a date taken for local would still be to come.
  await page.clock.setFixedTime(dueAt.getTime() + 60 * 60_000);
  await page.reload();
  await expect(row).toContainText("Vencida");
});

test("the console shows the local hour of a sign-in in the System Log", async ({ page, request }) => {
  const application = await createApplication(request, token);
  const from = Date.now();
  const { email } = await registerUser(request, application.code);
  const users = await required(request, "GET", `/api/users?search=${encodeURIComponent(email)}`, { token });
  const to = Date.now();
  const path = `/admin-v2/system-log?user=${users.items[0].id}`;
  await signInWithPassword(page, admin, `/login?application=AUTHCENTER&return_url=${encodeURIComponent(path)}`);
  await expect(page.getByRole("table").getByRole("row").nth(1)).toContainText(between(from, to, "es-MX"));
});

test("the console leaves the UTC window of a policy rule as it was when it is saved again", async ({ page, request }) => {
  const application = await createApplication(request, token);
  const draft = await required(request, "POST", `/api/access-policies/applications/${application.id}/drafts`, { token });
  await required(request, "POST", "/api/access-policies", {
    token, data: { applicationSystemId: application.id, policyVersionId: draft.id, name: "Ventana", priority: 10, activeFromUtc: "2030-01-10T10:00:00Z", activeUntilUtc: "2030-02-10T10:00:00Z" }
  });
  const rules = `/api/access-policies/applications/${application.id}?policyVersionId=${draft.id}`;
  const path = `/admin-v2/access-policies/${application.id}?version=${draft.id}`;
  await signInWithPassword(page, admin, `/login?application=AUTHCENTER&return_url=${encodeURIComponent(path)}`);
  await page.getByRole("row", { name: /Ventana/ }).getByRole("button", { name: /Editar/ }).click();
  await expect(page.getByLabel("Activa desde UTC")).toHaveValue("2030-01-10T10:00");
  await page.getByRole("button", { name: "Guardar regla" }).click();
  await expect(page.getByText("La regla del draft quedó guardada.")).toBeVisible();
  expect((await required(request, "GET", rules, { token })).find(rule => rule.name === "Ventana"))
    .toMatchObject({ activeFromUtc: "2030-01-10T10:00:00Z", activeUntilUtc: "2030-02-10T10:00:00Z" });
});

test("the portal shows the local hour of the session and of a review", async ({ page, request }) => {
  const { application, person, name } = await createReview(request, "Olga Portal");
  const from = Date.now();
  await signInWithPassword(page, person, `/login?application=${application.code}&return_url=/portal`);
  await expectPortal(page, person.fullName);
  const to = Date.now();
  const menu = page.getByRole("navigation", { name: "Mi cuenta" });
  await menu.getByRole("link", { name: "Aprobaciones", exact: true }).click();
  await expect(page.locator("#reviews-list .item", { hasText: name })).toContainText(/vence .*, 4:00 ·/);
  await expect(page.locator("#sessions-list .item").first()).toContainText(between(from, to, "es-ES"));
});

test("the organizations panel shows the local hour at which the organization was created", async ({ browser, playwright }) => {
  const from = Date.now();
  const { panel } = await createExternalApplication(playwright, token);
  const to = Date.now();
  const context = await browser.newContext({ baseURL, timezoneId: timeZone, storageState: panel.storageState });
  try {
    const page = await context.newPage();
    await page.goto(`/empresas/${panel.organizationId}`);
    const created = page.getByRole("region", { name: "Datos de la empresa" }).locator("div").filter({ has: page.getByText("Creada", { exact: true }) });
    await expect(created).toContainText(between(from, to, "es-MX"));
  } finally { await context.close(); }
});
