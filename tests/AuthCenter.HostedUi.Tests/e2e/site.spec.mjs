import { execFile } from "node:child_process";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import path from "node:path";
import { promisify } from "node:util";
import AxeBuilder from "@axe-core/playwright";
import { expect, test } from "@playwright/test";
import { baseURL } from "./support.mjs";

// The public site: the landing page, the developers' page, and the packages installed with the very
// commands and files the developers' page shows.

const run = promisify(execFile);
const pages = [{ path: "/", title: "La puerta principal de todas tus aplicaciones" }, { path: "/desarrolladores", title: "Conecta tu aplicación a AuthCenter" }];

for (const { path: url, title } of pages) {
  test(`${url} is accessible and fits every width`, async ({ page }) => {
    const problems = [];
    page.on("console", message => { if (message.type() === "error") problems.push(message.text()); });
    page.on("response", response => { if (response.status() >= 400) problems.push(`${response.status()} ${response.url()}`); });
    for (const width of [320, 390, 768, 1440]) {
      await page.setViewportSize({ width, height: 900 });
      await page.goto(url);
      await expect(page.getByRole("heading", { level: 1, name: title })).toBeVisible();
      expect(await page.evaluate(() => document.documentElement.scrollWidth - innerWidth), `horizontal scroll at ${width}px`).toBeLessThanOrEqual(0);
      const { violations } = await new AxeBuilder({ page }).options({ rules: { "target-size": { enabled: true } } }).analyze();
      expect(violations.map(violation => `${width}px · ${violation.id}: ${violation.nodes.map(node => node.target.join(" ")).join(", ")}`)).toEqual([]);
    }
    expect(problems).toEqual([]);
  });
}

test("one sign-in opens every door and one sign-out closes them", async ({ page }) => {
  await page.goto("/");
  const status = page.locator("#doors-status");
  const leaf = page.locator(".leaf").last();
  const closed = await leaf.evaluate(element => getComputedStyle(element).transform);

  await page.getByRole("button", { name: "Iniciar sesión una vez" }).click();
  await expect(status).toHaveText("Una sesión, y todas abiertas.");
  await expect.poll(() => leaf.evaluate(element => getComputedStyle(element).transform)).not.toBe(closed);

  await page.getByRole("button", { name: "Cerrar sesión" }).click();
  await expect(status).toHaveText("Una sesión cerrada, y todas cerradas.");
  await expect.poll(() => leaf.evaluate(element => getComputedStyle(element).transform)).toBe(closed);
});

test("the landing page leads to the sign-in, the developers and the mailbox", async ({ page }) => {
  await page.goto("/");
  await expect(page.getByRole("link", { name: "Hablemos" })).toHaveAttribute("href", /^mailto:hola@eduardocorona\.org\?subject=/);
  await page.getByRole("link", { name: "Ver cómo se integra" }).click();
  await expect(page).toHaveURL("/desarrolladores");
  await page.getByRole("navigation", { name: "Principal" }).getByRole("link", { name: "Iniciar sesión" }).click();
  await expect(page.locator("#login-form")).toBeVisible();
});

test("a command is copied exactly, or left selected when the browser refuses", async ({ page, context }) => {
  await context.grantPermissions(["clipboard-read", "clipboard-write"]);
  await page.goto("/desarrolladores");
  const command = await page.locator("#dotnet-install").textContent();
  await page.getByRole("button", { name: "Copiar: Instalar en .NET" }).click();
  await expect(page.getByRole("button", { name: "Copiado: Instalar en .NET" })).toBeVisible();
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(command);

  await page.evaluate(() => { navigator.clipboard.writeText = () => Promise.reject(new Error("denied")); });
  await page.getByRole("button", { name: "Copiar: Instalar en TypeScript" }).click();
  await expect(page.getByRole("button", { name: "Seleccionado: Instalar en TypeScript" })).toBeVisible();
  expect(await page.evaluate(() => getSelection().toString())).toBe(await page.locator("#npm-install").textContent());
});

test("without JavaScript the content stays and no button is dead", async ({ browser }) => {
  const context = await browser.newContext({ baseURL, javaScriptEnabled: false });
  const page = await context.newPage();
  await page.goto("/");
  await expect(page.getByRole("heading", { level: 1 })).toBeVisible();
  await expect(page.locator("button:visible")).toHaveCount(0);
  await page.goto("/desarrolladores");
  await expect(page.locator("#dotnet-install")).toBeVisible();
  await expect(page.locator("button:visible")).toHaveCount(0);
  await context.close();
});

test("the commands of the page install both packages, and its code compiles", async ({ page }) => {
  test.setTimeout(180_000);
  await page.goto("/desarrolladores");
  const text = id => page.locator(`#${id}`).textContent();
  const here = value => value.replaceAll("https://authcenter.info/sdk", `${baseURL}/sdk`);
  const directory = await mkdtemp(path.join(tmpdir(), "authcenter-sdk-"));
  try {
    const web = path.join(directory, "web");
    const options = { cwd: web, env: { ...process.env, NUGET_PACKAGES: path.join(directory, "packages"), DOTNET_CLI_TELEMETRY_OPTOUT: "1" } };
    await run("dotnet", ["new", "web", "--output", web, "--no-restore"]);
    // The test server has no TLS, which NuGet only accepts when told so.
    await writeFile(path.join(web, "nuget.config"), here(await text("nuget-config")).replace(/(key="authcenter" value="http:[^"]*")/, '$1 allowInsecureConnections="true"'));
    const [command, ...parameters] = (await text("dotnet-install")).split(" ");
    await run(command, parameters, options);
    for (const id of ["dotnet-program", "dotnet-api"]) {
      await writeFile(path.join(web, "Program.cs"), await text(id));
      await run("dotnet", ["build", "--nologo"], options);
    }

    await writeFile(path.join(directory, "package.json"), JSON.stringify({ private: true, type: "module" }));
    const [npm, ...npmParameters] = here(await text("npm-install")).split(" ");
    await run(npm, npmParameters, { cwd: directory });
    const { stdout } = await run("node", ["--input-type=module", "--eval", 'import { AuthCenterClient } from "@authcenter/client"; console.log(typeof AuthCenterClient);'], { cwd: directory });
    expect(stdout.trim()).toBe("function");
  } finally {
    await rm(directory, { recursive: true, force: true });
  }
});
