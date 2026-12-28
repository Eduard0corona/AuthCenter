import { ApiError } from "../../api/client";
import type { ApplicationAddressProblem, OrganizationDomain } from "../../api/types";
import { describeError, organizationKey } from "../organizations";

export const domainsKey = (organizationId: string) => [...organizationKey(organizationId), "domains"];
export const domainsUrl = (organizationId: string) => `/api/organizations/${organizationId}/domains`;

const MAX_NAME_LENGTH = 240;

/** The rule of the server: two or more labels, the last of which starts with a letter. */
const DOMAIN = /^([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]([a-z0-9-]{0,61}[a-z0-9])?$/;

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
  const name = hostOf(typed).replace(/^www\.(?=.+\.)/, "");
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

/** What some countries put before their own ending, as in acme.com.mx. */
const BEFORE_COUNTRY = /^(ac|co|com|edu|go|gob|gov|gub|mil|ne|net|nom|or|org)$/;

/** The name of the record for the providers that add the domain that they manage by themselves. */
export function nameAtProvider({ name, recordName }: OrganizationDomain): { short: string; added: string } {
  const labels = name.split(".");
  const managed = labels.length > 2 && labels.at(-1)!.length === 2 && BEFORE_COUNTRY.test(labels.at(-2)!) ? 3 : 2;
  const added = labels.slice(-managed).join(".");
  return { short: recordName.slice(0, -added.length - 1), added };
}

/** Only the day: es-MX writes «4 de enero de 2027». */
export function longDate(value: string | Date): string {
  return new Intl.DateTimeFormat("es-MX", { dateStyle: "long" }).format(new Date(value));
}

/** Until when the record can be put back, after «Vuelve a ponerlo»; null when the server gives no day. */
export function deadline({ losesOn }: OrganizationDomain, now = new Date()): string | null {
  if (!losesOn) return null;
  return new Date(losesOn) <= now || longDate(losesOn) === longDate(now) ? "hoy mismo" : `antes del ${longDate(losesOn)}`;
}

/** What has to be checked again for these addresses: the closest domain that covers each one, or its host when none does. */
export function domainsToRecover(problems: ApplicationAddressProblem[], domains: OrganizationDomain[]): string[] {
  return [...new Set(problems.map(({ address }) => {
    const host = hostOf(address);
    const covering = domains.map(({ name }) => name).filter((name) => host === name || host.endsWith(`.${name}`));
    return covering.sort((one, other) => other.length - one.length)[0] ?? host;
  }))];
}

const MESSAGES: Record<string, string> = {
  VALIDATION_FAILED: "AuthCenter no acepta este dominio. Revisa que esté bien escrito.",
  DOMAIN_NOT_FOUND: "Ese dominio ya no está en la lista: alguien lo quitó.",
  DOMAIN_ALREADY_ADDED: "Ese dominio ya está en la lista.",
  DOMAIN_LIMIT_REACHED: "No se añadió el dominio: el último sitio se ocupó mientras tanto.",
  DOMAIN_IN_USE: "No se quitó el dominio: lo necesita al menos una aplicación en producción. Antes, cambia sus direcciones a otro dominio comprobado.",
  DOMAIN_RECORD_NOT_FOUND: "Todavía no vemos el registro. Puede tardar en llegar a internet, a veces unas horas. No cambies el valor y vuelve a comprobarlo más tarde.",
  DOMAIN_LOOKUP_FAILED: "No pudimos buscar el registro: el DNS del dominio no contestó. No cambió nada; vuelve a intentarlo en unos minutos.",
  DOMAIN_UNAVAILABLE: "Este dominio no se puede comprobar ahora. Escríbenos si es tuyo.",
  CONCURRENCY_CONFLICT: "Alguien cambió los dominios mientras tanto. Ya ves la lista actual: revísala antes de volver a intentarlo."
};

/** The panel's words for a failure, with those of the domains. */
export function describeDomainError(error: unknown): string {
  return (error instanceof ApiError && MESSAGES[error.code]) || describeError(error);
}
