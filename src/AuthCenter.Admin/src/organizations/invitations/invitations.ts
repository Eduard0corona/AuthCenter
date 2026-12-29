import { ApiError } from "../../api/client";
import type { OrganizationInvitation, OrganizationRole } from "../../api/types";
import { longDate } from "../../utils/format";
import { applicationKey, applicationsUrl, describeApplicationError } from "../applications/applications";
import { describeError, organizationKey, roleLabel } from "../organizations";

/** Those to an application or, without one, to the team. */
export const invitationsKey = (organizationId: string, applicationId?: string) => [...(applicationId ? applicationKey(organizationId, applicationId) : organizationKey(organizationId)), "invitations"];
export const invitationsUrl = (organizationId: string, applicationId?: string) => applicationId ? `${applicationsUrl(organizationId)}/${applicationId}/invitations` : `/api/organizations/${organizationId}/invitations`;

/** The identifier of the heading of the list. */
export const INVITATIONS_TITLE = "invitations-title";

const MAX_ADDRESS_LENGTH = 256;

/** Something, an @ and a domain with a dot, in any alphabet. */
const ADDRESS = /^[^@]+@([^@.-]([^@.]*[^@.-])?\.)+[^@.-]([^@.]*[^@.-])?$/;

/** The rule of the server: what the address of an account may have. */
const ADMITTED = /^[A-Za-z0-9._+-]+@[A-Za-z0-9.-]+$/;

/** The address that is written, or why it cannot be invited. */
export function readAddress(typed: string): { address: string } | { problem: string } {
  const address = typed.trim();
  if (!address) return { problem: "Escribe un correo, como ana@acme.com." };
  if (/[\s,;<>]/.test(address)) return { problem: "Escribe un solo correo y nada más, como ana@acme.com. Si son varias personas, invítalas de una en una." };
  if (address.length > MAX_ADDRESS_LENGTH) return { problem: `Es demasiado largo: caben ${MAX_ADDRESS_LENGTH} caracteres.` };
  if (!ADDRESS.test(address)) return { problem: "Esto no es un correo. Escríbelo como ana@acme.com." };
  if (!ADMITTED.test(address)) return { problem: "AuthCenter sólo admite correos con letras sin acentos ni eñes, números y los signos . - _ +. Invita a esta persona a otro correo suyo." };
  return { address };
}

const ORDER = { Pending: 0, Expired: 1, Accepted: 2 };

/** Those that wait for somebody first. The server gives the last ones first. */
export function inOrder(invitations: OrganizationInvitation[]): OrganizationInvitation[] {
  return [...invitations].sort((one, other) => ORDER[one.state] - ORDER[other.state] || (one.sentAt < other.sentAt ? 1 : -1));
}

export const pendingCount = (invitations: OrganizationInvitation[]) => invitations.filter(({ state }) => state === "Pending").length;

export const sameAddress = (one: string, other: string) => one.toLowerCase() === other.toLowerCase();

export function pendingOf(invitations: OrganizationInvitation[], address: string): OrganizationInvitation | undefined {
  return invitations.find(({ state, email }) => state === "Pending" && sameAddress(email, address));
}

export function invitationDates({ state, sentAt, expiresAt, acceptedAt }: OrganizationInvitation): string {
  if (state === "Accepted") return `Aceptada el ${longDate(acceptedAt!)}.`;
  if (state === "Expired") return `Caducó el ${longDate(expiresAt)}. Su enlace ya no sirve.`;
  return `Enviada el ${longDate(sentAt)}. Caduca el ${longDate(expiresAt)}.`;
}

export function sentText({ email, expiresAt }: OrganizationInvitation, again: boolean): string {
  return `Enviamos ${again ? "otra vez " : ""}la invitación a ${email}. Caduca el ${longDate(expiresAt)}.${again ? " El enlace anterior ya no sirve." : ""}`;
}

const roleText = (role: string, toTeam: boolean) => toTeam ? `, como ${roleLabel(role as OrganizationRole).toLowerCase()}` : `, con el rol «${role}»`;

/** That nothing was sent now. `wanted` is the role that was asked for: sending it again does not change the one it has. */
export function alreadyText({ email, role, expiresAt }: OrganizationInvitation, toTeam: boolean, wanted: string | null = role): string {
  const other = role === wanted ? "" : ` Para darle otro ${toTeam ? "papel" : "rol"}, cancélala y hazle una nueva.`;
  return `${email} ya tiene una invitación pendiente${role === null ? "" : roleText(role, toTeam)}, que caduca el ${longDate(expiresAt)}. Puedes enviársela otra vez.${other}`;
}

/** That what was canceled goes on. A newer decision of somebody else is not undone without being seen. */
export const resentText = ({ email }: OrganizationInvitation) => `No se canceló: alguien le envió otra vez la invitación a ${email} y sigue pendiente. Cancélala de nuevo si no quieres que entre.`;

const ADDRESS_MESSAGES: Record<string, string> = {
  VALIDATION_FAILED: "AuthCenter no acepta este correo. Revisa que esté bien escrito.",
  EMAIL_DOMAIN_NOT_ALLOWED: "La aplicación sólo admite correos de algunos dominios, y el de este no está entre ellos. Los cambias en «Correos que se admiten», en «Acceso».",
  ALREADY_IN_APPLICATION: "Esta persona ya está dentro: la verás en la lista.",
  ALREADY_A_MEMBER: "Esta persona ya está en el equipo.",
  INVITATION_RECIPIENT_LIMIT: "Esta dirección ya recibió hoy todas las invitaciones que puede recibir en un día. Vuelve a intentarlo mañana."
};

const MESSAGES: Record<string, string> = {
  ...ADDRESS_MESSAGES,
  ALREADY_INVITED: "Esta dirección ya tiene una invitación pendiente.",
  INVITATION_LIMIT_REACHED: "Tu empresa ya envió hoy todas las invitaciones que puede enviar en un día. Vuelve a intentarlo mañana.",
  INVITATION_NOT_FOUND: "Esa invitación ya no vale: alguien la envió otra vez o la canceló, o la persona ya la aceptó.",
  ROLE_NOT_FOUND: "No se hizo el cambio: ese rol ya no existe. Aquí ves los que quedan."
};

/** Whether the refusal is about the address that was written. */
export const isAboutAddress = (error: unknown) => error instanceof ApiError && error.code in ADDRESS_MESSAGES;

/**
 * The panel's words for a failure, with those of the invitations: to an application, or to the team
 * when it is given how many there are in it. The limit of the team is only known to the server.
 */
export function describeInvitationError(error: unknown, teamSize?: number): string {
  if (teamSize === undefined) return (error instanceof ApiError && MESSAGES[error.code]) || describeApplicationError(error);
  if (error instanceof ApiError && error.code === "MEMBER_LIMIT_REACHED")
    return `Tu equipo ya tiene ${teamSize} personas, contando las invitadas. Para invitar a alguien más, quita antes a alguien o cancela una invitación.`;
  return (error instanceof ApiError && MESSAGES[error.code]) || describeError(error);
}
