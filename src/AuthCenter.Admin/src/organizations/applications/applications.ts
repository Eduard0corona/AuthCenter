import { ApiError } from "../../api/client";
import type { ApplicationEntry, ApplicationType, OrganizationApplication, OrganizationApplicationList, OrganizationApplicationSummary } from "../../api/types";
import { describeError, organizationKey } from "../organizations";

export const applicationsKey = (organizationId: string) => [...organizationKey(organizationId), "applications"];
export const applicationKey = (organizationId: string, applicationId: string) => [...applicationsKey(organizationId), applicationId];
export const rolesKey = (organizationId: string, applicationId: string) => [...applicationKey(organizationId, applicationId), "roles"];
export const applicationsUrl = (organizationId: string) => `/api/organizations/${organizationId}/applications`;

export const typeLabel = (type: ApplicationType) => type === "Web" ? "Web con servidor" : "En el navegador";
export const entryLabel = (entry: ApplicationEntry) => entry === "Open" ? "Cualquiera con cuenta" : "Sólo con invitación";

export function applicationState({ isActive, inTesting, people }: OrganizationApplicationSummary, maxPeopleInTesting: number): string {
  if (!isActive) return "Desactivada";
  return inTesting ? `En pruebas · ${people} de ${maxPeopleInTesting} personas` : "En producción";
}

/** Told when nobody else fits. */
export function whoEntered({ inTesting, people, maxPeopleInTesting }: OrganizationApplication): string | null {
  return inTesting && people >= maxPeopleInTesting
    ? `Ya entraron ${people} de ${maxPeopleInTesting} personas: nadie más puede entrar mientras esté en pruebas.`
    : null;
}

/** Only those who are invited, and nobody accepted yet: unless an invitation is pending, what whoever has just registered it has to know. */
export function nobodyEnters({ isActive, access, people }: OrganizationApplication): boolean {
  return isActive && access.entry === "InviteOnly" && people === 0;
}

/** Whether the application, or a part of it, is already as a change asked. The server stores the hosts of the addresses as browsers send them. */
export function isStored(current: object, change: object): boolean {
  const stored = (value: unknown): unknown => Array.isArray(value) ? value.map(stored) : typeof value === "string" ? withBrowserHost(value) : value;
  return Object.entries(change).every(([field, value]) => JSON.stringify(stored(value)) === JSON.stringify(stored((current as Record<string, unknown>)[field])));
}

/** The address with its host in ASCII, as the server stores it and names it. */
export function withBrowserHost(value: string): string {
  return value.replace(/^(https?:\/\/)([^/?#]*[^\x20-\x7e/?#][^/?#]*)/i, (address, scheme: string) => URL.canParse(address) ? scheme + new URL(address).host : address);
}

/** Those that are off only count for the total, which turning off another does not lower. */
export function limitReached({ applications, maxApplicationsIncludingInactive }: OrganizationApplicationList): string {
  if (applications.length >= maxApplicationsIncludingInactive)
    return `La empresa ya creó ${applications.length} aplicaciones, contando las desactivadas, y no puede crear más. Reactiva una que ya no uses y cambia sus datos.`;
  return `La empresa ya tiene el máximo de aplicaciones activas (${applications.filter((application) => application.isActive).length}). Para crear otra, desactiva antes una que no uses.`;
}

const MESSAGES: Record<string, string> = {
  APPLICATION_NOT_FOUND: "La aplicación ya no está en esta empresa.",
  APPLICATION_INACTIVE: "La aplicación está desactivada. Reactívala antes.",
  ROLE_NOT_FOUND: "No se guardó: alguien borró ese rol mientras tanto. Elige otro.",
  APPLICATION_LIMIT_REACHED: "No se hizo el cambio: la empresa ya tiene el máximo de aplicaciones activas. Desactiva antes otra.",
  APPLICATION_TOTAL_LIMIT_REACHED: "No se creó: la empresa ya tiene el máximo de aplicaciones, contando las desactivadas.",
  CONCURRENCY_CONFLICT: "No se guardó: alguien cambió la aplicación mientras tanto. Revisa cómo quedó y vuelve a guardar.",
  IDEMPOTENCY_KEY_IN_PROGRESS: "La aplicación todavía se está creando. Espera un momento y vuelve a intentarlo."
};

/** The panel's words for a failure, with those of the applications. */
export function describeApplicationError(error: unknown): string {
  return (error instanceof ApiError && MESSAGES[error.code]) || describeError(error);
}

const PROMOTION_MESSAGES: Record<string, string> = {
  APPLICATION_INACTIVE: "No pasó a producción: la aplicación está desactivada. Reactívala antes.",
  APPLICATION_NOT_READY: "No pasó a producción: alguna de sus direcciones ya no vale. Aquí ves cuáles.",
  CONCURRENCY_CONFLICT: "No pasó a producción: alguien cambió la aplicación mientras tanto, aquí, en «Acceso» o en «Apariencia». Debajo ves cómo pasaría ahora: revísalo y vuelve a intentarlo."
};

export function describePromotionError(error: unknown): string {
  return (error instanceof ApiError && PROMOTION_MESSAGES[error.code]) || describeApplicationError(error);
}
