import { ApiError } from "../../api/client";
import type { ApplicationEntry, ApplicationType, OrganizationApplication, OrganizationApplicationSummary } from "../../api/types";
import { describeError, organizationKey } from "../organizations";

export const applicationsKey = (organizationId: string) => [...organizationKey(organizationId), "applications"];
export const applicationKey = (organizationId: string, applicationId: string) => [...applicationsKey(organizationId), applicationId];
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

/** Those that are off do not count. */
export function limitReached(applications: OrganizationApplicationSummary[]): string {
  return `La empresa ya tiene el máximo de aplicaciones activas (${applications.filter((application) => application.isActive).length}). Para crear otra, desactiva antes una que no uses.`;
}

const MESSAGES: Record<string, string> = {
  APPLICATION_NOT_FOUND: "La aplicación ya no está en esta empresa.",
  APPLICATION_LIMIT_REACHED: "No se hizo el cambio: la empresa ya tiene el máximo de aplicaciones activas. Desactiva antes otra.",
  CONCURRENCY_CONFLICT: "Alguien cambió la aplicación mientras tanto. Revisa cómo quedó y vuelve a guardar.",
  IDEMPOTENCY_KEY_IN_PROGRESS: "La aplicación todavía se está creando. Espera un momento y vuelve a intentarlo."
};

/** The panel's words for a failure, with those of the applications. */
export function describeApplicationError(error: unknown): string {
  return (error instanceof ApiError && MESSAGES[error.code]) || describeError(error);
}
