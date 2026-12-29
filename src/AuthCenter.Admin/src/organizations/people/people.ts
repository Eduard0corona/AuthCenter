import { ApiError } from "../../api/client";
import type { OrganizationApplication } from "../../api/types";
import { applicationKey, applicationsUrl, whoEntered } from "../applications/applications";
import { describeInvitationError } from "../invitations/invitations";

export const peopleKey = (organizationId: string, applicationId: string) => [...applicationKey(organizationId, applicationId), "people"];
export const peopleUrl = (organizationId: string, applicationId: string) => `${applicationsUrl(organizationId)}/${applicationId}/people`;
export const rolesKey = (organizationId: string, applicationId: string) => [...applicationKey(organizationId, applicationId), "roles"];
export const rolesUrl = (organizationId: string, applicationId: string) => `${applicationsUrl(organizationId)}/${applicationId}/roles`;

/** «1 persona», «3,000 personas». */
export const count = (number: number, one: string, several: string) => `${number.toLocaleString("es-MX")} ${number === 1 ? one : several}`;

/** That an application in testing is full, or would be with those who are invited. What it means for a new invitation is told to whoever can send one. */
export function roomText(application: OrganizationApplication, pending: number, canInvite: boolean): string | null {
  const { inTesting, people, maxPeopleInTesting: room } = application;
  const full = whoEntered(application);
  if (full) return `${full}${canInvite ? " Quien invites tendrá que esperar a que haya sitio." : ""} En producción no hay límite.`;
  return inTesting && people + pending >= room
    ? `En pruebas caben ${room} personas: hay ${people} dentro y ${count(pending, "invitación pendiente", "invitaciones pendientes")}. Quien llegue cuando esté llena no podrá entrar. En producción no hay límite.`
    : null;
}

const ROLE_NAME_RULE = "Usa de 1 a 50 letras, números, espacios, guiones o guiones bajos, sin dos espacios seguidos.";

/** The rule of the server, but for some letters that show nothing: those it refuses by itself. */
export function roleNameError(name: string): string | null {
  const composed = name.trim().normalize("NFC");
  return composed.length <= 50 && /^[\p{L}\p{Nd} _-]+$/u.test(composed) && !composed.includes("  ") ? null : ROLE_NAME_RULE;
}

const MESSAGES: Record<string, string> = {
  VALIDATION_FAILED: ROLE_NAME_RULE,
  PERSON_NOT_FOUND: "Esa persona ya no está en la aplicación.",
  ROLE_EXISTS: "La aplicación ya tiene un rol con ese nombre: está en la lista.",
  ROLE_LIMIT_REACHED: "La aplicación ya tiene el máximo de roles. Borra antes uno que nadie use.",
  ROLE_IN_USE: "No se borró: alguien lo tiene, es el habitual o lo da una invitación pendiente. Antes, quítaselo a esas personas, elige otro habitual en «Acceso» y cancela esas invitaciones."
};

/** The panel's words for a failure, with those of the people, their roles and their invitations. */
export function describePeopleError(error: unknown): string {
  return (error instanceof ApiError && MESSAGES[error.code]) || describeInvitationError(error);
}
