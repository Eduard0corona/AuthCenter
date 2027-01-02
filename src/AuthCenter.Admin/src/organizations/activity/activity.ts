import { ApiError } from "../../api/client";
import type { ActivityEvent, ActivityPerson } from "../../api/types";
import { longDate } from "../../utils/format";
import { describeError, inSentence, organizationKey, roleLabel } from "../organizations";

export const activityKey = (organizationId: string, applicationId: string) => [...organizationKey(organizationId), "activity", applicationId];
export const activityUrl = (organizationId: string) => `/api/organizations/${organizationId}/activity`;

/** What a sentence is made of: who did it, whom it is about (as they begin a sentence, and in the middle of one), the application and the detail. */
interface Words {
  who: string;
  whom: string;
  app: string;
  detail: string;
  ofTeam: boolean;
  /** They did it to themselves. */
  own: boolean;
  byAuthCenter: boolean;
}

/** «el rol Ventas» in an application, «el papel de Lector» in the team; nothing without one. */
function withRole({ detail, ofTeam }: Words): string {
  if (!detail) return "";
  return ofTeam ? `, con el papel de ${teamRole(detail)}` : `, con el rol ${detail}`;
}

const teamRole = (role: string) => roleLabel(role === "Administrator" ? "Administrator" : "Reader");
const place = ({ app, ofTeam }: Words) => ofTeam ? "al equipo" : `a ${app}`;

const SENTENCES: Record<string, (words: Words) => string> = {
  OrganizationCreated: ({ who }) => `${who} creó la empresa`,
  OrganizationClosed: ({ who }) => `${who} cerró la empresa`,
  OrganizationSuspended: ({ who }) => `${who} suspendió la empresa`,
  OrganizationReactivated: ({ who }) => `${who} reactivó la empresa`,
  OrganizationReopened: ({ who }) => `${who} volvió a abrir la empresa`,

  AdministratorAppointed: ({ who, whom }) => `${who} dio a ${whom} el papel de Administrador`,
  MemberJoined: (words) => `${words.who} entró en el equipo${withRole(words)}`,
  MemberRoleChanged: ({ who, whom, own, detail }) => `${who} cambió ${own ? "su propio papel" : `el papel de ${whom}`} a ${teamRole(detail)}`,
  MemberRemoved: ({ who, whom, own, byAuthCenter }) => {
    if (byAuthCenter) return `${who} borró la cuenta de una persona del equipo`;
    return own ? `${who} salió del equipo` : `${who} quitó a ${whom} del equipo`;
  },

  DomainAdded: ({ who, detail }) => `${who} añadió el dominio ${detail}`,
  DomainVerified: ({ who, detail }) => `${who} comprobó el dominio ${detail}`,
  DomainRemoved: ({ who, detail }) => `${who} quitó el dominio ${detail}`,
  DomainLost: ({ detail }) => `El dominio ${detail} dejó de estar comprobado`,

  SignOnSaved: ({ who }) => `${who} guardó el proveedor de identidad de la empresa`,
  SignOnDraftDiscarded: ({ who }) => `${who} descartó el proveedor de identidad que se estaba preparando`,
  SignOnTested: ({ who }) => `${who} probó el proveedor de identidad de la empresa`,
  SignOnActivated: ({ who }) => `${who} activó el inicio de sesión con el proveedor de la empresa`,
  SignOnChanged: ({ who }) => `${who} cambió las opciones del inicio de sesión con el proveedor de la empresa`,
  SignOnDeactivated: ({ who }) => `${who} desactivó el inicio de sesión con el proveedor de la empresa`,

  ApplicationCreated: ({ who, app }) => `${who} creó la aplicación ${app}`,
  ApplicationUpdated: ({ who, app }) => `${who} cambió el nombre de ${app} o quién entra en ella`,
  ApplicationConnectionChanged: ({ who, app }) => `${who} cambió las direcciones de ${app}`,
  ApplicationAccessChanged: ({ who, app }) => `${who} cambió cómo se entra en ${app}`,
  ApplicationAppearanceChanged: ({ who, app }) => `${who} cambió la apariencia de ${app}`,
  ApplicationSecretRotated: ({ who, app }) => `${who} cambió el secreto de ${app}`,
  ApplicationActivated: ({ who, app }) => `${who} reactivó ${app}`,
  ApplicationDeactivated: ({ who, app }) => `${who} desactivó ${app}`,
  ApplicationPromoted: ({ who, app }) => `${who} pasó ${app} a producción`,

  InvitationSent: (words) => `${words.who} invitó a alguien ${place(words)}${withRole(words)}`,
  InvitationCanceled: (words) => `${words.who} canceló una invitación ${place(words)}${withRole(words)}`,
  RoleCreated: ({ who, detail, app }) => `${who} creó el rol ${detail} en ${app}`,
  RoleDeleted: ({ who, detail, app }) => `${who} borró el rol ${detail} de ${app}`,
  PersonRolesChanged: ({ who, whom, detail, app }) => detail ? `${who} cambió los roles de ${whom} en ${app}. Ahora tiene: ${detail}` : `${who} quitó a ${whom} sus roles en ${app}`,
  PersonRemoved: ({ who, whom, app }) => `${who} quitó a ${whom} de ${app}`,

  PersonJoined: (words) => `${words.who} se unió ${place(words)}${withRole(words)}`,
  InvitationAccepted: (words) => `${words.who} aceptó una invitación ${place(words)}${withRole(words)}`,
  PersonLeft: ({ who, app }) => `${who} dejó ${app}`,
  PersonEntered: ({ who, app }) => `${who} entró en ${app}`,
  // Whoever it was may have mistyped, or be somebody else: nobody knows.
  SignInFailed: ({ whom, app }) => `No se completó un inicio de sesión en ${app} con la cuenta de ${whom}`
};

export const KINDS = Object.keys(SENTENCES);

/** Null when they are not there any more. */
function nameOf(person: ActivityPerson | null): string | null {
  if (person?.kind === "AuthCenter") return "AuthCenter";
  const name = person?.kind === "Person" ? person.name ?? person.email : null;
  return name && inSentence(name);
}

/** What happened, in a sentence; null for a kind that this version of the panel does not know. */
export function activityText({ kind, actor, person, applicationName, detail }: ActivityEvent): string | null {
  if (!Object.hasOwn(SENTENCES, kind)) return null;
  const words: Words = {
    who: nameOf(actor ?? person) ?? "Persona que ya no está", whom: nameOf(person) ?? "una persona que ya no está", app: applicationName ? inSentence(applicationName) : "la aplicación",
    detail: detail ? inSentence(detail) : "", ofTeam: applicationName === null, own: actor === null, byAuthCenter: actor?.kind === "AuthCenter"
  };
  return `${SENTENCES[kind]!(words)}.`;
}

export interface ActivityDay {
  title: string;
  events: { event: ActivityEvent; text: string }[];
}

/** The events that can be told, by days of whoever reads, in the order in which they come. */
export function byDay(events: ActivityEvent[], now = new Date()): ActivityDay[] {
  const yesterday = new Date(now.getFullYear(), now.getMonth(), now.getDate() - 1);
  const near = new Map([[longDate(now), "Hoy, "], [longDate(yesterday), "Ayer, "]]);
  const days: ActivityDay[] = [];
  for (const event of events) {
    const text = activityText(event);
    if (!text) continue;
    const day = longDate(event.at);
    const title = `${near.get(day) ?? ""}${day}`;
    if (days.at(-1)?.title !== title) days.push({ title, events: [] });
    days.at(-1)!.events.push({ event, text });
  }
  return days;
}

/** The limit of this page is of a minute, unlike those of the changes. */
export function describeActivityError(error: unknown): string {
  return error instanceof ApiError && error.status === 429 ? "Pediste muchas páginas seguidas. Espera un minuto y vuelve a intentarlo." : describeError(error);
}
