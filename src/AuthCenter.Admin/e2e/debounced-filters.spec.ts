import { expect, test, type Page } from "@playwright/test";
import { json, mockShell, paged } from "./support";

const acmeId = "c1c1c1c1-c1c1-4c1c-8c1c-c1c1c1c1c1c1";
const reviewId = "e1e1e1e1-e1e1-4e1e-8e1e-e1e1e1e1e1e1";

/** The pages that keep their search in the address. */
const searches = [
  { path: "/users", field: "Buscar" },
  { path: "/groups", field: "Buscar" },
  { path: "/organizations", field: "Buscar" },
  { path: "/api-resources", field: "Buscar" },
  { path: "/saml-apps", field: "Buscar" },
  { path: "/sod-rules", field: "Buscar" },
  { path: "/access-requests", field: "Buscar" },
  { path: "/event-hooks", field: "Buscar" },
  { path: "/event-hooks/deliveries", field: "ID del evento" },
  { path: "/system-log", field: "Trace ID" }
];

const organizations = [
  { id: acmeId, name: "Acme", status: "Active", hasAdministrator: true, memberCount: 1, applicationCount: 0, createdAt: "2026-12-20T10:00:00Z" },
  { id: "b1b1b1b1-b1b1-4b1b-8b1b-b1b1b1b1b1b1", name: "Birch", status: "Active", hasAdministrator: true, memberCount: 1, applicationCount: 0, createdAt: "2026-12-20T10:00:00Z" }
];

async function mockConsole(page: Page) {
  await page.route((url) => url.pathname.startsWith("/api/"), (route) => json(route, paged([])));
  await mockShell(page);
  await page.route((url) => url.pathname === "/api/organization-administration", (route) => {
    const search = (new URL(route.request().url()).searchParams.get("search") ?? "").toLowerCase();
    return json(route, paged(organizations.filter((item) => item.name.toLowerCase().includes(search))));
  });
  await page.route(`**/api/organization-administration/${acmeId}`, (route) => json(route, { ...organizations[0], statusReason: null, statusChangedAt: null, acceptedTermsVersion: "2026-12", members: [], domains: [], applications: [] }));
  await page.route(`**/api/governance/access-reviews/${reviewId}`, (route) => json(route, {
    id: reviewId, name: "Revisión anual", applicationSystemId: "app", applicationCode: "TIENDITAPP", applicationName: "Tiendit", status: "Active", createdAt: "2026-12-20T10:00:00Z", dueAt: "2027-01-20T10:00:00Z", completedAt: null,
    revokeUnreviewed: false, recurrenceMonths: null, previousCampaignId: null, totalItems: 0, pendingItems: 0, keptItems: 0, revokedItems: 0, remediationItems: 0, reviewers: [], version: 1
  }));
}

/** Holds the code of a page, as a slow network would, until the returned function lets it arrive. */
async function holdModule(page: Page, name: string): Promise<() => void> {
  let release = () => {};
  const released = new Promise<void>((resolve) => { release = resolve; });
  await page.route((url) => url.pathname.endsWith(`/${name}.tsx`), async (route) => {
    await released;
    await route.continue();
  });
  return release;
}

/** Stops the clock of the page: what is typed from here on is committed only by `clock.runFor`. */
async function stopClock(page: Page) {
  await page.clock.pauseAt(await page.evaluate(() => Date.now()) + 5_000);
}

/**
 * Types in a field as soon as the browser has the next address, before the page shows it: the moment
 * between the two is too short to hit from outside. The page says in `typedIn` what the address was.
 */
async function typeOnNextAddress(page: Page, label: string, text: string) {
  await page.getByLabel(label, { exact: true }).evaluate((element, typed) => {
    const input = element as HTMLInputElement;
    const replaceState = history.replaceState;
    history.replaceState = function (...args) {
      history.replaceState = replaceState;
      replaceState.apply(history, args);
      queueMicrotask(() => {
        document.documentElement.dataset.typedIn = location.search;
        // As a person does: React listens to the setter of the element, not to the one of the prototype.
        Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, "value")?.set?.call(input, typed);
        input.dispatchEvent(new Event("input", { bubbles: true }));
      });
    };
  }, text);
}

const pathOf = (page: Page) => new URL(page.url()).pathname.replace("/admin-v2", "") + new URL(page.url()).search;

test.describe("a filter with a search still to commit", () => {
  test.beforeEach(async ({ page }) => {
    await page.clock.install();
    await mockConsole(page);
  });

  test("lets the person open a result at once, and go back to the list as it was", async ({ page }) => {
    const release = await holdModule(page, "OrganizationDetailPage");
    await page.goto("/admin-v2/organizations?status=Active");
    const rows = page.getByRole("table", { name: "Empresas" }).getByRole("row");
    await expect(rows).toHaveCount(3);

    await stopClock(page);
    await page.getByLabel("Buscar").fill("acme");
    await page.getByRole("link", { name: "Abrir Acme" }).click();
    await expect.poll(() => pathOf(page)).toBe(`/organizations/${acmeId}`);
    await page.clock.runFor(1_500);
    await expect(page.getByRole("heading", { level: 1, name: "Empresas" }), "the list stays while the detail loads").toBeVisible();
    expect(pathOf(page)).toBe(`/organizations/${acmeId}`);
    release();
    await page.clock.resume();
    await expect(page.getByRole("heading", { level: 1, name: "Acme" })).toBeVisible();
    expect(pathOf(page)).toBe(`/organizations/${acmeId}`);

    await page.goBack();
    await expect(rows).toHaveCount(3);
    expect(pathOf(page)).toBe("/organizations?status=Active");
    await expect(page.getByLabel("Buscar")).toHaveValue("");
  });

  test("applies the search when the person comes back before the other page arrives", async ({ page }) => {
    await holdModule(page, "OrganizationDetailPage");
    await page.goto("/admin-v2/organizations");
    const rows = page.getByRole("table", { name: "Empresas" }).getByRole("row");
    await expect(rows).toHaveCount(3);

    await stopClock(page);
    await page.getByLabel("Buscar").fill("acme");
    await page.getByRole("link", { name: "Abrir Acme" }).click();
    await expect.poll(() => pathOf(page)).toBe(`/organizations/${acmeId}`);
    await page.clock.runFor(1_500);
    await page.goBack();
    await page.clock.resume();
    await expect(rows).toHaveCount(2);
    await expect(page.getByLabel("Buscar")).toHaveValue("acme");
    expect(pathOf(page)).toBe("/organizations?search=acme");
  });

  for (const { path, field } of [...searches, { path: `/access-reviews/${reviewId}`, field: "Buscar" }]) {
    test(`does not bring the person back to ${path}`, async ({ page }) => {
      const release = await holdModule(page, "ProfileSchemaPage");
      await page.goto(`/admin-v2${path}`);
      await expect(page.getByLabel(field, { exact: true })).toBeVisible();

      await stopClock(page);
      await page.getByLabel(field, { exact: true }).fill("algo");
      // The navigation menu, closed on a phone.
      await page.locator('a[href="/admin-v2/profile-schema"]').first().dispatchEvent("click");
      await expect.poll(() => pathOf(page)).toBe("/profile-schema");
      await page.clock.runFor(1_500);
      expect(pathOf(page)).toBe("/profile-schema");
      release();
      await page.clock.resume();
      await expect(page.getByLabel(field, { exact: true })).toBeHidden();
      expect(pathOf(page)).toBe("/profile-schema");
    });
  }

  for (const { path, field } of searches) {
    test(`keeps what is typed while a search reaches the address of ${path}`, async ({ page }) => {
      await page.goto(`/admin-v2${path}`);
      const input = page.getByLabel(field, { exact: true });
      await expect(input).toBeVisible();

      await stopClock(page);
      await typeOnNextAddress(page, field, "birch");
      await input.fill("acme");
      await page.clock.runFor(400);
      await expect(page.locator("html")).toHaveAttribute("data-typed-in", /=acme$/i);
      await expect(input).toHaveValue("birch");
      await page.clock.runFor(400);
      await expect.poll(() => pathOf(page)).toMatch(/=birch$/i);
      await expect(input).toHaveValue("birch");
    });
  }

  test("keeps the space typed before a pause", async ({ page }) => {
    await page.goto("/admin-v2/organizations");
    const input = page.getByLabel("Buscar");
    await expect(input).toBeVisible();

    await stopClock(page);
    await input.pressSequentially("acme ");
    await page.clock.runFor(400);
    await expect.poll(() => pathOf(page)).toBe("/organizations?search=acme");
    await page.clock.runFor(400);
    await input.pressSequentially("corp");
    await expect(input).toHaveValue("acme corp");
    await page.clock.runFor(400);
    await expect.poll(() => pathOf(page)).toBe("/organizations?search=acme+corp");
  });

  test("writes a search as it was applied when the person left the field before", async ({ page }) => {
    await page.goto("/admin-v2/system-log");
    const input = page.getByLabel("Acción", { exact: true });
    await expect(input).toBeVisible();

    await stopClock(page);
    await input.fill("login_failed ");
    await input.press("Tab");
    await page.clock.runFor(400);
    await expect.poll(() => pathOf(page)).toBe("/system-log?action=LOGIN_FAILED");
    await expect(input).toHaveValue("LOGIN_FAILED");
  });

  test("writes a search as it was applied when the person leaves the field, and follows the history", async ({ page }) => {
    await page.goto("/admin-v2/system-log");
    const input = page.getByLabel("Acción", { exact: true });
    await input.fill("login_failed ");
    await expect.poll(() => pathOf(page)).toBe("/system-log?action=LOGIN_FAILED");
    await input.blur();
    await expect(input).toHaveValue("LOGIN_FAILED");

    // The same search again, now from outside.
    await page.getByRole("button", { name: "Quitar filtros" }).click();
    await expect(input).toHaveValue("");
    await page.goBack();
    await expect(input).toHaveValue("LOGIN_FAILED");
  });

  test("replaces the address once per search, also in an address the console did not write", async ({ page }) => {
    await page.goto("/admin-v2/organizations/?status=Active#x");
    await expect(page.getByRole("table", { name: "Empresas" }).getByRole("row")).toHaveCount(3);
    const entries = await page.evaluate(() => history.length);
    await page.getByLabel("Buscar").fill("ácme & co's");
    await expect.poll(() => new URL(page.url()).searchParams.get("search")).toBe("ácme & co's");
    await page.getByLabel("Buscar").fill("birch");
    await expect.poll(() => new URL(page.url()).searchParams.get("search")).toBe("birch");
    await expect(page.getByRole("table", { name: "Empresas" }).getByRole("row")).toHaveCount(2);
    expect(await page.evaluate(() => history.length)).toBe(entries);
  });
});

test("the groups change page and keep it", async ({ page }) => {
  await mockConsole(page);
  await page.route((url) => url.pathname === "/api/groups", (route) => {
    const number = Number(new URL(route.request().url()).searchParams.get("page"));
    return json(route, { items: [{ id: `group-${number}`, name: `Grupo ${number}`, description: null, isActive: true, isRuleManaged: false, memberCount: 0, applications: [], roles: [] }], totalCount: 40, page: number, pageSize: 20, totalPages: 2 });
  });
  await page.goto("/admin-v2/groups?page=2");
  await expect(page.getByText("Grupo 2")).toBeVisible();
  await page.waitForTimeout(600);
  await expect(page.getByText("Grupo 2")).toBeVisible();
  await page.getByLabel("Buscar").fill("ventas");
  await expect(page).toHaveURL(/search=ventas/);
  await expect(page.getByText("Grupo 1")).toBeVisible();
});
