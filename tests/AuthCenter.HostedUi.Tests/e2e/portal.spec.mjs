import { expect, test } from "@playwright/test";
import {
  addVirtualAuthenticator, adminToken, baseURL, call, confirmWithPassword, createApplication, createExternalApplication, createPerson, expectPortal, invite, linkIn, newEmail, newPassword,
  openPanel, registerUser, signInInSecondTab, signInWithPassword, signOut, signOutInSecondTab, statusOf, waitForMail
} from "./support.mjs";
import { totp } from "./totp.mjs";

let token;
let openApp;
let confirmApp;

test.beforeAll(async ({ playwright }) => {
  const request = await playwright.request.newContext({ baseURL });
  token = await adminToken(request);
  openApp = await createApplication(request, token);
  confirmApp = await createApplication(request, token, { confirmEmail: true });
  await request.dispose();
});

async function openPortal(page, request) {
  const user = await registerUser(request, openApp.code);
  await signInWithPassword(page, user, `/login?application=${openApp.code}&return_url=/portal`);
  await expectPortal(page);
  return user;
}

async function confirmIdentity(page, password) {
  await expect(page.getByRole("heading", { name: "Confirma tu identidad" })).toBeVisible();
  await page.locator("#reauth-password").fill(password);
  await page.getByRole("button", { name: "Confirmar", exact: true }).click();
}

test("the portal shows the account, its sessions and its applications", async ({ page, request }) => {
  const user = await openPortal(page, request);

  await expect(page.locator("#user-email")).toHaveText(user.email);
  await page.getByRole("link", { name: "Sesiones" }).click();
  await expect(page.locator("#sessions-list")).toContainText("Esta sesión");
  await page.getByRole("link", { name: "Aplicaciones", exact: true }).click();
  await expect(page.locator("#applications-list")).toContainText(`Aplicación ${openApp.code}`);
  await page.getByRole("link", { name: "Proveedores" }).click();
  await expect(page.locator("#providers-list")).toContainText("No tienes proveedores vinculados");
});

test("the authenticator app is enabled, its backup codes regenerated and then disabled", async ({ page, request }) => {
  const user = await openPortal(page, request);
  await page.getByRole("link", { name: "Seguridad" }).click();
  await expect(page.locator("#mfa-summary")).toContainText("Inactiva");

  await page.getByRole("button", { name: "Configurar app de autenticación" }).click();
  await confirmIdentity(page, user.password);
  await expect(page.locator("#code-qr svg")).toBeVisible();
  await page.getByText("¿No puedes escanearlo? Escribe la clave").click();
  const secret = (await page.locator("#code-secret-value").textContent()).replace(/\s+/g, "");
  await page.locator("#code-input").fill(await totp(secret));
  await page.getByRole("button", { name: "Activar", exact: true }).click();
  await expect(page.locator("#codes-list li")).toHaveCount(8);
  await page.getByRole("button", { name: "Listo", exact: true }).click();
  await expect(page.locator("#mfa-summary")).toContainText("Activa con app de autenticación");
  await expect(page.locator("#posture-title")).toHaveText("Tu cuenta tiene protección reforzada");

  await page.getByRole("button", { name: "Generar códigos de respaldo nuevos" }).click();
  await page.locator("#code-input").fill(await totp(secret));
  await page.getByRole("button", { name: "Generar", exact: true }).click();
  await expect(page.locator("#codes-list li")).toHaveCount(8);
  await page.getByRole("button", { name: "Listo", exact: true }).click();

  await page.getByRole("button", { name: "Desactivar", exact: true }).click();
  await page.locator("#code-input").fill("123456");
  await page.locator("#code-dialog").getByRole("button", { name: "Desactivar", exact: true }).click();
  await expect(page.locator("#code-status")).toHaveText("El código no es válido. Inténtalo de nuevo.");
  await page.locator("#code-input").fill(await totp(secret));
  await page.locator("#code-dialog").getByRole("button", { name: "Desactivar", exact: true }).click();
  await expect(page.locator("#mfa-summary")).toContainText("Inactiva");
  await expect(statusOf(page)).toHaveText("Verificación en dos pasos desactivada.");
});

test("whoever changes something after the credentials of the account did is told to sign in again", async ({ page, request }) => {
  const user = await openPortal(page, request);
  await page.getByRole("link", { name: "Seguridad" }).click();
  // The answer to a request that was past the check of its session when they changed.
  await page.route("**/api/auth/mfa/setup", route => route.fulfill({ status: 400, json: { success: false, errorCode: "CREDENTIALS_CHANGED", message: "The credentials of the account changed. Sign in again." } }));

  await page.getByRole("button", { name: "Configurar app de autenticación" }).click();
  await confirmIdentity(page, user.password);

  await expect(statusOf(page)).toHaveText("Los datos de acceso de tu cuenta acaban de cambiar. Vuelve a iniciar sesión para continuar.");
});

test("the password is changed and the owner is told by email", async ({ page, request }) => {
  const user = await openPortal(page, request);
  await page.getByRole("link", { name: "Seguridad" }).click();
  const password = newPassword();
  await page.locator("#current-password").fill(user.password);
  await page.locator("#changed-password").fill(password);
  await page.locator("#changed-password-confirm").fill(password);
  await page.getByRole("button", { name: "Cambiar contraseña" }).click();
  await expect(statusOf(page)).toContainText("Contraseña actualizada");
  await waitForMail(user.email, "Security notice");

  await signOut(page);
  await signInWithPassword(page, { email: user.email, password }, `/login?application=${openApp.code}&return_url=/portal`);
  await expectPortal(page);
});

test("the email address changes once the link sent to the new address is confirmed", async ({ page, request }) => {
  const user = await openPortal(page, request);
  const address = newEmail("changed");
  await page.getByRole("link", { name: "Cuenta" }).click();
  await page.locator("#new-email").fill(address);
  await page.getByRole("button", { name: "Cambiar correo" }).click();
  await confirmIdentity(page, user.password);
  await expect(statusOf(page)).toContainText(`Te enviamos un enlace de confirmación a ${address}`);
  // The current address is warned; the new one receives the confirmation.
  await waitForMail(user.email, "Security notice");
  const link = linkIn(await waitForMail(address, "Email change confirmation"));
  expect(link).toContain("userId=");

  await page.goto(link);
  await expect(page).toHaveURL(`${baseURL}/confirm-email-change`);
  // Signed in to the account that asked for it, there is nothing else to prove.
  await expect(page.locator("#proof")).toBeHidden();
  await page.getByRole("button", { name: "Confirmar cambio" }).click();
  await expect(statusOf(page)).toContainText("Tu cuenta ahora usa el correo nuevo");

  await page.goto("/portal");
  await signOut(page);
  await signInWithPassword(page, { email: address, password: user.password }, `/login?application=${openApp.code}&return_url=/portal`);
  await expectPortal(page);
  await expect(page.locator("#user-email")).toHaveText(address);
});

test("the summary's shortcut opens the security panel and moves the focus there", async ({ page, request }) => {
  await openPortal(page, request);
  await expect(page.locator("#posture-title")).toHaveText("Refuerza la protección de tu cuenta");

  await page.getByRole("link", { name: "Configurar ahora" }).click();

  await expect(page.locator("#security")).toBeVisible();
  await expect(page.locator("#security")).toBeFocused();
});

test("a revealed password is hidden again when its panel is left", async ({ page, request }) => {
  const user = await openPortal(page, request);
  await page.getByRole("link", { name: "Seguridad" }).click();
  await page.locator("#current-password").fill(user.password);
  await page.locator("#security").getByRole("button", { name: "Mostrar contraseña" }).first().click();
  await expect(page.locator("#current-password")).toHaveAttribute("type", "text");

  await page.getByRole("link", { name: "Sesiones" }).click();

  await expect(page.locator("#current-password")).toHaveAttribute("type", "password");
});

test("a passkey added in the portal signs in without typing the email", async ({ page, request }) => {
  await addVirtualAuthenticator(page);
  const user = await openPortal(page, request);
  await page.getByRole("link", { name: "Seguridad" }).click();
  page.once("dialog", dialog => dialog.accept("Portátil de prueba"));
  await page.getByRole("button", { name: "Agregar passkey" }).click();
  await confirmIdentity(page, user.password);
  await expect(statusOf(page)).toHaveText("Passkey registrada.");
  await expect(page.locator("#passkeys-list")).toContainText("Portátil de prueba");
  // A passkey next to a password is not a second step: the summary still recommends one.
  await expect(page.locator("#posture-title")).toHaveText("Refuerza la protección de tu cuenta");

  await signOut(page);
  await page.goto(`/login?application=${openApp.code}&return_url=/portal`);
  await page.getByRole("button", { name: "Usar una passkey" }).click();
  await expectPortal(page);
});

test("what one user asked for is not done on the account of another who signed in from a second tab", async ({ page, request }) => {
  await openPortal(page, request);

  // Same browser, second tab: the session, and its CSRF cookie, now belong to somebody else.
  const other = await registerUser(request, openApp.code, { fullName: "Eva Prueba" });
  await signInInSecondTab(page, other, openApp.code);

  await page.getByRole("link", { name: "Cuenta", exact: true }).click();
  await page.locator("#delete-confirm").check();
  // Even with the other account's own password, so that only the session check can stop it.
  await page.locator("#delete-password").fill(other.password);
  await page.getByRole("button", { name: "Eliminar mi cuenta" }).click();
  await expect(statusOf(page)).toHaveText("La sesión cambió en otra pestaña. Recarga la página para continuar.");

  const login = await call(request, "POST", "/api/auth/login", { data: { email: other.email, password: other.password, applicationCode: openApp.code } });
  expect(login.ok).toBe(true);
});

test("whoever leaves an application that lets in only invited people is told that they will need another invitation", async ({ page, playwright, request }) => {
  const app = await createExternalApplication(playwright, token, { entry: "InviteOnly" });
  const person = await createPerson(request, token);
  const panel = await openPanel(playwright, app);
  await page.goto(await invite(panel, app.panel.organizationId, { applicationId: app.id, email: person.email }));
  await panel.dispose();
  await page.locator("#password").fill(person.password);
  await page.getByRole("button", { name: "Continuar", exact: true }).click();
  await page.getByRole("button", { name: "Aceptar", exact: true }).click();
  await expect(page.getByRole("heading", { name: `Ya tienes acceso a ${app.name}` })).toBeVisible();

  await page.goto("/portal#consents");
  const questions = [];
  page.once("dialog", dialog => { questions.push(dialog.message()); return dialog.accept(); });
  await page.getByRole("button", { name: `Salir de la aplicación ${app.name}` }).click();

  await expect(statusOf(page)).toHaveText(`Saliste de ${app.name}.`);
  expect(questions).toEqual([`¿Salir de ${app.name}? ${app.organization} dejará de verte en su lista. Conserva los datos que ya recibió. Para volver necesitarás otra invitación.`]);
});

test("the account is deleted after confirming with the password", async ({ page, request }) => {
  const user = await openPortal(page, request);
  await page.getByRole("link", { name: "Cuenta" }).click();
  await page.getByRole("button", { name: "Eliminar mi cuenta" }).click();
  await expect(statusOf(page)).toHaveText("Marca la casilla para confirmar la eliminación.");
  await page.locator("#delete-password").fill(user.password);
  await page.getByLabel("Entiendo que mi cuenta se eliminará").check();
  await page.getByRole("button", { name: "Eliminar mi cuenta" }).click();
  await expect(page).toHaveURL(/\/login/);

  await signInWithPassword(page, user, `/login?application=${openApp.code}`);
  await expect(statusOf(page)).not.toHaveText("");
  await expect(page).toHaveURL(/\/login/);
});

test("an invitation link activates the account with a new password", async ({ page, request }) => {
  const email = newEmail("invited");
  const invited = await call(request, "POST", "/api/users/invitations", {
    token,
    data: { fullName: "Invitada Prueba", email, applicationSystemId: openApp.id, grantActiveAccess: true, roleIds: [] }
  });
  expect(invited.ok, JSON.stringify(invited.body)).toBeTruthy();

  const link = linkIn(await waitForMail(email, "Invitation"));
  expect(link).toContain(`${baseURL}/accept-invitation?`);
  await page.goto(link);
  await expect(page.getByRole("heading", { name: "Activa tu cuenta" })).toBeVisible();
  await expect(page.locator("#account-email")).toHaveValue(email);
  const password = newPassword();
  await page.locator("#new-password").fill(password);
  await page.locator("#confirm-password").fill(password);
  await page.getByRole("button", { name: "Activar cuenta" }).click();
  await expect(statusOf(page)).toContainText("Tu cuenta está lista");

  await page.getByRole("link", { name: "Iniciar sesión" }).click();
  await signInWithPassword(page, { email, password }, `/login?application=${openApp.code}&return_url=/portal`);
  await expectPortal(page, "Invitada Prueba");
});

test("an email confirmation link confirms the address before the first sign-in", async ({ page, request }) => {
  const user = await registerUser(request, confirmApp.code);
  await signInWithPassword(page, user, `/login?application=${confirmApp.code}`);
  await expect(statusOf(page)).not.toHaveText("");
  await expect(page).toHaveURL(/\/login/);

  const link = linkIn(await waitForMail(user.email, "Email confirmation"));
  await page.goto(link);
  await expect(page).toHaveURL(`${baseURL}/confirm-email`);
  await confirmWithPassword(page, user.password);
  await expect(statusOf(page)).toContainText("Tu correo quedó confirmado");

  await signInWithPassword(page, user, `/login?application=${confirmApp.code}&return_url=/portal`);
  await expectPortal(page);
});

test("a sign-out that fails says that the session is still open, and can be tried again", async ({ page, request }) => {
  await openPortal(page, request);
  const answers = [
    route => route.fulfill({ status: 500, json: { success: false, errorCode: "INTERNAL_ERROR", message: "An unexpected error occurred." } }),
    route => route.abort("internetdisconnected"),
    route => route.fulfill({ status: 500, json: { success: false, errorCode: "INTERNAL_ERROR", message: "An unexpected error occurred." } })
  ];
  await page.route("**/ui-api/session/logout", route => answers.length ? answers.shift()(route) : route.continue());
  const button = page.getByRole("button", { name: "Cerrar sesión" });
  const alert = page.getByRole("alert");

  await button.click();
  await expect(alert).toHaveText("Tu sesión sigue abierta: no pudimos cerrarla. Inténtalo de nuevo antes de dejar este equipo.");
  await expect(button).toBeFocused();
  await expect(page).toHaveURL(/\/portal/);
  expect((await page.request.get("/ui-api/session")).status()).toBe(200);

  await page.keyboard.press("Enter");
  await expect(alert).toHaveText("Tu sesión sigue abierta: no pudimos cerrarla. Revisa tu conexión e inténtalo de nuevo antes de dejar este equipo.");

  // The same session can be ended from the list, far from the top of the page.
  await page.getByRole("link", { name: "Sesiones" }).click();
  const inList = page.getByRole("button", { name: "Cerrar esta sesión" });
  await inList.click();
  await expect(alert).toHaveText("Tu sesión sigue abierta: no pudimos cerrarla. Inténtalo de nuevo antes de dejar este equipo.");
  await expect(alert).toBeInViewport();
  await expect(inList).toBeFocused();

  await inList.click();
  await expect(page).toHaveURL("/login");
  expect((await page.request.get("/ui-api/session")).status()).toBe(401);
});

test("what happens after a failed sign-out does not cover that the session is still open", async ({ page, request }) => {
  await openPortal(page, request);
  await page.setViewportSize({ width: 1000, height: 500 });
  await page.route("**/ui-api/session/logout", route => route.abort());
  await page.getByRole("button", { name: "Cerrar sesión" }).click();
  const alert = page.getByRole("alert");
  await expect(alert).toContainText("Tu sesión sigue abierta");

  await page.getByRole("link", { name: "Seguridad" }).click();
  await page.locator("#current-password").fill("Whatever-1");
  await page.locator("#changed-password").fill("Another-One-1");
  await page.locator("#changed-password-confirm").fill("Something-Else-1");
  await page.getByRole("button", { name: "Cambiar contraseña" }).click();
  await expect(statusOf(page)).not.toBeEmpty();
  await page.evaluate(() => window.scrollTo(0, document.documentElement.scrollHeight));
  await expect(alert).toBeInViewport({ ratio: 1 });
  await expect(statusOf(page)).toBeInViewport({ ratio: 1 });
  const [first, second] = [await alert.boundingBox(), await statusOf(page).boundingBox()];
  expect(second.y, "one below the other").toBeGreaterThanOrEqual(first.y + first.height);
});

test("signing out leaves the portal when the session had already ended", async ({ page, request }) => {
  await openPortal(page, request);
  await expect(page.locator("#sessions-list")).toContainText("Esta sesión");
  await signOutInSecondTab(page);
  await signOut(page);
});
