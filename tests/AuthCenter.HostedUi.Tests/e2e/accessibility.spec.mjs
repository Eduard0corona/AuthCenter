import AxeBuilder from "@axe-core/playwright";
import { devices, expect, test } from "@playwright/test";
import {
  adminToken, answerOn, approveOn, baseURL, createApplication, expectPortal, linkPhone, newPassword, openPhone,
  registerUser, registerUserWithMfa, signInWithPassword, statusOf
} from "./support.mjs";

// axe over the pages people use without an administrator: each step of the hosted sign-in, every
// panel of the portal and the pages the emailed links open. The console has its own suite.

let openApp;
let mfaApp;
let confirmApp;

test.beforeAll(async ({ playwright }) => {
  const request = await playwright.request.newContext({ baseURL });
  const token = await adminToken(request);
  openApp = await createApplication(request, token, { magicLink: true });
  mfaApp = await createApplication(request, token, { requireMfa: true });
  confirmApp = await createApplication(request, token, { confirmEmail: true });
  await request.dispose();
});

// target-size is axe's WCAG 2.2 AA rule, off by default.
async function expectAccessible(page, state) {
  const { violations } = await new AxeBuilder({ page }).options({ rules: { "target-size": { enabled: true } } }).analyze();
  expect(violations.map(violation => `${state} · ${violation.id}: ${violation.nodes.map(node => node.target.join(" ")).join(", ")}`)).toEqual([]);
}

test("each step of the hosted sign-in is accessible", async ({ page, request }) => {
  await page.goto(`/login?application=${openApp.code}`);
  await expect(page.locator("#login-form")).toBeVisible();
  await expectAccessible(page, "sign-in form");

  const user = await registerUser(request, openApp.code);
  await signInWithPassword(page, { email: user.email, password: newPassword() }, `/login?application=${openApp.code}`);
  await expect(statusOf(page)).toHaveText("El correo o la contraseña no son correctos.");
  await expectAccessible(page, "wrong password");

  await page.getByRole("button", { name: "¿Olvidaste tu contraseña?" }).click();
  await expect(page.locator("#forgot-email")).toBeVisible();
  await expectAccessible(page, "forgotten password");

  const enrolling = await registerUser(request, mfaApp.code);
  await signInWithPassword(page, enrolling, `/login?application=${mfaApp.code}&return_url=/portal`);
  await expect(page.getByRole("heading", { name: "Activa la verificación en dos pasos" })).toBeVisible();
  await expect(page.locator("#totp-qr svg")).toBeVisible();
  await expectAccessible(page, "second factor enrollment");
});

test("creating an account is accessible", async ({ page }) => {
  await page.goto(`/login?application=${confirmApp.code}`);
  await page.getByRole("button", { name: "Crear cuenta" }).click();
  await expect(page.locator("#register-form")).toBeVisible();
  await expectAccessible(page, "sign-up form");

  const password = newPassword();
  await page.getByLabel("Nombre completo").fill("Ana Prueba");
  await page.locator("#register-email").fill(`a11y-${Date.now()}@e2e.test`);
  await page.locator("#register-password").fill(password);
  await page.locator("#register-confirm").fill(password);
  await page.getByRole("button", { name: "Crear cuenta", exact: true }).click();
  await expect(page.locator("#register-sent-view")).toBeVisible();
  await expectAccessible(page, "sign-up email sent");
});

test("every panel of the portal is accessible", async ({ page, request }) => {
  const user = await registerUser(request, openApp.code);
  await signInWithPassword(page, user, `/login?application=${openApp.code}&return_url=/portal`);
  await expectPortal(page);

  const navigation = page.getByRole("navigation", { name: "Mi cuenta" });
  for (const panel of ["Resumen", "Seguridad", "Sesiones", "Aplicaciones", "Proveedores", "Consentimientos", "Cuenta"]) {
    await navigation.getByRole("link", { name: panel, exact: true }).click();
    await expect(navigation.getByRole("link", { name: panel, exact: true })).toHaveAttribute("aria-current", "page");
    // The panel's lists load after it opens.
    await page.waitForLoadState("networkidle");
    await expectAccessible(page, panel);
  }
});

test("the pages the emailed links open are accessible", async ({ page }) => {
  // Without a token each page explains that the link is not valid.
  for (const path of ["/reset-password", "/accept-invitation", "/confirm-email", "/confirm-email-change", "/magic-link"]) {
    await page.goto(path);
    await expect(page.locator("main")).toBeVisible();
    await page.waitForLoadState("networkidle");
    await expectAccessible(page, path);
  }
});

// At 320 px (a 1280 px window at 400 %) nothing needs a horizontal scroll: WCAG 2.2 reflow.
async function expectReflow(page, state) {
  const viewport = page.viewportSize();
  await page.setViewportSize({ width: 320, height: 640 });
  expect(await page.evaluate(() => document.documentElement.scrollWidth), state).toBeLessThanOrEqual(320);
  await page.setViewportSize(viewport);
}

async function expectUsable(page, state) {
  await expectAccessible(page, state);
  await expectReflow(page, state);
}

test("each step of the phone's page is accessible", async ({ page, request, browser }) => {
  const user = await registerUserWithMfa(request, mfaApp.code);
  const unlinked = await openPhone(browser);
  await unlinked.goto("/device");
  await expect(unlinked.locator("#link-view")).toBeVisible();
  await expectUsable(unlinked, "linking");
  await unlinked.getByRole("button", { name: "Vincular este teléfono" }).click();
  await expectUsable(unlinked, "linking without a code");

  const { defaultBrowserType, ...iPhone } = devices["iPhone 15"];
  const installing = await openPhone(browser, iPhone);
  await installing.goto("/device#code=ABCDEFGH");
  await expect(installing.locator("#install-view")).toBeVisible();
  await expectUsable(installing, "installing on an iPhone");

  const phone = await linkPhone(browser, request, user);
  await expectUsable(phone, "linked");
  const signIn = `/login?application=${mfaApp.code}&return_url=/portal`;
  await signInWithPassword(page, user, signIn);
  await expect(page.locator("#phone-number")).toHaveText(/^\d{2}$/);
  await expectUsable(page, "waiting for the phone");
  const number = await page.locator("#phone-number").textContent();
  await approveOn(phone, number === "10" ? "11" : "10");
  await expect(statusOf(phone)).toContainText("Te queda un intento.");
  await expectUsable(phone, "request with a wrong number");
  await answerOn(phone, number);
  await expect(phone.locator("#done-view")).toBeVisible();
  await expectUsable(phone, "approved");
  await expectPortal(page);

  await page.getByRole("link", { name: "Seguridad" }).click();
  await expect(page.locator("#phones-list")).toContainText("Chrome en Android");
  await expectUsable(page, "phones in the portal");
  await page.getByRole("button", { name: "Vincular un teléfono" }).click();
  await page.locator("#reauth-password").fill(user.password);
  await page.getByRole("button", { name: "Confirmar", exact: true }).click();
  await expect(page.locator("#phone-qr svg")).toBeVisible();
  await expectUsable(page, "linking dialog");
});

test("the phone's request that expired or was rejected is accessible", async ({ page, request, browser }) => {
  const user = await registerUserWithMfa(request, mfaApp.code);
  const phone = await linkPhone(browser, request, user);
  await signInWithPassword(page, user, `/login?application=${mfaApp.code}&return_url=/portal`);
  await expect(page.locator("#phone-number")).toHaveText(/^\d{2}$/);
  await page.route("**/mfa/approval/status", route => route.fulfill({ json: { success: true, data: { status: "expired" } } }));
  await expect(page.getByRole("button", { name: "Enviar otra vez" })).toBeVisible();
  await expectUsable(page, "request expired");
  await phone.getByRole("button", { name: "Buscar inicios de sesión" }).click();
  await phone.getByRole("button", { name: "No soy yo" }).click();
  await expect(phone.locator("#done-view")).toBeVisible();
  await expectUsable(phone, "rejected");
});
