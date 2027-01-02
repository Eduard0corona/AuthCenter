import { execFile } from "node:child_process";
import { mkdir, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import path from "node:path";
import { promisify } from "node:util";
import AxeBuilder from "@axe-core/playwright";
import { expect, test } from "@playwright/test";
import { baseURL } from "./support.mjs";

// The public site with self-service on: the landing page, the developers' page, the guide for organizations, the legal texts, and the packages installed with the very
// commands and files the developers' page shows.

const run = promisify(execFile);
const pages = [{ path: "/", title: "La puerta principal de todas tus aplicaciones" }, { path: "/desarrolladores", title: "Conecta tu aplicación a AuthCenter" }, { path: "/guia-empresas", title: "Guía para empresas" }, { path: "/terminos", title: "Términos del servicio de AuthCenter" }, { path: "/tratamiento-de-datos", title: "Condiciones de tratamiento de datos de AuthCenter" }];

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

  await page.getByRole("button", { name: "Ver qué pasa al iniciar sesión" }).click();
  await expect(status).toHaveText("Una sesión, y todas abiertas.");
  await expect.poll(() => leaf.evaluate(element => getComputedStyle(element).transform)).not.toBe(closed);

  await page.getByRole("button", { name: "Ver qué pasa al cerrarla" }).click();
  await expect(status).toHaveText("Sin sesión, para abrir cualquiera hay que identificarse otra vez.");
  await expect.poll(() => leaf.evaluate(element => getComputedStyle(element).transform)).toBe(closed);
});

test("high contrast, a phone and a larger text size lose nothing of the landing page", async ({ page }) => {
  await page.emulateMedia({ forcedColors: "active" });
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto("/");
  await expect(page.locator(".leaf").first()).not.toHaveCSS("border-top-width", "0px");
  const labels = await page.locator(".compare tbody tr").first().locator("td").evaluateAll(cells => cells.map(cell => getComputedStyle(cell, "::before").content));
  expect(labels[0]).toContain("Por su cuenta:");
  expect(labels[1]).toContain("Con AuthCenter:");

  await page.evaluate(() => { document.documentElement.style.fontSize = "27px"; });
  for (const text of await page.locator("h1, .sign:visible").all()) {
    expect(await text.evaluate(element => element.scrollWidth - element.clientWidth), "cut by a larger text size").toBeLessThanOrEqual(0);
  }
});

test("the landing page leads to the sign-in, the developers and the mailbox", async ({ page }) => {
  await page.goto("/");
  await expect(page.getByRole("link", { name: "Hablemos" })).toHaveAttribute("href", /^mailto:hola@eduardocorona\.org\?subject=/);
  // axe cannot tell the text of a button from its background when both have the same colour.
  const { color, backgroundColor } = await page.getByRole("link", { name: "Hablemos" }).evaluate(link => { const { color, backgroundColor } = getComputedStyle(link); return { color, backgroundColor }; });
  expect(color).not.toBe(backgroundColor);
  await page.getByRole("link", { name: "Ver cómo se integra" }).click();
  await expect(page).toHaveURL("/desarrolladores");
  await page.getByRole("navigation", { name: "Principal" }).getByRole("link", { name: "Iniciar sesión" }).click();
  await expect(page.locator("#login-form")).toBeVisible();
});

test("the landing page and the guide take a company straight to creating its account", async ({ page }) => {
  for (const path of ["/", "/guia-empresas"]) {
    await page.goto(path);
    await page.getByRole("link", { name: "Crear cuenta de empresa" }).first().click();
    await expect(page.getByRole("heading", { name: "Crea tu cuenta" }), path).toBeVisible();
    await expect(page.locator("#register-description")).toHaveText("Con esta cuenta entrarás a AuthCenter para empresas.");
  }
  // Whoever already has an account signs in from there, and goes on to the panel all the same.
  await page.getByRole("button", { name: "Ya tengo cuenta" }).click();
  await expect(page.locator("#login-form")).toBeVisible();
  await expect(page).toHaveURL(url => url.searchParams.get("return_url") === "/empresas/");

  await page.goto("/");
  await page.getByRole("navigation", { name: "Principal" }).getByRole("link", { name: "Empresas" }).click();
  await expect(page).toHaveURL("/guia-empresas");
});

test("every link inside the site leads somewhere", async ({ page }) => {
  const links = new Set();
  for (const { path: url } of pages) {
    await page.goto(url);
    for (const link of await page.locator("a[href]").evaluateAll(anchors => anchors.map(anchor => anchor.href))) if (link.startsWith(`${baseURL}/`)) links.add(link);
  }
  expect(links.size).toBeGreaterThan(pages.length);
  for (const link of links) {
    const { pathname, hash } = new URL(link);
    expect((await page.request.get(pathname)).status(), link).toBe(200);
    if (hash) {
      await page.goto(pathname);
      await expect(page.locator(hash), link).toHaveCount(1);
    }
  }
});

test("a command is copied exactly, or left selected when the browser refuses", async ({ page, context }) => {
  await context.grantPermissions(["clipboard-read", "clipboard-write"]);
  await page.goto("/desarrolladores");
  const command = await page.locator("#dotnet-install").textContent();
  const status = page.getByRole("status");
  const copyDotnet = page.getByRole("button", { name: "Copiar: Instalar en .NET" });
  await copyDotnet.click();
  await expect(copyDotnet).toHaveText("Copiado");
  await expect(status).toHaveText("Copiado: Instalar en .NET");
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(command);

  await page.evaluate(() => { navigator.clipboard.writeText = () => Promise.reject(new Error("denied")); });
  const copyTypeScript = page.getByRole("button", { name: "Copiar: Instalar en TypeScript" });
  await copyTypeScript.click();
  await expect(copyTypeScript).toHaveText("Seleccionado");
  await expect(status).toHaveText("Seleccionado: Instalar en TypeScript");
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
  await page.goto("/guia-empresas");
  await expect(page.getByText("authcenter-domain-verification=").first()).toBeVisible();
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
    // Caches of its own: the user's would hand over a package this server no longer serves.
    const env = {
      ...process.env,
      NUGET_PACKAGES: path.join(directory, "packages"),
      NUGET_HTTP_CACHE_PATH: path.join(directory, "nuget-cache"),
      npm_config_cache: path.join(directory, "npm-cache"),
      DOTNET_CLI_TELEMETRY_OPTOUT: "1"
    };
    const options = { cwd: web, env };
    await run("dotnet", ["new", "web", "--output", web, "--no-restore"]);
    // The test server has no TLS, which NuGet only accepts when told so.
    await writeFile(path.join(web, "nuget.config"), here(await text("nuget-config")).replace(/(key="authcenter" value="http:[^"]*")/, '$1 allowInsecureConnections="true"'));
    const [command, ...parameters] = (await text("dotnet-install")).split(" ");
    await run(command, parameters, options);
    for (const id of ["dotnet-program", "dotnet-api"]) {
      await writeFile(path.join(web, "Program.cs"), await text(id));
      await run("dotnet", ["build", "--nologo"], options);
    }
    // NuGet asks every source about every package: ours must not break the solution's other commands.
    await run("dotnet", ["list", "package", "--vulnerable"], options);

    // A new TypeScript project, with the page's code in it.
    const browser = path.join(directory, "browser");
    await mkdir(browser);
    await writeFile(path.join(browser, "package.json"), JSON.stringify({ private: true, type: "module" }));
    await writeFile(path.join(browser, ".npmrc"), here(await text("npmrc")));
    // On Windows npm is a script, which only a shell starts.
    const npm = parameters => run("npm", parameters, { cwd: browser, env, shell: process.platform === "win32" });
    await npm((await text("npm-install")).split(" ").slice(1));
    const { devDependencies } = JSON.parse(await readFile(new URL("../../../sdk/typescript/package.json", import.meta.url), "utf8"));
    await npm(["install", "--save-dev", `typescript@${devDependencies.typescript}`]);
    await writeFile(path.join(browser, "client.ts"), await text("ts-client"));
    await writeFile(path.join(browser, "session.ts"), `import { authCenter } from "./client.js";\n${await text("ts-session")}`);
    await npm(["exec", "--", "tsc", "--init"]);
    await npm(["exec", "--", "tsc", "--noEmit"]);
    for (const script of ['import("@authcenter/client").then(client => console.log(typeof client.AuthCenterClient))', 'console.log(typeof require("@authcenter/client").AuthCenterClient)']) {
      const { stdout } = await run("node", ["--input-type=commonjs", "--eval", script], { cwd: browser });
      expect(stdout.trim()).toBe("function");
    }
  } finally {
    await rm(directory, { recursive: true, force: true });
  }
});
