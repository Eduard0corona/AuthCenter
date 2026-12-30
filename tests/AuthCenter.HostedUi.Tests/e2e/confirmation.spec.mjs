import { expect, test } from "@playwright/test";
import {
  adminToken, authorizeUrl, baseURL, call, choosePassword, confirmWithPassword, createApplication, createClient, expectAccessible, expectPortal, linkIn, newEmail, newPassword,
  registerUser, routeOnce, signInWithPassword, signOut, signOutInSecondTab, statusOf, waitForMail
} from "./support.mjs";

// The links that confirm an address, opened by whoever created the account and by whoever has only the address.

let token;
let app;
let confirmApp;

test.beforeAll(async ({ playwright }) => {
  const request = await playwright.request.newContext({ baseURL });
  token = await adminToken(request);
  app = await createApplication(request, token, { magicLink: true });
  confirmApp = await createApplication(request, token, { confirmEmail: true });
  await request.dispose();
});

const field = page => page.getByRole("textbox", { name: "Contraseña", exact: true });
const confirm = page => page.getByRole("button", { name: "Confirmar correo", exact: true });
const other = page => page.getByRole("button", { name: "No la recuerdo, o no creé esta cuenta" });
const problem = page => page.locator("#current-password-problem");
const canSignIn = async (request, { email, password }, { code } = app) =>
  (await call(request, "POST", "/api/auth/login", { data: { email, password, applicationCode: code } })).ok;

/** What the server answers when what it got proves nothing, or cannot. */
const proofRequired = { status: 409, json: { success: false, errorCode: "ACCOUNT_PROOF_REQUIRED", message: "In English." } };

async function openConfirmation(page, { email }) {
  const link = linkIn(await waitForMail(email, "Email confirmation"));
  await page.goto(link);
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Confirma tu correo");
  return link;
}

test("whoever created the account writes its password, as many times as it takes", async ({ page, request }) => {
  const person = await registerUser(request, confirmApp.code);
  await openConfirmation(page, person);

  await expect(page.locator("#confirm-detail")).toHaveText(`Confirmar la dirección ${person.email}.`);
  await expect(page.locator("#proof-hint")).toHaveText("Escribe la contraseña que elegiste al crear la cuenta.");
  await expect(page.locator("#proof-warning")).toBeHidden();
  await expect(field(page)).toBeFocused();
  await expectAccessible(page);
  await confirm(page).click();
  await expect(problem(page)).toHaveText("Escribe tu contraseña.");
  for (let attempt = 0; attempt < 3; attempt++) {
    await field(page).fill(newPassword());
    await confirm(page).click();
    await expect(problem(page)).toHaveText("Esa no es la contraseña de esta cuenta. Escríbela otra vez o elige una nueva.");
    await expect(field(page)).toBeFocused();
    await expect(field(page)).toHaveAttribute("aria-invalid", "true");
    await expect(field(page)).toHaveAccessibleDescription(/^Esa no es la contraseña de esta cuenta\./);
  }
  await expect(statusOf(page)).toBeEmpty();
  await expectAccessible(page);

  await confirmWithPassword(page, person.password);

  await expect(statusOf(page)).toHaveText("Tu correo quedó confirmado. Ya puedes iniciar sesión.");
  await expect(page.locator("#confirm-form")).toBeHidden();
  await expectAccessible(page);
  expect(await canSignIn(request, person, confirmApp)).toBe(true);
});

test("whoever only has the address makes the account theirs with the same link, with the keyboard, and goes on where they were", async ({ page, request }) => {
  const stranger = await registerUser(request, confirmApp.code, { fullName: "No Soy Ana" });
  const client = await createClient(request, token, confirmApp.id);
  await page.route("**/e2e-callback**", route => route.fulfill({ status: 200, contentType: "text/plain", body: "callback" }));
  // They register too, and are answered as anybody else.
  const [typed, chosen] = [newPassword(), newPassword()];
  await page.goto(authorizeUrl(client));
  await page.getByRole("button", { name: "Crear cuenta" }).click();
  await page.getByLabel("Nombre completo").fill("Ana Prueba");
  await page.locator("#register-email").fill(stranger.email);
  await page.locator("#register-password").fill(typed);
  await page.locator("#register-confirm").fill(typed);
  await page.getByRole("button", { name: "Crear cuenta", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Revisa tu correo" })).toBeVisible();

  await openConfirmation(page, stranger);
  await page.keyboard.type(typed);
  await page.keyboard.press("Enter");
  await expect(problem(page)).toContainText("Esa no es la contraseña de esta cuenta.");
  for (const next of ["Mostrar contraseña", "Confirmar correo", "No la recuerdo, o no creé esta cuenta"]) {
    await page.keyboard.press("Tab");
    await expect(page.getByRole("button", { name: next }).filter({ visible: true })).toBeFocused();
  }
  await page.keyboard.press("Enter");

  await expect(page.locator("#new-password")).toBeFocused();
  await expect(page.locator("#new-password")).toHaveAccessibleDescription(
    "Elige una contraseña y la cuenta será sólo tuya. Si alguien la creó con tu correo, dejará de poder entrar. " +
    "Si la creaste tú y entras con otro servicio o con una passkey, inicia sesión primero: al elegir una contraseña dejarán de servir.");
  await expect(page.locator("#account-email")).toHaveValue(stranger.email);
  await expect(page.locator("#password-form")).not.toContainText(stranger.fullName);
  await expectAccessible(page);
  // The rules of the page let it through, and those of the server do not.
  for (const password of ["Password1", chosen]) {
    await page.locator("#new-password").fill(password);
    await page.keyboard.press("Tab");
    await page.keyboard.press("Tab");
    await expect(page.locator("#confirm-password")).toBeFocused();
    await page.keyboard.type(password);
    await page.keyboard.press("Enter");
    if (password === chosen) break;
    await expect(statusOf(page)).toContainText("Esa contraseña no es segura");
    expect(await canSignIn(request, stranger, confirmApp)).toBe(false);
  }

  await page.waitForURL(url => url.pathname === "/e2e-callback");
  expect(new URL(page.url()).searchParams.get("code")).toBeTruthy();
  expect([await canSignIn(request, stranger, confirmApp), await canSignIn(request, { email: stranger.email, password: chosen }, confirmApp)]).toEqual([false, true]);
});

test("whoever remembers the password after all goes back to write it", async ({ page, request }) => {
  const person = await registerUser(request, app.code);
  await openConfirmation(page, person);
  await other(page).click();
  await page.locator("#new-password").fill(newPassword());

  await page.getByRole("button", { name: "Volver y escribir la que tengo" }).click();

  await expect(field(page)).toBeFocused();
  await confirmWithPassword(page, person.password);
  await expect(statusOf(page)).toHaveText("Tu correo quedó confirmado. Ya puedes iniciar sesión.");
  expect(await canSignIn(request, person)).toBe(true);
});

test("an account without a password is said to have none only once the link was good, and gets one", async ({ page, request }) => {
  const person = await registerUser(request, app.code);
  await routeOnce(page, "**/api/auth/confirm-email", route => route.fulfill(proofRequired));
  await openConfirmation(page, person);

  await confirmWithPassword(page, newPassword());

  await expect(page.locator("#password-detail p")).toHaveText([
    "Esta cuenta no tiene contraseña. Si la creaste tú y entras con otro servicio o con una passkey, inicia sesión en este navegador y abre otra vez el enlace del correo.",
    "Si no, elige una y la cuenta será sólo tuya: si alguien la creó con tu correo, dejará de poder entrar."
  ]);
  await expect(page.getByRole("button", { name: "Volver y escribir la que tengo" })).toBeHidden();
  await expectAccessible(page);
  const password = newPassword();
  await page.locator("#new-password").fill(password);
  await page.locator("#confirm-password").fill(password);
  await page.getByRole("button", { name: "Guardar y confirmar correo" }).click();
  await expect(statusOf(page)).toHaveText("Tu correo quedó confirmado. Ya puedes iniciar sesión.");
  expect(await canSignIn(request, { ...person, password })).toBe(true);
});

test("whoever is signed in to the account only presses the button, unless the session ended meanwhile", async ({ page, request }) => {
  const person = await registerUser(request, app.code);
  await signInWithPassword(page, person, `/login?application=${app.code}&return_url=/portal`);
  await expectPortal(page);
  await openConfirmation(page, person);
  await expect(page.locator("#proof")).toBeHidden();
  await expect(other(page)).toBeHidden();
  await expect(confirm(page)).toBeFocused();
  await expectAccessible(page);
  await signOutInSecondTab(page);

  await confirm(page).click();
  await expect(statusOf(page)).toHaveText("Tu sesión terminó.");
  await expect(field(page)).toBeFocused();
  await expectAccessible(page);

  const another = await registerUser(request, app.code);
  await signInWithPassword(page, another, `/login?application=${app.code}&return_url=/portal`);
  await expectPortal(page);
  await openConfirmation(page, another);
  await confirm(page).click();
  await expect(statusOf(page)).toHaveText("Tu correo quedó confirmado. Ya puedes iniciar sesión.");
});

test("the sign-in of somebody else says nothing of the account", async ({ page, request }) => {
  const [person, somebody] = [await registerUser(request, app.code), await registerUser(request, app.code)];
  await signInWithPassword(page, somebody, `/login?application=${app.code}&return_url=/portal`);
  await expectPortal(page);

  await openConfirmation(page, person);

  await expect(field(page)).toBeVisible();
  await confirmWithPassword(page, person.password);
  await expect(statusOf(page)).toHaveText("Tu correo quedó confirmado. Ya puedes iniciar sesión.");
});

test("too many attempts are said to be so, and the link is not taken for a bad one", async ({ page, request }) => {
  const person = await registerUser(request, app.code);
  await routeOnce(page, "**/api/auth/confirm-email", route => route.fulfill({ status: 429, json: { message: "In English." } }));
  const link = await openConfirmation(page, person);

  await confirmWithPassword(page, person.password);
  await expect(statusOf(page)).toHaveText("Demasiados intentos. Inténtalo más tarde: el enlace del correo sigue sirviendo.");
  await confirm(page).click();
  await expect(statusOf(page)).toHaveText("Tu correo quedó confirmado. Ya puedes iniciar sesión.");
  // Once used, the very same link does not serve to choose a password either.
  await page.goto(link);
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Confirma tu correo");
  await other(page).click();
  const chosen = newPassword();
  await page.locator("#new-password").fill(chosen);
  await page.locator("#confirm-password").fill(chosen);
  await page.getByRole("button", { name: "Guardar y confirmar correo" }).click();
  await expect(statusOf(page)).toHaveText("El enlace no es válido, expiró o ya se usó. Pide uno nuevo.");
  expect(await canSignIn(request, { ...person, password: chosen })).toBe(false);
  expect(await canSignIn(request, person)).toBe(true);
});

/** Sends the form twice before the first answer comes, and says how many requests that was. */
async function submitTwice(page, form, address) {
  let requests = 0;
  await page.route(address, route => {
    requests++;
    return route.continue();
  });
  await page.locator(form).evaluate(element => { element.requestSubmit(); element.requestSubmit(); });
  return () => requests;
}

test("pressing twice sends once, and nothing that was typed stays in the page", async ({ page, request }) => {
  const [person, taken, forgetful] = [await registerUser(request, app.code), await registerUser(request, app.code), await registerUser(request, app.code)];
  const typed = () => page.locator("input[type=password]").evaluateAll(fields => fields.map(field => field.value).join(""));

  await openConfirmation(page, person);
  await field(page).fill(person.password);
  let requests = await submitTwice(page, "#confirm-form", "**/api/auth/confirm-email");
  await expect(statusOf(page)).toHaveText("Tu correo quedó confirmado. Ya puedes iniciar sesión.");
  expect([requests(), await typed()]).toEqual([1, ""]);

  await openConfirmation(page, taken);
  await other(page).click();
  const chosen = newPassword();
  await page.locator("#new-password").fill(chosen);
  await page.locator("#confirm-password").fill(chosen);
  requests = await submitTwice(page, "#password-form", "**/api/auth/confirm-email");
  await expect(statusOf(page)).toHaveText("Tu correo quedó confirmado. Ya puedes iniciar sesión.");
  expect([requests(), await typed()]).toEqual([1, ""]);

  await call(request, "POST", "/api/auth/forgot-password", { data: { email: forgetful.email, applicationCode: app.code } });
  await page.goto(linkIn(await waitForMail(forgetful.email, "Password reset")));
  await page.locator("#new-password").fill(chosen);
  await page.locator("#confirm-password").fill(chosen);
  requests = await submitTwice(page, "#password-form", "**/api/auth/reset-password");
  await expect(statusOf(page)).toHaveText("Tu contraseña se cambió. Ya puedes iniciar sesión con ella.");
  expect([requests(), await typed()]).toEqual([1, ""]);
});

test("whoever enters with their organization, and finds an account that they did not create, is told how to make it theirs", async ({ page, request }) => {
  const federated = await createApplication(request, token, { password: false });
  const [stranger, another] = [await registerUser(request, app.code), await registerUser(request, app.code)];
  let hasProvider = true;
  await page.route("**/ui-api/session/login-options?*", async route => {
    const response = await route.fetch();
    const answer = await response.json();
    await route.fulfill({ response, json: { ...answer, data: { ...answer.data, federationAvailable: hasProvider } } });
  });
  // How the answer of the provider comes back.
  await page.goto(`/login?application=${federated.code}&return_url=/portal&federation_error=ACCOUNT_LINKING_REQUIRED`);
  await expect(statusOf(page)).toHaveText("Ya existe una cuenta con este correo. Si es tuya, inicia sesión con ella y vincula tu organización desde tu portal. " +
    "Si ahí no aparece, o no la creaste tú, usa «¿Olvidaste tu contraseña?» para que sea sólo tuya, y vuelve a entrar con tu organización.");
  await expectAccessible(page);

  await page.getByRole("button", { name: "¿Olvidaste tu contraseña?" }).click();
  await page.locator("#forgot-email").fill(stranger.email);
  await page.getByRole("button", { name: "Enviar enlace" }).click();
  await expect(statusOf(page)).toHaveText("Si puedes recuperar la cuenta de ese correo, te enviamos un mensaje para que sea sólo tuya. Abre su enlace en este navegador para continuar aquí.");

  await page.goto(linkIn(await waitForMail(stranger.email, "Password reset")));
  await choosePassword(page, newPassword());
  await expect(statusOf(page)).toHaveText(`Tu contraseña quedó guardada y tu correo, confirmado. Para entrar en Aplicación ${federated.code} no la necesitas: continúa y entra con tu organización.`);
  await expect(page.getByRole("link", { name: "Continuar", exact: true })).toHaveAttribute("href", `/login?application=${federated.code}&return_url=%2Fportal`);
  expect(await canSignIn(request, stranger)).toBe(false);

  // Where there are only passkeys it does not name an organization.
  hasProvider = false;
  await call(request, "POST", "/api/auth/forgot-password", { data: { email: another.email, applicationCode: federated.code } });
  await page.goto(linkIn(await waitForMail(another.email, "Password reset")));
  await choosePassword(page, newPassword());
  await expect(statusOf(page)).toHaveText(`Tu contraseña quedó guardada y tu correo, confirmado. Para entrar en Aplicación ${federated.code} no la necesitas: continúa.`);
});

/** The link that confirms the change, asked for from the portal, with nobody signed in any more. */
async function askForChange(page, request) {
  const person = await registerUser(request, app.code);
  const address = newEmail("changed");
  await signInWithPassword(page, person, `/login?application=${app.code}&return_url=/portal`);
  await expectPortal(page);
  await page.getByRole("link", { name: "Cuenta" }).click();
  await page.locator("#new-email").fill(address);
  await page.getByRole("button", { name: "Cambiar correo" }).click();
  await page.locator("#reauth-password").fill(person.password);
  await page.getByRole("button", { name: "Confirmar", exact: true }).click();
  const link = linkIn(await waitForMail(address, "Email change confirmation"));
  await signOut(page);
  return { person, address, link };
}

test("a change of address opened without the session asks for the password of the account and warns whoever did not ask", async ({ page, request }) => {
  const { person, address, link } = await askForChange(page, request);
  await page.goto(link);

  await expect(page.locator("#confirm-detail")).toHaveText(`Usar ${address} como el correo de tu cuenta.`);
  await expect(page.locator("#proof-hint")).toHaveText("Escribe la contraseña de tu cuenta. Si entras sin contraseña, inicia sesión en este navegador y abre otra vez el enlace.");
  await expect(page.locator("#proof-warning")).toHaveText("Si no pediste este cambio, cierra esta página: alguien intentó usar tu correo en su cuenta.");
  await expect(other(page)).toBeHidden();
  await expect(field(page)).toBeFocused();
  await expectAccessible(page);
  await page.keyboard.type(newPassword());
  await page.keyboard.press("Enter");
  await expect(problem(page)).toHaveText("Esa no es la contraseña de tu cuenta. Escríbela otra vez.");
  await expect(field(page)).toBeFocused();
  await expectAccessible(page);
  await routeOnce(page, "**/api/auth/email-change/confirm", route => route.fulfill({ status: 400, json: { success: false, errorCode: "ACCOUNT_LOCKED", message: "In English." } }));
  await field(page).fill(person.password);
  await page.keyboard.press("Enter");
  await expect(statusOf(page)).toHaveText("Tu cuenta está bloqueada temporalmente por varios intentos fallidos. Inténtalo más tarde.");
  await page.keyboard.press("Enter");

  await expect(statusOf(page)).toHaveText("Tu cuenta ahora usa el correo nuevo. Úsalo para iniciar sesión.");
  expect([await canSignIn(request, person), await canSignIn(request, { ...person, email: address })]).toEqual([false, true]);
});

test("a change of address of an account without a password asks to sign in first", async ({ page, request }) => {
  const { link } = await askForChange(page, request);
  await routeOnce(page, "**/api/auth/email-change/confirm", route => route.fulfill(proofRequired));
  await page.goto(link);

  await field(page).fill(newPassword());
  await page.getByRole("button", { name: "Confirmar cambio" }).click();

  await expect(statusOf(page)).toHaveText("Tu cuenta no tiene contraseña. Inicia sesión en este navegador y abre otra vez el enlace del correo.");
  await expect(page.locator("#confirm-form")).toBeHidden();
  await expect(page.getByRole("link", { name: "Iniciar sesión" })).toHaveAttribute("href", "/login");
  await expectAccessible(page);
});

test("whoever asks for the link of an internal application without having confirmed the address chooses a password, and goes on", async ({ page, request }) => {
  const stranger = await registerUser(request, app.code);
  const address = `/login?application=${app.code}&return_url=${encodeURIComponent("/portal#security")}`;
  await page.goto(address);
  await page.locator("#email").fill(stranger.email);
  await page.getByRole("button", { name: "Envíame un enlace de acceso" }).click();
  await expect(statusOf(page)).toContainText("te enviamos un enlace");

  const mail = await waitForMail(stranger.email, "Password reset");
  expect(mail.subject).toBe("Elige una contraseña para confirmar tu correo - AuthCenter");
  await page.goto(linkIn(mail));
  const password = newPassword();
  await choosePassword(page, password);
  await expect(statusOf(page)).toHaveText("Tu contraseña quedó guardada. Ya puedes iniciar sesión con ella.");
  await page.getByRole("link", { name: "Continuar e iniciar sesión" }).click();
  await page.locator("#email").fill(stranger.email);
  await page.locator("#password").fill(password);
  await page.getByRole("button", { name: "Continuar", exact: true }).click();
  await expect(page).toHaveURL(`${baseURL}/portal#security`);
  expect(await canSignIn(request, stranger)).toBe(false);
});

test("in an internal application without passwords, the page says that the password is not for entering", async ({ page, request }) => {
  const linkOnly = await createApplication(request, token, { magicLink: true, password: false });
  const stranger = await registerUser(request, app.code);
  const login = await call(request, "POST", "/api/auth/login", { data: { email: stranger.email, password: stranger.password, applicationCode: app.code } });
  await call(request, "POST", `/api/users/${login.data.user.id}/applications/${linkOnly.id}`, { token });
  await call(request, "POST", "/api/auth/magic-link/request", { data: { email: stranger.email, applicationCode: linkOnly.code } });

  await page.goto(linkIn(await waitForMail(stranger.email, "Password reset")));
  await choosePassword(page, newPassword());

  await expect(statusOf(page)).toHaveText(`Tu contraseña quedó guardada y tu correo, confirmado. Para entrar en Aplicación ${linkOnly.code} no la necesitas: vuelve a abrirla y pide otra vez el enlace.`);
});
