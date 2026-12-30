import type { ApplicationAppearance, OrganizationApplication } from "../../api/types";
import { NAME_RULE, nameError } from "../organizations";
import { withBrowserHost } from "./applications";
import type { ApplicationPart } from "./useApplications";

/** How the sign-in looks as it is written: an address that is not there is empty. */
export type AppearanceValues = Record<keyof ApplicationAppearance, string>;
export type AppearanceProblems = Partial<AppearanceValues>;

/** In the order of the page. */
export const APPEARANCE_FIELDS = ["name", "primaryColor", "backgroundColor", "logoUrl", "supportUrl", "privacyUrl", "termsUrl"] as const;
export const LINK_FIELDS = ["logoUrl", "supportUrl", "privacyUrl", "termsUrl"] as const;

const MAX_ADDRESS_LENGTH = 500;
export const COLOR_RULE = "Escríbelo como #2563EB: seis cifras o letras de la A a la F.";

export function appearanceValues({ appearance }: OrganizationApplication): AppearanceValues {
  return Object.fromEntries(APPEARANCE_FIELDS.map((field) => [field, appearance[field] ?? ""])) as AppearanceValues;
}

export function appearanceRequest(values: AppearanceValues): ApplicationAppearance {
  const address = (field: (typeof LINK_FIELDS)[number]) => withBrowserHost(values[field].trim()) || null;
  return {
    name: values.name.trim(), primaryColor: readColor(values.primaryColor) ?? values.primaryColor, backgroundColor: readColor(values.backgroundColor) ?? values.backgroundColor,
    logoUrl: address("logoUrl"), supportUrl: address("supportUrl"), privacyUrl: address("privacyUrl"), termsUrl: address("termsUrl")
  };
}

export const APPEARANCE: ApplicationPart<AppearanceValues> = {
  action: "/appearance", read: appearanceValues, request: appearanceRequest,
  stored: ({ appearance }) => appearance, version: ({ version }) => version
};

/** #RRGGBB, also from one without its # or in three digits; null while it is not a colour. */
export function readColor(text: string): string | null {
  const digits = /^#?([0-9a-f]{3}|[0-9a-f]{6})$/i.exec(text.trim())?.[1]?.toUpperCase();
  if (!digits) return null;
  return `#${digits.length === 3 ? digits.replace(/./g, "$&$&") : digits}`;
}

// BrandColors.cs has the same rule, and its tests are also those of this one.
const INK = "#0B1324";
const NOTES = "#52607A";
const PRIMARY_IN_LINKS = 0.84;
const MIN_CONTRAST = 4.5;

/** The relative luminance of WCAG, of the colour mixed with black. */
function luminance(color: string, share = 1): number {
  const [red, green, blue] = [1, 3, 5].map((start) => {
    const value = Number.parseInt(color.slice(start, start + 2), 16) / 255 * share;
    return value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4;
  });
  return 0.2126 * red! + 0.7152 * green! + 0.0722 * blue!;
}

const isRead = (one: number, other: number) => (Math.max(one, other) + 0.05) / (Math.min(one, other) + 0.05) >= MIN_CONTRAST;

/** What cannot be read with these colours, in the field to change. Nothing of one that is still being written. */
export function colorProblems(primaryText: string, backgroundText: string): Pick<AppearanceProblems, "primaryColor" | "backgroundColor"> {
  const [primary, background] = [readColor(primaryText), readColor(backgroundText)];
  const behind = background === null ? null : luminance(background);
  const [button, text] = [primary === null || isRead(luminance("#FFFFFF"), luminance(primary)), behind === null || [INK, NOTES].every((color) => isRead(luminance(color), behind))];
  const problems: ReturnType<typeof colorProblems> = {};
  if (!button) problems.primaryColor = "Con este color no se leen bien los botones. Elige uno más oscuro.";
  if (!text) problems.backgroundColor = "Con este fondo no se lee bien el texto. Elige uno más claro.";
  else if (button && primary && behind !== null && !isRead(luminance(primary, PRIMARY_IN_LINKS), behind))
    problems.backgroundColor = "Con este fondo no se leen bien los enlaces, que van en el color de los botones. Elige un fondo más claro o un color de botones más oscuro.";
  return problems;
}

/** What the server asks of both. */
export function areReadable(primary: string, background: string): boolean {
  return readColor(primary) !== null && readColor(background) !== null && !Object.keys(colorProblems(primary, background)).length;
}

function addressProblem(address: string): string | null {
  if (!address) return null;
  if (!/^https:\/\//i.test(address)) return "Debe empezar por https://.";
  if (/\s/.test(address)) return "Tiene un espacio en medio.";
  if (!URL.canParse(address)) return "No está bien escrita.";
  const { username, password } = new URL(address);
  if (username || password) return "No puede llevar usuario ni contraseña.";
  return withBrowserHost(address).length > MAX_ADDRESS_LENGTH ? `Puede tener ${MAX_ADDRESS_LENGTH} caracteres como máximo.` : null;
}

/** What would be refused, but for the colours that cannot be read: those are told as they are chosen. */
export function appearanceProblems(values: AppearanceValues): AppearanceProblems {
  const problems: AppearanceProblems = {};
  const name = nameError(values.name);
  if (name) problems.name = name;
  for (const field of ["primaryColor", "backgroundColor"] as const) if (!readColor(values[field])) problems[field] = COLOR_RULE;
  for (const field of LINK_FIELDS) {
    const problem = addressProblem(values[field].trim());
    if (problem) problems[field] = problem;
  }
  return problems;
}

/** How the server's details name each field, in English. */
const NAMES: [string, keyof AppearanceValues, string][] = [
  ["The name ", "name", NAME_RULE],
  ["The address of the logo ", "logoUrl", "AuthCenter no la acepta. Revisa que esté bien escrita."],
  ["The address of the support page ", "supportUrl", "AuthCenter no la acepta. Revisa que esté bien escrita."],
  ["The address of the privacy page ", "privacyUrl", "AuthCenter no la acepta. Revisa que esté bien escrita."],
  ["The address of the terms page ", "termsUrl", "AuthCenter no la acepta. Revisa que esté bien escrita."]
];

/** The same of a refusal of the server. In production it names the addresses, and only those that their field did not have. */
export function refusedAppearance(code: string, details: string[], values: AppearanceValues, application: OrganizationApplication): AppearanceProblems {
  const problems: AppearanceProblems = {};
  if (code === "ADDRESS_NOT_IN_VERIFIED_DOMAIN") {
    const request = appearanceRequest(values);
    for (const field of LINK_FIELDS)
      if (request[field] !== application.appearance[field] && details.some((detail) => detail.startsWith(`'${request[field]}' `))) problems[field] = "Su dominio no está comprobado.";
  } else
    for (const [start, field, problem] of NAMES) if (details.some((detail) => detail.startsWith(start))) problems[field] = problem;
  return problems;
}

const PLACES: Record<(typeof LINK_FIELDS)[number], string> = { logoUrl: "el logo", supportUrl: "la página de ayuda", privacyUrl: "la página de privacidad", termsUrl: "la página de términos" };

/** The tab where an address of the application is changed and, in «Apariencia», what it is there. */
export function addressPlace({ appearance, redirectUris, postLogoutRedirectUris, allowedOrigins, backchannelLogoutUri }: OrganizationApplication, address: string): { page: "Conexión" | "Apariencia"; field: string | null } {
  const field = [...redirectUris, ...postLogoutRedirectUris, ...allowedOrigins, backchannelLogoutUri].includes(address) ? undefined : LINK_FIELDS.find((link) => appearance[link] === address);
  return field ? { page: "Apariencia", field: PLACES[field] } : { page: "Conexión", field: null };
}
