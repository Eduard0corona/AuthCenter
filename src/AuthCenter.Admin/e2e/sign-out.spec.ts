import AxeBuilder from "@axe-core/playwright";
import { expect, test, type Page, type Route } from "@playwright/test";
import { json, mockShell } from "./support";

// Both frontends sign out through the same provider (src/auth/session.tsx).
const frontends = [
  { name: "the console", open: openConsole, home: "http://127.0.0.1:5174/admin-v2/", signedOut: "http://127.0.0.1:5174/login" },
  {
    // Not its first page: an expired session comes back to the page it was on, and a sign-out to the first one.
    name: "the panel", open: openPanel, home: "http://127.0.0.1:5175/empresas/?elegir=1",
    signedOut: "http://127.0.0.1:5175/login?application=AUTHCENTER_ORGANIZATIONS&return_url=%2Fempresas%2F"
  }
];

async function openConsole(page: Page) {
  await page.route((url) => url.pathname.startsWith("/api/"), (route) => json(route, {
    generatedAt: "2026-12-29T12:00:00Z", activeUsers: 3, inactiveUsers: 0, activeApplications: 1, activeGroups: 0, pendingAccessRequests: 0, activeAccessReviews: 0,
    overdueAccessReviews: 0, pendingAccessReviewItems: 0, separationOfDutiesViolations: 0, activeFederationProviders: 0, expiringProvisioningTokens: 0,
    unverifiedEventHooks: 0, deadLetterDeliveries: 0, failedLoginsLast24Hours: 0, highRiskObservationsLast24Hours: 0
  }));
  await mockShell(page);
  await page.goto("http://127.0.0.1:5174/admin-v2/");
}

async function openPanel(page: Page) {
  await page.route("**/ui-api/session", (route) => json(route, {
    user: { id: "ana", name: "Ana Ruiz", email: "ana@acme.test", applications: ["AUTHCENTER_ORGANIZATIONS"], roles: [], permissions: [] },
    csrfToken: "e2e-csrf"
  }));
  await page.route((url) => url.pathname.startsWith("/api/organizations"), (route) => json(route, {
    canCreate: true, creationBlockedCode: null, termsVersion: "2026-12", termsUrl: "https://authcenter.test/terminos", dataProcessingUrl: "https://authcenter.test/datos",
    organizations: [
      { id: "c1c1c1c1-c1c1-4c1c-8c1c-c1c1c1c1c1c1", name: "Acme", status: "Active", role: "Administrator" },
      { id: "b1b1b1b1-b1b1-4b1b-8b1b-b1b1b1b1b1b1", name: "Birch", status: "Active", role: "Reader" }
    ]
  }));
  await page.goto("http://127.0.0.1:5175/empresas/?elegir=1");
}

const serverError = (route: Route) => json(route, { success: false, errorCode: "INTERNAL_ERROR", message: "An unexpected error occurred.", details: [], traceId: "trace-7" }, 500);
const succeed = (route: Route) => json(route, undefined);

/** Answers the sign-outs, in order. */
async function answerSignOut(page: Page, ...answers: ((route: Route) => Promise<void>)[]) {
  await page.route((url) => url.pathname === "/login", (route) => route.fulfill({ contentType: "text/html", body: "<!doctype html><title>Login</title><h1>Hosted login</h1>" }));
  await page.route("**/ui-api/session/logout", (route) => answers.shift()!(route));
}

for (const { name, open, home, signedOut } of frontends) {
  const button = (page: Page) => page.getByRole("button", { name: "Cerrar sesión" });

  test(`${name} stays and says that the session is open when the server could not end it`, async ({ page }) => {
    await open(page);
    await answerSignOut(page, serverError, serverError, succeed);
    await expect(page.getByRole("heading", { level: 1 })).toBeVisible();
    await page.evaluate(() => { document.body.style.minHeight = "300vh"; window.scrollTo(0, 600); });

    await button(page).click();
    const alert = page.getByRole("alert");
    await expect(alert).toHaveText("Tu sesión sigue abierta: no pudimos cerrarla. Inténtalo de nuevo antes de dejar este equipo. Referencia: trace-7");
    await expect(alert).toBeInViewport({ ratio: 1 });
    await expect(page).toHaveURL(home);
    // Disabled while it waited, the button had lost it.
    await expect(button(page)).toBeFocused();
    expect((await new AxeBuilder({ page }).analyze()).violations).toEqual([]);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= document.documentElement.clientWidth), "the page does not scroll sideways").toBe(true);

    // A second failure is announced again, not left as it was.
    await alert.evaluate((element) => { element.dataset.first = "yes"; });
    await page.keyboard.press("Enter");
    await expect(page.locator("[role=alert]:not([data-first])")).toContainText("Tu sesión sigue abierta");
    await expect(button(page)).toBeFocused();

    await page.keyboard.press("Enter");
    await expect(page).toHaveURL(signedOut);
  });

  test(`${name} stays and says that the session is open without a connection`, async ({ page }) => {
    await open(page);
    await answerSignOut(page, (route) => route.abort("internetdisconnected"), (route) => route.abort("connectionreset"), succeed);
    await expect(page.locator("main h1")).toBeVisible();
    await expect(page.locator("[aria-busy='true']")).toHaveCount(0);
    // The browser knows that it is offline.
    await page.context().setOffline(true);
    await button(page).click();
    await expect(page.getByRole("alert")).toHaveText("Tu sesión sigue abierta: no pudimos cerrarla. Revisa tu conexión e inténtalo de nuevo antes de dejar este equipo.");
    await expect(page).toHaveURL(home);
    await expect(button(page)).toBeFocused();

    // It does not, but the answer never arrives.
    await page.context().setOffline(false);
    await page.getByRole("alert").evaluate((element) => { element.dataset.first = "yes"; });
    await button(page).click();
    await expect(page.locator("[role=alert]:not([data-first])")).toContainText("Revisa tu conexión");
    await expect(page).toHaveURL(home);

    await button(page).click();
    await expect(page).toHaveURL(signedOut);
  });

  test(`${name} leaves when there was no session to end`, async ({ page }) => {
    await open(page);
    let answered = 0;
    // As the cookie scheme answers: without a body.
    await answerSignOut(page, async (route) => { answered += 1; await route.fulfill({ status: 401 }); });
    await button(page).click();
    await expect(page).toHaveURL(signedOut);
    expect(answered).toBe(1);
  });

  test(`${name} leaves the focus with whoever went on with something else`, async ({ page }) => {
    await open(page);
    let fail = () => {};
    const failing = new Promise<void>((resolve) => { fail = resolve; });
    await answerSignOut(page, async (route) => { await failing; await serverError(route); });
    await button(page).click();
    await expect(page.getByRole("button", { name: "Cerrando…" })).toBeDisabled();
    const elsewhere = page.locator("main a").first();
    await elsewhere.focus();
    fail();
    await expect(page.getByRole("alert")).toContainText("Tu sesión sigue abierta");
    await expect(elsewhere).toBeFocused();
  });
}
