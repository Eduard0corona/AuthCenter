import { expect, test } from "@playwright/test";
import {
  adminToken, authorizeUrl, baseURL, call, confirmAddress, createApplication, createClient, createExternalApplication, createPerson, expectPortal, linkIn, newPassword,
  registerUser, required, signInInSecondTab, signInWithPassword, signOut, signOutInSecondTab, statusOf, waitForMail
} from "./support.mjs";
import { totp } from "./totp.mjs";

let token;
let openApp;
let mfaApp;

test.beforeAll(async ({ playwright }) => {
  const request = await playwright.request.newContext({ baseURL });
  token = await adminToken(request);
  openApp = await createApplication(request, token, { magicLink: true });
  mfaApp = await createApplication(request, token, { requireMfa: true });
  await request.dispose();
});

test("a password sign-in returns to the requested page", async ({ page, request }) => {
  const user = await registerUser(request, openApp.code);

  await signInWithPassword(page, user, `/login?application=${openApp.code}&return_url=/portal`);

  await expectPortal(page);
});

test("a wrong password is explained without leaving the form", async ({ page, request }) => {
  const user = await registerUser(request, openApp.code);

  // Another generated password: certainly not the account's.
  await signInWithPassword(page, { email: user.email, password: newPassword() }, `/login?application=${openApp.code}`);

  await expect(statusOf(page)).toHaveText("El correo o la contraseña no son correctos.");
  await expect(page.locator("#login-form")).toBeVisible();
});

test("an application of AuthCenter's own without passwords asks for the link with its button", async ({ page, request }) => {
  const app = await createApplication(request, token, { magicLink: true, password: false });
  await page.goto(`/login?application=${app.code}`);
  await expect(page.locator("#password")).toBeHidden();
  await page.locator("#email").fill("ana@e2e.test");

  await page.getByRole("button", { name: "Continuar", exact: true }).click();
  await expect(statusOf(page)).toHaveText("Esta aplicación no usa contraseñas. Pide un enlace de acceso a tu correo.");
  await page.getByRole("button", { name: "Envíame un enlace de acceso" }).click();
  await expect(statusOf(page)).toHaveText("Si el correo tiene acceso a esta aplicación, te enviamos un enlace. Ábrelo en este navegador para continuar aquí.");
});

test("a revealed password is hidden again when its step is left", async ({ page }) => {
  await page.goto(`/login?application=${openApp.code}`);
  await page.locator("#password").fill(newPassword());
  await page.getByRole("button", { name: "Mostrar contraseña" }).click();
  await expect(page.locator("#password")).toHaveAttribute("type", "text");

  await page.getByRole("button", { name: "¿Olvidaste tu contraseña?" }).click();
  await page.getByRole("button", { name: "Volver", exact: true }).click();

  await expect(page.locator("#password")).toHaveValue("");
  await expect(page.locator("#password")).toHaveAttribute("type", "password");
});

test("a forgotten password is reset from the emailed link", async ({ page, request }) => {
  const user = await registerUser(request, openApp.code);
  await page.goto(`/login?application=${openApp.code}`);
  await page.locator("#email").fill(user.email);
  await page.getByRole("button", { name: "¿Olvidaste tu contraseña?" }).click();
  await expect(page.locator("#forgot-email")).toHaveValue(user.email);
  await page.getByRole("button", { name: "Enviar enlace" }).click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");

  const link = linkIn(await waitForMail(user.email, "Password reset"));
  expect(link).toContain(`${baseURL}/reset-password?`);
  await page.goto(link);
  // The single-use token leaves the address bar before anything else.
  await expect(page).toHaveURL(`${baseURL}/reset-password`);
  await expect(page.getByRole("heading", { name: "Crea una contraseña nueva" })).toBeVisible();
  await page.locator("#new-password").fill("corta");
  await page.locator("#confirm-password").fill("corta");
  await page.getByRole("button", { name: "Guardar contraseña" }).click();
  await expect(statusOf(page)).toContainText("al menos 8 caracteres");
  const password = newPassword();
  await page.locator("#new-password").fill(password);
  await page.locator("#confirm-password").fill(password);
  await page.getByRole("button", { name: "Guardar contraseña" }).click();
  await expect(statusOf(page)).toContainText("Tu contraseña se cambió");

  await page.getByRole("link", { name: "Iniciar sesión" }).click();
  await expect(page).toHaveURL(`${baseURL}/login?application=${openApp.code}`);
  await signInWithPassword(page, { email: user.email, password }, `/login?application=${openApp.code}`);
  await expectPortal(page);
});

test("a forgotten password can be requested after another tab replaced the CSRF token", async ({ page, request }) => {
  const user = await registerUser(request, openApp.code);
  await signInWithPassword(page, user, `/login?application=${openApp.code}&return_url=/portal`);
  await expectPortal(page);

  // The browser keeps its session, but the login of another application still asks to sign in.
  await page.goto(`/login?application=${mfaApp.code}`);
  // It has read the session, and holds its token.
  await expect(page.locator("#email")).toHaveValue(user.email);
  await page.getByRole("button", { name: "¿Olvidaste tu contraseña?" }).click();
  // Any other tab that reads the session (the portal, the console) issues a new double-submit cookie.
  const renewed = await page.request.get("/ui-api/session");
  expect(renewed.ok()).toBe(true);

  await page.locator("#forgot-email").fill(user.email);
  await page.getByRole("button", { name: "Enviar enlace" }).click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");
});

test("a password reset link still works after another user signed in from a second tab", async ({ page, request }) => {
  const user = await registerUser(request, openApp.code);
  const other = await registerUser(request, openApp.code);
  await signInWithPassword(page, user, `/login?application=${openApp.code}&return_url=/portal`);
  await expectPortal(page);
  await required(request, "POST", "/api/auth/forgot-password", { data: { email: user.email, applicationCode: openApp.code } });
  await page.goto(linkIn(await waitForMail(user.email, "Password reset")));
  await expect(page.getByRole("heading", { name: "Crea una contraseña nueva" })).toBeVisible();

  await signInInSecondTab(page, other, openApp.code);
  const password = newPassword();
  await page.locator("#new-password").fill(password);
  await page.locator("#confirm-password").fill(password);
  await page.getByRole("button", { name: "Guardar contraseña" }).click();
  await expect(statusOf(page)).toContainText("Tu contraseña se cambió");

  // The link's account changed, not the one signed in.
  for (const [account, expected] of [[{ ...user, password }, true], [other, true], [user, false]]) {
    const login = await call(request, "POST", "/api/auth/login", { data: { email: account.email, password: account.password, applicationCode: openApp.code } });
    expect(login.ok).toBe(expected);
  }
});

test("a forgotten password can be requested on a page opened before signing in from another tab", async ({ page, request }) => {
  const user = await registerUser(request, openApp.code);
  // Until it has looked for a session it would find the one of the other tab, and enter with it.
  const lookedForSession = page.waitForResponse(response => new URL(response.url()).pathname === "/ui-api/session");
  await page.goto(`/login?application=${openApp.code}`);
  expect((await lookedForSession).status()).toBe(401);
  await page.getByRole("button", { name: "¿Olvidaste tu contraseña?" }).click();
  await signInInSecondTab(page, user, openApp.code);

  await page.locator("#forgot-email").fill(user.email);
  await page.getByRole("button", { name: "Enviar enlace" }).click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");
});

test("a sign-out page opened without a session does not end one started from a second tab", async ({ page, request }) => {
  const { clientId } = await createClient(request, token, openApp.id);
  const user = await registerUser(request, openApp.code);
  const other = await registerUser(request, openApp.code);
  await signInInSecondTab(page, user, openApp.code);
  await page.goto(`/oauth/logout?client_id=${clientId}`);
  await expect(page.locator("#logout-description")).toContainText(user.email);

  // The user signs out elsewhere, and the page is opened again without a session.
  await signOutInSecondTab(page);
  await page.reload();
  await expect(page.locator("#logout-description")).toHaveText("No tienes una sesión activa en AuthCenter.");

  await signInInSecondTab(page, other, openApp.code);
  await page.getByRole("button", { name: "Continuar" }).click();
  await expect(statusOf(page)).toHaveText("La sesión cambió en otra pestaña. Recarga la página para continuar.");
  expect((await call(page.request, "GET", "/ui-api/session")).data.user.email).toBe(other.email);
});

test("an emailed sign-in link continues where it was requested", async ({ page, request }) => {
  const user = await registerUser(request, openApp.code);
  await confirmAddress(request, user);
  await page.goto(`/login?application=${openApp.code}&return_url=${encodeURIComponent("/portal#security")}`);
  await page.locator("#email").fill(user.email);
  await page.getByRole("button", { name: "Envíame un enlace de acceso" }).click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");

  const link = linkIn(await waitForMail(user.email, "Magic link"));
  expect(link).toContain(`${baseURL}/magic-link?`);
  await page.goto(link);

  await expectPortal(page);
  await expect(page).toHaveURL(`${baseURL}/portal#security`);
  // The link works once.
  await signOut(page);
  await page.goto(link);
  await expect(statusOf(page)).toContainText("ya se usó");
});

test("a password written for an organization's application does not open one without passwords, and the link does", async ({ page, playwright, request }) => {
  const shop = await createExternalApplication(playwright, token);
  const app = await createApplication(request, token, { magicLink: true, password: false });
  const client = await createClient(request, token, app.id);
  const person = await createPerson(request, token);
  await required(request, "POST", `/api/users/${person.id}/applications/${app.id}`, { token });
  await page.route(url => ["/callback", "/e2e-callback"].includes(url.pathname), route => route.fulfill({ status: 200, contentType: "text/plain", body: "callback" }));
  await signInWithPassword(page, person, authorizeUrl(shop));
  await page.getByRole("button", { name: "Aceptar y entrar" }).click();
  await page.waitForURL(url => url.pathname === "/callback");

  await page.goto(authorizeUrl(client));
  await expect(statusOf(page)).toHaveText("Por seguridad, vuelve a iniciar sesión para continuar.");
  await expect(page.locator("#email")).toHaveValue(person.email);
  await expect(page.locator("#password")).toBeHidden();
  await page.getByRole("button", { name: "Envíame un enlace de acceso" }).click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");
  await page.goto(linkIn(await waitForMail(person.email, "Magic link")));

  await page.waitForURL(url => url.pathname === "/e2e-callback");
  expect(new URL(page.url()).searchParams.get("code")).toBeTruthy();
  // From then on the session opens it without asking.
  await page.goto(authorizeUrl(client));
  await page.waitForURL(url => url.pathname === "/e2e-callback");
});

test("an application that requires MFA guides the enrollment and asks for the factor afterwards", async ({ page, request }) => {
  const user = await registerUser(request, mfaApp.code);
  const loginPath = `/login?application=${mfaApp.code}&return_url=/portal`;

  await signInWithPassword(page, user, loginPath);
  await expect(page.getByRole("heading", { name: "Activa la verificación en dos pasos" })).toBeVisible();
  await expect(page.locator("#totp-qr svg")).toBeVisible();
  await page.getByText("¿No puedes escanearlo? Escribe la clave").click();
  const secret = (await page.locator("#totp-secret").textContent()).replace(/\s+/g, "");
  await expect(page.getByRole("link", { name: "Abrir en la app" })).toHaveAttribute("href", /^otpauth:\/\/totp\//);
  await page.locator("#totp-code").fill("000000");
  await page.getByRole("button", { name: "Activar y continuar" }).click();
  await expect(statusOf(page)).toContainText("El código no es válido");
  await page.locator("#totp-code").fill(await totp(secret));
  await page.getByRole("button", { name: "Activar y continuar" }).click();

  const codes = page.locator("#backup-codes-list li");
  await expect(codes).toHaveCount(8);
  const backupCode = (await codes.first().textContent()).trim();
  await expect(page.getByRole("button", { name: "Continuar", exact: true })).toBeDisabled();
  await page.getByLabel("Guardé mis códigos en un lugar seguro").check();
  await page.getByRole("button", { name: "Continuar", exact: true }).click();
  await expectPortal(page);

  // The next sign-in asks for the authenticator code.
  await signOut(page);
  await signInWithPassword(page, user, loginPath);
  await expect(page.getByRole("heading", { name: "Verificación en dos pasos" })).toBeVisible();
  await page.locator("#mfa-code").fill(await totp(secret));
  await page.getByRole("button", { name: "Verificar", exact: true }).click();
  await expectPortal(page);

  // A backup code replaces the app once.
  await signOut(page);
  await signInWithPassword(page, user, loginPath);
  await page.getByRole("button", { name: "Usar un código de respaldo" }).click();
  await expect(page.getByLabel("Código de respaldo")).toBeVisible();
  await page.locator("#mfa-code").fill(backupCode);
  await page.getByRole("button", { name: "Verificar", exact: true }).click();
  await expectPortal(page);
});

test("an authorization request for an MFA application enrolls the factor in place and returns a code", async ({ page, request }) => {
  const client = await createClient(request, token, mfaApp.id);
  const user = await registerUser(request, mfaApp.code);
  // The client's callback: only the code and state it receives matter here.
  await page.route("**/e2e-callback**", route => route.fulfill({ status: 200, contentType: "text/plain", body: "callback" }));

  await page.goto(authorizeUrl(client));
  await expect(page).toHaveURL(/\/login\?interaction_id=/);
  await expect(page.locator("#brand-name")).toBeVisible();
  await page.locator("#email").fill(user.email);
  await page.locator("#password").fill(user.password);
  await page.getByRole("button", { name: "Continuar", exact: true }).click();
  await page.getByText("¿No puedes escanearlo? Escribe la clave").click();
  const secret = (await page.locator("#totp-secret").textContent()).replace(/\s+/g, "");
  await page.locator("#totp-code").fill(await totp(secret));
  await page.getByRole("button", { name: "Activar y continuar" }).click();
  await page.getByLabel("Guardé mis códigos en un lugar seguro").check();
  await page.getByRole("button", { name: "Continuar", exact: true }).click();

  await page.waitForURL(url => url.pathname === "/e2e-callback");
  const url = new URL(page.url());
  expect(url.searchParams.get("code")).toBeTruthy();
  expect(url.searchParams.get("state")).toBeTruthy();
});

test("an expired authorization request tells the user to return to the application", async ({ page, request }) => {
  const client = await createClient(request, token, openApp.id);
  await page.clock.install();

  await page.goto(authorizeUrl(client));
  await expect(page.locator("#login-form")).toBeVisible();
  await page.clock.fastForward("10:05");

  await expect(statusOf(page)).toContainText("La solicitud de inicio de sesión expiró");
  await expect(page.locator("#login-form")).toBeHidden();
  await expect(page.locator("#restart")).toBeHidden();
});

test("an email second factor sends its code and can send another", async ({ page, request }) => {
  const user = await registerUser(request, openApp.code);
  // Enable the email factor from the portal.
  await signInWithPassword(page, user, `/login?application=${openApp.code}&return_url=/portal`);
  await expectPortal(page);
  await page.getByRole("link", { name: "Seguridad" }).click();
  await page.getByRole("button", { name: "Recibir códigos por correo" }).click();
  await page.locator("#reauth-password").fill(user.password);
  await page.getByRole("button", { name: "Confirmar", exact: true }).click();
  const setupCode = (await waitForMail(user.email, "MFA Email OTP")).html.match(/>\s*(\d{6})\s*</)[1];
  await page.locator("#code-input").fill(setupCode);
  await page.getByRole("button", { name: "Activar", exact: true }).click();
  await expect(page.locator("#mfa-summary")).toContainText("código por correo");

  await signOut(page);
  await signInWithPassword(page, user, `/login?application=${openApp.code}&return_url=/portal`);
  await expect(page.locator("#mfa-description")).toContainText("Te enviamos un código de 6 dígitos a tu correo");
  const code = (await waitForMail(user.email, "MFA Email OTP")).html.match(/>\s*(\d{6})\s*</)[1];
  await page.locator("#mfa-code").fill(code);
  await page.getByRole("button", { name: "Verificar", exact: true }).click();
  await expectPortal(page);
});
