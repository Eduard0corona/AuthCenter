import { ApiError } from "../../api/client";
import type { ApplicationAddressProblem, OrganizationDomain, OrganizationDomainState } from "../../api/types";
import { describeError, organizationKey } from "../organizations";

export const domainsKey = (organizationId: string) => [...organizationKey(organizationId), "domains"];
export const domainsUrl = (organizationId: string) => `/api/organizations/${organizationId}/domains`;

const MAX_NAME_LENGTH = 240;

/** The rule of the server: two or more labels, the last of which starts with a letter. */
const DOMAIN = /^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]([a-z0-9-]{0,61}[a-z0-9])?$/;

/**
 * What goes before the ending of a country in the domains that people buy there, as in acme.com.mx.
 * Nobody manages those. One that is missing here only makes the panel offer a name too many.
 */
const PUBLIC_ENDINGS: Record<string, string> = {
  ar: "com net org edu gob gov int mil tur coop mutual",
  bo: "com net org edu gob gov int mil tv web",
  br: "com net org edu gov mil adv agr app art blog coop dev eco emp eng esp etc far g12 imb ind inf jor jus leg med mus nom not odo ong pro psc psi radio rec srv tec tmp tur tv vet wiki",
  cl: "co gob gov mil",
  co: "com net org edu gov mil nom",
  cr: "ac co ed fi go or sa",
  cu: "com net org edu gob inf",
  do: "com net org edu gob gov art mil sld web",
  ec: "com net org edu gob gov mil fin info k12 med pro",
  es: "com nom org gob edu",
  gt: "com net org edu gob ind mil",
  hn: "com net org edu gob mil",
  mx: "com net org edu gob",
  ni: "com net org edu gob ac biz co in info int mil nom web",
  pa: "com net org edu gob ac abo ing med nom sld",
  pe: "com net org edu gob mil nom",
  pr: "com net org edu gov ac biz est info isla name pro prof",
  pt: "com net org edu gov int nome publ",
  py: "com net org edu gov mil coop",
  sv: "com org edu gob red",
  uk: "co org me ltd plc net ac gov nhs police sch",
  uy: "com net org edu gub mil",
  ve: "com net org edu gob gov mil art arts bib co e12 firm info int nom rar rec store tec web"
};

function isPublicEnding(name: string): boolean {
  const [before = "", country = "", ...rest] = name.split(".");
  return !rest.length && Boolean(PUBLIC_ENDINGS[country]?.split(" ").includes(before));
}

/** The host as browsers send it, of a domain or of a whole address; empty when there is none. */
function hostOf(typed: string): string {
  const address = `https://${typed.trim().replace(/^[a-z][a-z0-9+.-]*:\/\//i, "")}`;
  return URL.canParse(address) ? new URL(address).hostname.replace(/\.$/, "") : "";
}

/**
 * The domain of what is written, which may be an address pasted whole. Without its www: the domain
 * covers it, and its record goes where people look for it.
 */
export function readDomain(typed: string): { name: string } | { problem: string } {
  if (!typed.trim()) return { problem: "Escribe un dominio, como acme.com." };
  const host = hostOf(typed);
  const below = /^www\.(.+\..+)$/.exec(host)?.[1];
  const name = below && !isPublicEnding(below) ? below : host;
  if (name.length > MAX_NAME_LENGTH) return { problem: `Es demasiado largo: caben ${MAX_NAME_LENGTH} caracteres.` };
  return DOMAIN.test(name) ? { name } : { problem: "Esto no es un dominio de internet. Escríbelo como acme.com." };
}

/** What will be added, when it is not what is written. */
export function domainPreview(typed: string): string | null {
  const read = readDomain(typed);
  if (!("name" in read) || read.name === typed.trim().toLowerCase()) return null;
  const host = hostOf(typed);
  const encoded = read.name.includes("xn--") && !typed.toLowerCase().includes("xn--");
  return `Se añadirá ${read.name}${host === read.name ? "" : `, que incluye ${host}`}${encoded ? ": así se escribe en internet un nombre con eñes, acentos u otras letras." : "."}`;
}

/**
 * One of the names that the record may have at a provider that adds the domain by itself: it depends on
 * which one is managed there, which may be this one or one above it.
 */
export interface ProviderName {
  managed: string;
  short: string;
}

/** In the order in which it is likely, and the same that the server tries when it does not find the record. */
export function providerNames({ name, recordName }: OrganizationDomain): ProviderName[] {
  const labels = name.split(".");
  return [...new Set([2, 3, labels.length])].filter((count) => count <= labels.length)
    .map((count) => labels.slice(-count).join("."))
    .filter((managed) => managed === name || !isPublicEnding(managed))
    .map((managed) => ({ managed, short: recordName.slice(0, -managed.length - 1) }));
}

/** The name to type at the provider, when the server found the record with the domain repeated. */
export function rightRecordName(error: unknown): string | null {
  return (error instanceof ApiError && error.code === "DOMAIN_RECORD_NAME_REPEATED" && error.details[0]) || null;
}

/** That its record was found, for what the domain was before. */
export function provenText(name: string, before: OrganizationDomainState): string {
  if (before === "Pending") return `${name} quedó comprobado. Ya puedes pasar a producción las aplicaciones que lo usan.`;
  if (before === "Lost") return `${name} vuelve a estar comprobado. Tus aplicaciones no dejaron de funcionar, y ya puedes añadirles direcciones de este dominio.`;
  return `Encontramos el registro: ${name} sigue comprobado.`;
}

/** Only the day: es-MX writes «4 de enero de 2027». */
export function longDate(value: string | Date): string {
  return new Intl.DateTimeFormat("es-MX", { dateStyle: "long" }).format(new Date(value));
}

/**
 * Of a proven domain that will stop being so on that day. On the last one it does not speak of the last
 * review: after a long suspension that was long ago, and it may have found the record.
 */
export function missedText(losesOn: string, now = new Date()): string {
  return new Date(losesOn) <= now || longDate(losesOn) === longDate(now)
    ? "La próxima revisión puede ser hoy mismo. Revisa que el registro siga puesto y que el DNS del dominio conteste, o dejará de estar comprobado."
    : `En la última revisión no pudimos ver el registro. Revisa que siga puesto y que el DNS del dominio conteste antes del ${longDate(losesOn)}, o dejará de estar comprobado.`;
}

/** Of these addresses: the closest lost domain that covers each one, which is to be checked again, and those that none covers. */
export function unproven(problems: ApplicationAddressProblem[], domains: OrganizationDomain[]): { lost: string[]; uncovered: string[] } {
  const names = domains.filter(({ state }) => state === "Lost").map(({ name }) => name).sort((one, other) => other.length - one.length);
  const lost = new Set<string>();
  const uncovered: string[] = [];
  for (const { address } of problems) {
    const host = hostOf(address);
    const covering = names.find((name) => host === name || host.endsWith(`.${name}`));
    if (covering) lost.add(covering);
    else uncovered.push(address);
  }
  return { lost: [...lost], uncovered };
}

const MESSAGES: Record<string, string> = {
  VALIDATION_FAILED: "AuthCenter no acepta este dominio. Revisa que esté bien escrito.",
  DOMAIN_NOT_FOUND: "Ese dominio ya no está en la lista: alguien lo quitó.",
  DOMAIN_ALREADY_ADDED: "Ese dominio ya está en la lista.",
  DOMAIN_LIMIT_REACHED: "No se añadió el dominio: el último sitio se ocupó mientras tanto.",
  DOMAIN_IN_USE: "No se quitó el dominio: lo necesita al menos una aplicación en producción (también cuentan las desactivadas). Antes, cambia sus direcciones a otro dominio comprobado.",
  DOMAIN_RECORD_NOT_FOUND: "Todavía no vemos el registro. Puede tardar en llegar a internet, a veces unas horas. No cambies el valor y vuelve a comprobarlo más tarde.",
  DOMAIN_RECORD_NAME_REPEATED: "Encontramos el registro, pero con el dominio repetido en el nombre: tu proveedor lo añade por su cuenta. Edítalo y quita del final el dominio.",
  DOMAIN_LOOKUP_FAILED: "No pudimos buscar el registro: el DNS del dominio no contestó. No cambió nada; vuelve a intentarlo en unos minutos.",
  DOMAIN_UNAVAILABLE: "Este dominio no se puede comprobar ahora. Escríbenos si es tuyo.",
  CONCURRENCY_CONFLICT: "Alguien cambió los dominios mientras tanto. Ya ves la lista actual: revísala antes de volver a intentarlo."
};

/** The panel's words for a failure, with those of the domains. */
export function describeDomainError(error: unknown): string {
  return (error instanceof ApiError && MESSAGES[error.code]) || describeError(error);
}
