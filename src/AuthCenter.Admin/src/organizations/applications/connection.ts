import type { ApplicationAddressProblem, ApplicationType, OrganizationApplication } from "../../api/types";
import { withBrowserHost } from "./applications";

/** The addresses of a connection as they are written: one per line. */
export interface AddressTexts {
  redirectUris: string;
  postLogoutRedirectUris: string;
  allowedOrigins: string;
  backchannelLogoutUri: string;
}

export type AddressProblems = Partial<Record<keyof AddressTexts, string>>;

/** In the order of the page. */
export const ADDRESS_FIELDS = ["redirectUris", "postLogoutRedirectUris", "allowedOrigins", "backchannelLogoutUri"] as const;

const MAX_ADDRESSES = 20;
const MAX_URL_LENGTH = 200;

export function addressTexts(application: OrganizationApplication): AddressTexts {
  return {
    redirectUris: application.redirectUris.join("\n"),
    postLogoutRedirectUris: application.postLogoutRedirectUris.join("\n"),
    allowedOrigins: application.allowedOrigins.join("\n"),
    backchannelLogoutUri: application.backchannelLogoutUri ?? ""
  };
}

function addressList(text: string): string[] {
  return [...new Set(text.split("\n").map((line) => line.trim()).filter(Boolean))];
}

/** What is sent of what is written, right or not yet. The sites go as the server stores them: nothing but their origin. */
export function connectionRequest(texts: AddressTexts) {
  return {
    redirectUris: addressList(texts.redirectUris),
    postLogoutRedirectUris: addressList(texts.postLogoutRedirectUris),
    allowedOrigins: [...new Set(addressList(texts.allowedOrigins).map(siteOf))],
    backchannelLogoutUri: texts.backchannelLogoutUri.trim() || null
  };
}

function siteOf(address: string): string {
  if (!URL.canParse(address)) return address;
  const { origin, pathname, search, hash } = new URL(address);
  return pathname === "/" && !search && !hash ? origin : address;
}

const ON_THE_COMPUTER = /^(localhost|127(\.\d+){3}|\[::1\])$/;
const isOnTheComputer = (address: string) => URL.canParse(address) && ON_THE_COMPUTER.test(new URL(address).hostname);

/** Why an address would be refused; to be read after it. */
export function addressProblem(address: string): string | null {
  if (!/^https?:\/\//i.test(address)) return "debe empezar por https://. Sólo localhost puede usar http://.";
  if (/\s/.test(address)) return "tiene un espacio en medio.";
  if (!URL.canParse(address)) return "no está bien escrita.";
  const url = new URL(address);
  if (url.protocol === "http:" && !ON_THE_COMPUTER.test(url.hostname)) return "debe empezar por https://. Sólo localhost puede usar http://.";
  if (address.includes("#")) return "no puede llevar # ni lo que va detrás.";
  if (url.username || url.password) return "no puede llevar usuario ni contraseña.";
  return null;
}

const PUBLIC_EXAMPLE = "Donde la abre la gente, como https://tienda.acme.com.";

/** Each type with an address that its library works at: the cookies of the .NET one need HTTPS, also on localhost. */
export function urlHelp(type: ApplicationType | null): string {
  if (!type) return PUBLIC_EXAMPLE;
  return `${PUBLIC_EXAMPLE} Para probarla en tu equipo, donde arranca ahí, como ${type === "Web" ? "https://localhost:7001" : "http://localhost:5173"}.`;
}

/** The same of the address of a new application, as a sentence. */
export function urlProblem(address: string): string | null {
  const problem = address ? addressProblem(address) : "escribe la dirección de tu aplicación.";
  if (problem) return problem.charAt(0).toUpperCase() + problem.slice(1);
  return new URL(address).href.length > MAX_URL_LENGTH ? `Puede tener ${MAX_URL_LENGTH} caracteres como máximo.` : null;
}

function originProblem(address: string): string | null {
  const problem = addressProblem(address);
  if (problem) return problem;
  const { origin, pathname, search } = new URL(address);
  return pathname === "/" && !search ? null : `sobra lo que va detrás de ${origin}.`;
}

/** AuthCenter calls this one itself, so it is not on localhost and always has HTTPS. The server also knows the less common private networks. */
function noticeProblem(address: string): string | null {
  const problem = addressProblem(address);
  if (problem) return problem;
  const host = new URL(address).hostname.replace(/\.$/, "");
  const isPrivate = /^(0|10|127|169\.254|192\.168|172\.(1[6-9]|2\d|3[01]))\./.test(host) && /^\d+(\.\d+){3}$/.test(host);
  if (isPrivate || host === "[::1]" || host === "localhost" || host.endsWith(".localhost"))
    return "AuthCenter no puede llegar a ella. Tiene que estar en internet, no en tu equipo ni en una red privada.";
  return null;
}

const PROBLEM_OF: Record<keyof AddressTexts, (address: string) => string | null> = {
  redirectUris: addressProblem, postLogoutRedirectUris: addressProblem, allowedOrigins: originProblem, backchannelLogoutUri: noticeProblem
};

/** What production refuses besides. Which domains are proven, only the server knows. */
function productionProblem(address: string): string | null {
  if (isOnTheComputer(address)) return "es de tu equipo, y en producción sólo valen las de internet.";
  return /^https:\/\//i.test(address) ? null : "debe empezar por https://.";
}

const DOMAIN_NOT_VERIFIED = "su dominio no está comprobado";

/** Why an address keeps the application in testing; to be read after it. */
export function productionReason({ address, reason }: ApplicationAddressProblem): string {
  if (isOnTheComputer(address)) return "es de tu equipo; quítala, en producción no vale";
  return reason === "NotHttps" ? "usa https" : DOMAIN_NOT_VERIFIED;
}

const quoted = (address: string, problem: string) => `«${address}»: ${problem}`;

/** What is wrong in each field, one address per line. */
export function connectionProblems(texts: AddressTexts, inProduction = false): AddressProblems {
  const problems: AddressProblems = {};
  for (const field of ADDRESS_FIELDS) {
    const addresses = addressList(texts[field]);
    const wrong = addresses.flatMap((address) => {
      const problem = (inProduction && productionProblem(address)) || PROBLEM_OF[field](address);
      return problem ? [quoted(address, problem)] : [];
    });
    if (wrong.length) problems[field] = wrong.join("\n");
    else if (addresses.length > MAX_ADDRESSES) problems[field] = `Caben ${MAX_ADDRESSES} como máximo y hay ${addresses.length}.`;
    else if (field === "redirectUris" && !addresses.length) problems[field] = "Escribe al menos una: sin ella nadie puede entrar.";
  }
  return problems;
}

const LIST_REFUSED = `Caben ${MAX_ADDRESSES} como máximo, sin repetir ninguna ni ser demasiado largas entre todas.`;
const REFUSED = "AuthCenter no la acepta. Revisa que esté bien escrita.";

/** How the server's details name what they refuse, in English and without its field. */
const LIST_NAMES: [RegExp, keyof AddressTexts, string][] = [
  [/post-logout redirect URIs/, "postLogoutRedirectUris", LIST_REFUSED],
  [/(?<!post-logout )redirect URIs?/, "redirectUris", LIST_REFUSED],
  [/^At most \d+ origins/, "allowedOrigins", LIST_REFUSED],
  [/back-channel logout URI/, "backchannelLogoutUri", REFUSED]
];

/**
 * The same of a connection that the server refused for a reason that is not checked here. In
 * production it refuses only what a field did not have stored, without saying which field it was.
 */
export function refusedAddresses(details: string[], texts: AddressTexts, stored?: AddressTexts): AddressProblems {
  const problems: AddressProblems = {};
  for (const field of ADDRESS_FIELDS) {
    const kept = stored ? addressList(stored[field]) : [];
    const wrong = addressList(texts[field]).filter((address) => {
      const names = [address, withBrowserHost(field === "allowedOrigins" ? siteOf(address) : address)];
      return !names.some((name) => kept.includes(name)) && details.some((detail) => names.some((name) => detail.startsWith(`'${name}' `)));
    });
    if (wrong.length) problems[field] = wrong.map((address) => quoted(address, stored ? `${DOMAIN_NOT_VERIFIED}.` : REFUSED)).join("\n");
  }
  for (const [name, field, problem] of LIST_NAMES)
    if (details.some((detail) => !detail.startsWith("'") && name.test(detail))) problems[field] ??= problem;
  return problems;
}

/** The code of docs/integration-quickstarts.md. The secret never goes in it. */
export function dotnetSettings({ clientId, scopes }: OrganizationApplication, authority: string): string {
  return `{
  "AuthCenter": {
    "Authority": ${JSON.stringify(authority)},
    "ClientId": ${JSON.stringify(clientId)},
    "Scopes": [${scopes.map((scope) => JSON.stringify(scope)).join(", ")}]
  }
}`;
}

/** A whole program, the one of /desarrolladores without its example of an API. */
export const DOTNET_PROGRAM = `using AuthCenter.Client;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAuthCenterBff(builder.Configuration.GetRequiredSection("AuthCenter"));

var app = builder.Build();
app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();

app.MapAuthCenterBff();
app.MapGet("/", (HttpContext context) => $"Hola, {context.User.FindFirst("name")?.Value ?? "visitante"}");

app.Run();`;

export function browserCode({ clientId, redirectUris, postLogoutRedirectUris }: OrganizationApplication, authority: string): string {
  const [returning = "/"] = redirectUris;
  const [leaving] = postLogoutRedirectUris;
  const options = [
    `authority: ${JSON.stringify(authority)}`,
    `clientId: ${JSON.stringify(clientId)}`,
    `redirectUri: ${onThisSite(returning)}`,
    ...(leaving ? [`postLogoutRedirectUri: ${onThisSite(leaving)}`] : [])
  ];
  return `import { AuthCenterClient } from "@authcenter/client";

const client = new AuthCenterClient({
  ${options.join(",\n  ")}
});

// En el botón de entrar
await client.signInRedirect();

// En la página a la que vuelve la gente
const { tokens, claims, returnTo } = await client.handleCallback();
// Quita de la dirección el código, que sirve una sola vez
history.replaceState(null, "", returnTo ?? "/");

// En el botón de salir
await client.signOutRedirect({ idTokenHint: tokens.id_token });`;
}

/** The registered address on whichever site the page is open. A path cannot end the template: browsers encode its quotes and braces. */
function onThisSite(address: string): string {
  if (!URL.canParse(address) || new URL(address).search) return JSON.stringify(address);
  return `\`\${location.origin}${new URL(address).pathname}\``;
}
