import { devices, expect, test } from "@playwright/test";
import jsQR from "jsqr";
import {
  adminToken, answerOn, approveOn, authorizeUrl, baseURL, createApplication, createClient, expectPortal, linkPhone, openPhone,
  pairingCode, registerUserWithMfa, signInWithPassword, signOut, statusOf, totp
} from "./support.mjs";

// Approving a sign-in from a linked phone: two browsers, the one that signs in and the phone. The
// notification itself needs a real push service: here the phone's page is opened instead.
let application;
let client;

test.beforeAll(async ({ playwright }) => {
  const request = await playwright.request.newContext({ baseURL });
  const token = await adminToken(request);
  application = await createApplication(request, token, { requireMfa: true });
  client = await createClient(request, token, application.id);
  await request.dispose();
});

const loginPath = () => `/login?application=${application.code}&return_url=/portal`;

async function waitingSignIn(page, user, path = loginPath()) {
  await signInWithPassword(page, user, path);
  await expect(page.getByRole("heading", { name: "Aprueba en tu teléfono" })).toBeVisible();
  await expect(page.locator("#phone-number")).toHaveText(/^\d{2}$/);
  return page.locator("#phone-number").textContent();
}

async function typeCode(page, user) {
  await page.locator("#mfa-code").fill(totp(user.secret));
  await page.getByRole("button", { name: "Verificar" }).click();
  await expectPortal(page);
}

async function qrAddress(page) {
  const { data, width, height } = await page.locator("#phone-qr svg").evaluate(async svg => {
    const image = new Image();
    image.src = `data:image/svg+xml;utf8,${encodeURIComponent(new XMLSerializer().serializeToString(svg))}`;
    await image.decode();
    const canvas = Object.assign(document.createElement("canvas"), { width: 600, height: 600 });
    const context = canvas.getContext("2d");
    context.fillStyle = "#fff";
    context.fillRect(0, 0, 600, 600);
    context.drawImage(image, 20, 20, 560, 560);
    const pixels = context.getImageData(0, 0, 600, 600);
    return { data: [...pixels.data], width: pixels.width, height: pixels.height };
  });
  return jsQR(Uint8ClampedArray.from(data), width, height)?.data;
}

test("a phone is linked from the portal with the QR code and unlinked again", async ({ page, request, browser }) => {
  const user = await registerUserWithMfa(request, application.code);
  await signInWithPassword(page, user, loginPath());
  await typeCode(page, user);
  await page.getByRole("link", { name: "Seguridad" }).click();
  await expect(page.locator("#phones-list")).toContainText("No tienes teléfonos vinculados.");
  await page.getByRole("button", { name: "Vincular un teléfono" }).click();
  await page.locator("#reauth-password").fill(user.password);
  await page.getByRole("button", { name: "Confirmar", exact: true }).click();
  await expect(page.locator("#phone-code")).toHaveText(/^[A-Z0-9]{4}-[A-Z0-9]{4}$/);
  const address = new URL(await qrAddress(page));
  expect(address.href).toBe(`${baseURL}/device#code=${(await page.locator("#phone-code").textContent()).replace("-", "")}`);

  const phone = await openPhone(browser);
  await phone.goto(address.pathname + address.hash);
  // The code does not stay in the address bar or the history.
  await expect(phone).toHaveURL(`${baseURL}/device`);
  await phone.getByLabel("Nombre de este teléfono").fill("Teléfono de Ana");
  await phone.getByRole("button", { name: "Vincular este teléfono" }).click();
  await expect(statusOf(phone)).toContainText("Teléfono vinculado.");
  await expect(phone.locator("#idle-account")).toHaveText(user.email);
  await expect(phone.locator("#notifications-off")).toBeHidden();

  // The computer notices by itself.
  await expect(page.locator("#phone-dialog")).toBeHidden();
  await expect(statusOf(page)).toContainText("Teléfono de Ana");
  await expect(page.locator("#phones-list")).toContainText("Teléfono de Ana");

  const portalWarning = page.waitForEvent("dialog").then(async dialog => { await dialog.accept(); return dialog.message(); });
  await page.locator("#phones-list").getByRole("button", { name: "Desvincular" }).click();
  // The passkey the phone created still signs in, which matters if the phone was lost.
  expect(await portalWarning).toContain("passkey");
  await expect(page.locator("#phones-list")).toContainText("No tienes teléfonos vinculados.");
  await signOut(page);
  await signInWithPassword(page, user, loginPath());
  await expect(page.locator("#mfa-code")).toBeVisible();
  await phone.reload();
  await expect(phone.getByRole("heading", { name: "Vincula este teléfono" })).toBeVisible();
});

test("a phone is linked by typing the code", async ({ request, browser }) => {
  const user = await registerUserWithMfa(request, application.code);
  const phone = await openPhone(browser);
  await phone.goto("/device");
  await phone.getByLabel("Código de vinculación").fill("AAAA-AAAA");
  await phone.getByRole("button", { name: "Vincular este teléfono" }).click();
  await expect(statusOf(phone)).toHaveText("El código no es válido o ya expiró. Genera otro en tu portal.");
  const code = await pairingCode(request, user);
  await phone.getByLabel("Código de vinculación").fill(`${code.slice(0, 4)}-${code.slice(4)}`.toLowerCase());
  await phone.getByRole("button", { name: "Vincular este teléfono" }).click();
  await expect(phone.locator("#idle-account")).toHaveText(user.email);
});

test("a phone linked before confirms with the passkey it already holds", async ({ request, browser }) => {
  const user = await registerUserWithMfa(request, application.code);
  const phone = await linkPhone(browser, request, user);
  const warning = phone.waitForEvent("dialog").then(async dialog => { await dialog.accept(); return dialog.message(); });
  await phone.getByRole("button", { name: "Desvincular" }).click();
  expect(await warning).toContain("passkey");
  await expect(statusOf(phone)).toHaveText("Teléfono desvinculado.");
  await phone.goto(`/device#code=${await pairingCode(request, user)}`);
  await phone.getByRole("button", { name: "Vincular este teléfono" }).click();
  await expect(phone.locator("#idle-account")).toHaveText(user.email);
});

test("a phone of one account is not linked to another without unlinking it first", async ({ request, browser, playwright }) => {
  const user = await registerUserWithMfa(request, application.code);
  const phone = await linkPhone(browser, request, user);
  const otherRequest = await playwright.request.newContext({ baseURL });
  const other = await registerUserWithMfa(otherRequest, application.code);
  await phone.goto(`/device#code=${await pairingCode(otherRequest, other)}`);
  await otherRequest.dispose();
  await phone.getByRole("button", { name: "Vincular este teléfono" }).click();
  await expect(statusOf(phone)).toHaveText("Este teléfono está vinculado a otra cuenta. Desvincúlalo primero.");
  await expect(phone.locator("#idle-account")).toHaveText(user.email);
});

test("a phone renews by itself the subscription that no longer works", async ({ request, browser }) => {
  const user = await registerUserWithMfa(request, application.code);
  const phone = await linkPhone(browser, request, user);
  const renewals = [];
  phone.on("request", sent => { if (sent.method() === "PUT") renewals.push(sent.url()); });
  const reopen = async () => {
    await phone.reload();
    await expect(phone.locator("#idle-account")).toHaveText(user.email);
    await phone.waitForLoadState("networkidle");
  };

  await reopen();
  expect(renewals).toHaveLength(0);

  // The server signs with another key: the push service refuses the subscriptions made for the former one.
  await phone.evaluate(() => localStorage.setItem("push", JSON.stringify({ ...JSON.parse(localStorage.getItem("push")), serverKey: [4, 1, 2] })));
  await reopen();
  // It goes out after the service worker is ready, which a slow machine takes longer to do.
  await expect.poll(() => renewals.length).toBe(1);

  // The browser dropped it.
  await phone.evaluate(() => localStorage.removeItem("push"));
  await reopen();
  await expect.poll(() => renewals.length).toBe(2);
});

test("a sign-in is approved on the phone without touching the computer", async ({ page, request, browser }) => {
  const user = await registerUserWithMfa(request, application.code);
  const phone = await linkPhone(browser, request, user);
  const number = await waitingSignIn(page, user);

  await phone.getByRole("button", { name: "Buscar inicios de sesión" }).click();
  await expect(phone.getByRole("heading", { name: "¿Estás iniciando sesión?" })).toBeVisible();
  await expect(phone.locator("#request-application")).toHaveText(`Aplicación ${application.code}`);
  await expect(phone.locator("#request-agent")).toContainText("Chrome");
  // Outside the details of the sign-in, whose own digits may match the number by chance.
  expect(await phone.locator("#request-view").evaluate(view => {
    const copy = view.cloneNode(true);
    copy.querySelectorAll("dd").forEach(detail => detail.remove());
    return copy.textContent;
  })).not.toContain(number);
  await answerOn(phone, number);

  await expect(phone.getByRole("heading", { name: "Inicio de sesión aprobado" })).toBeVisible();
  await expectPortal(page);
});

test("a wrong number can be corrected once and a second one cancels the request", async ({ page, request, browser }) => {
  const user = await registerUserWithMfa(request, application.code);
  const phone = await linkPhone(browser, request, user);
  const wrong = number => number === "10" ? "11" : "10";

  await approveOn(phone, wrong(await waitingSignIn(page, user)));
  await expect(statusOf(phone)).toContainText("Te queda un intento.");
  const number = await page.locator("#phone-number").textContent();
  await answerOn(phone, wrong(number));
  await expect(statusOf(phone)).toContainText("cancelamos la solicitud");
  await expect(statusOf(page)).toContainText("no coincidió");

  await page.getByRole("button", { name: "Enviar otra vez" }).click();
  await expect(page.locator("#phone-number")).toHaveText(/^\d{2}$/);
  const next = await page.locator("#phone-number").textContent();
  await approveOn(phone, wrong(next));
  await expect(statusOf(phone)).toContainText("Te queda un intento.");
  await answerOn(phone, next);
  await expectPortal(page);
});

test("rejecting it on the phone ends the sign-in and pauses the next ones", async ({ page, request, browser }) => {
  const user = await registerUserWithMfa(request, application.code);
  const phone = await linkPhone(browser, request, user);
  await waitingSignIn(page, user);
  await phone.getByRole("button", { name: "Buscar inicios de sesión" }).click();
  await phone.getByRole("button", { name: "No soy yo" }).click();
  await expect(phone.getByRole("heading", { name: "Rechazaste el inicio de sesión" })).toBeVisible();
  await expect(phone.getByRole("link", { name: "Cambiar mi contraseña" })).toBeVisible();

  await expect(page.locator("#login-form")).toBeVisible();
  await expect(statusOf(page)).toHaveText("Rechazaste este inicio de sesión desde tu teléfono.");

  // The owner can still sign in, with a code.
  await signInWithPassword(page, user, loginPath());
  await expect(page.locator("#mfa-code")).toBeVisible();
  await expect(statusOf(page)).toContainText("Usa un código");
  await typeCode(page, user);
});

test("a code can be used instead of waiting", async ({ page, request, browser }) => {
  const user = await registerUserWithMfa(request, application.code);
  const phone = await linkPhone(browser, request, user);
  await waitingSignIn(page, user);
  await page.getByRole("button", { name: "Usar un código" }).click();
  await typeCode(page, user);
  await phone.getByRole("button", { name: "Buscar inicios de sesión" }).click();
  await expect(statusOf(phone)).toHaveText("No hay inicios de sesión esperando tu respuesta.");
});

test("the wait survives a lost connection", async ({ page, request, browser }) => {
  const user = await registerUserWithMfa(request, application.code);
  const phone = await linkPhone(browser, request, user);
  const number = await waitingSignIn(page, user);
  const failed = page.waitForEvent("requestfailed");
  await page.route("**/mfa/approval/status", route => route.abort());
  await failed;
  await expect(page.locator("#phone-number")).toHaveText(number);
  await page.unroute("**/mfa/approval/status");
  await approveOn(phone, number);
  await expectPortal(page);
});

test("an approval that cannot be redeemed leaves a way to continue", async ({ page, request, browser }) => {
  const user = await registerUserWithMfa(request, application.code);
  const phone = await linkPhone(browser, request, user);
  const number = await waitingSignIn(page, user);
  await page.route("**/ui-api/session/mfa", route => route.abort());
  await approveOn(phone, number);
  await expect(statusOf(page)).toContainText("No pudimos conectar con el servidor.");
  await expect(page.locator("#phone-number")).toBeHidden();
  await page.unroute("**/ui-api/session/mfa");
  await page.getByRole("button", { name: "Enviar otra vez" }).click();
  await expect(page.locator("#phone-number")).toHaveText(/^\d{2}$/);
  // Leaving the previous answer finds the new request at once.
  await phone.getByRole("button", { name: "Listo" }).click();
  await answerOn(phone, await page.locator("#phone-number").textContent());
  await expectPortal(page);
});

test("an OpenID Connect request of an application that requires a second factor finishes with the phone", async ({ page, request, browser }) => {
  const user = await registerUserWithMfa(request, application.code);
  const phone = await linkPhone(browser, request, user);
  const number = await waitingSignIn(page, user, authorizeUrl(client));
  const callback = page.waitForRequest(sent => sent.url().startsWith(client.redirectUri));
  await approveOn(phone, number);
  const answer = new URL((await callback).url()).searchParams;
  expect(answer.get("error") ?? "").toBe("");
  expect(answer.get("code")).toBeTruthy();
});

test("an iPhone is told how to install the page and keeps the code in sight", async ({ browser }) => {
  const { defaultBrowserType, ...iPhone } = devices["iPhone 15"];
  const phone = await openPhone(browser, iPhone);
  await phone.goto("/device#code=ABCDEFGH");
  await expect(phone.getByRole("heading", { name: "Agrega AuthCenter a tu pantalla de inicio" })).toBeVisible();
  await expect(phone.locator("#install-code")).toHaveText("ABCD-EFGH");
  await expect(phone.locator("#link-view")).toBeHidden();
});
