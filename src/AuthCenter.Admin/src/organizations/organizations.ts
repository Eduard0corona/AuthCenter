import type { QueryClient } from "@tanstack/react-query";
import { ApiError } from "../api/client";
import { isNetworkError, isStaleBuildError } from "../api/errors";
import type { OrganizationMember, OrganizationRole } from "../api/types";

/** The application this panel signs in to. */
export const PANEL_APPLICATION_CODE = "AUTHCENTER_ORGANIZATIONS";

/** The list of organizations, also for whoever has a single one (the plain home opens it). */
export const ORGANIZATION_LIST = "/?elegir=1";

export const homeKey = ["organizations"];
export const organizationKey = (organizationId: string) => ["organization", organizationId];
export const membersKey = (organizationId: string) => ["organization", organizationId, "members"];

/** Drops everything known about an organization the person can no longer see. */
export function forgetOrganization(queryClient: QueryClient, organizationId: string): void {
  queryClient.removeQueries({ queryKey: organizationKey(organizationId) });
  queryClient.removeQueries({ queryKey: homeKey });
}

/** Of an organization or an application. */
export function isIdentifier(value: string | undefined): value is string {
  return /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(value ?? "");
}

export function roleLabel(role: OrganizationRole): string {
  return role === "Administrator" ? "Administrador" : "Lector";
}

/** The address of a document, when it is one that may be opened. */
export function httpsUrl(value: string | null | undefined): string | null {
  return value && URL.canParse(value) && new URL(value).protocol === "https:" ? value : null;
}

export const NAME_RULE = "Usa de 2 a 100 caracteres, sin enlaces ni la palabra AuthCenter.";

/** The rule about links is the server's alone. */
export function nameError(name: string): string | null {
  const { length } = name.trim();
  return length >= 2 && length <= 100 ? null : NAME_RULE;
}

/** Letters written from right to left, and the marks that turn the text around. */
const TURNS_TEXT = /[\u0590-\u08ff\u200f\u202a-\u202e\u2066-\u2069\ufb1d-\ufeff]/;

/** Somebody else's name inside a sentence, whose order it must not change. */
export function inSentence(name: string): string {
  return TURNS_TEXT.test(name) ? `\u2068${name.replace(/[\u202a-\u202e\u2066-\u2069]/g, "")}\u2069` : name;
}

export interface CreationAttempt {
  body: string;
  key: string;
}

/** Sending the same request again keeps its key, so the server creates one organization. */
export function creationAttempt(previous: CreationAttempt | null, body: string): CreationAttempt {
  return previous?.body === body ? previous : { body, key: crypto.randomUUID() };
}

/** Whether the request may have reached the server, or still be running there, without an answer. */
export function mayHaveBeenCreated(error: unknown): boolean {
  return !(error instanceof ApiError) || error.kind === "transient" || error.code === "IDEMPOTENCY_KEY_IN_PROGRESS";
}

/** Whether taking this member away would leave the organization without an administrator who can open the panel. */
export function isOnlyAdministrator(members: OrganizationMember[], member: OrganizationMember): boolean {
  return member.role === "Administrator"
    && !members.some((other) => other.userId !== member.userId && other.role === "Administrator" && other.canOpenPanel);
}

const IDENTITY_REFUSALS = ["INVALID_REAUTHENTICATION", "ACCOUNT_LOCKED"];

/** No session, or that of another application. A wrong password also answers 401, but the session goes on. */
export function needsSignIn(status: number, errorCode: string | undefined): boolean {
  return errorCode === "ORGANIZATION_SIGN_IN_REQUIRED" || (status === 401 && !IDENTITY_REFUSALS.includes(errorCode ?? ""));
}

export function isNoLongerMember(error: unknown): boolean {
  return error instanceof ApiError && error.code === "ORGANIZATION_NOT_FOUND";
}

const OUTDATED = [
  "ORGANIZATION_ROLE_REQUIRED", "ORGANIZATION_SUSPENDED", "ORGANIZATION_MEMBER_NOT_FOUND", "LAST_ORGANIZATION_ADMINISTRATOR", "CONCURRENCY_CONFLICT",
  "APPLICATION_NOT_FOUND", "APPLICATION_LIMIT_REACHED", "APPLICATION_TOTAL_LIMIT_REACHED", "APPLICATION_NOT_READY", "APPLICATION_INACTIVE", "DOMAIN_NOT_FOUND", "DOMAIN_LIMIT_REACHED",
  "INVITATION_NOT_FOUND", "PERSON_NOT_FOUND", "ROLE_NOT_FOUND"
];

/** Whether the change was refused because the page no longer shows how things are. */
export function isOutdated(error: unknown): boolean {
  return error instanceof ApiError && OUTDATED.includes(error.code);
}

const CREATION_BLOCKED: Record<string, string> = {
  ORGANIZATIONS_DISABLED: "Por ahora no se pueden crear empresas nuevas. Las que ya existen siguen funcionando.",
  EMAIL_NOT_CONFIRMED: "Confirma tu correo antes de crear una empresa: abre el enlace del mensaje que te enviamos al registrarte.",
  ORGANIZATION_CREATION_BLOCKED: "Administras una empresa suspendida. Mientras siga así, no puedes crear otra.",
  ORGANIZATION_LIMIT_REACHED: "Ya administras el máximo de empresas que puede tener una persona. Para crear otra, antes cierra una o deja de administrarla."
};

/** The title of a page that could not load because the panel was updated while it was open. */
export const UPDATED_TITLE = "Hay una versión nueva del panel";

export function creationBlockedReason(code: string | null): string {
  return CREATION_BLOCKED[code ?? ""] ?? "Por ahora no puedes crear una empresa. Inténtalo más tarde.";
}

const MESSAGES: Record<string, string> = {
  ...CREATION_BLOCKED,
  VALIDATION_FAILED: NAME_RULE,
  IDEMPOTENCY_KEY_IN_PROGRESS: "Tu empresa todavía se está creando. Espera un momento y vuelve a intentarlo.",
  ORGANIZATION_SIGN_IN_REQUIRED: "Vuelve a iniciar sesión para continuar.",
  ORGANIZATION_ROLE_REQUIRED: "Ya no administras esta empresa, así que no puedes hacer este cambio.",
  ORGANIZATION_SUSPENDED: "No se hizo el cambio: la empresa está suspendida.",
  ORGANIZATION_MEMBER_NOT_FOUND: "Esa persona ya no pertenece a la empresa.",
  LAST_ORGANIZATION_ADMINISTRATOR: "No se hizo el cambio: la empresa se quedaría sin nadie que la administre.",
  CONCURRENCY_CONFLICT: "Alguien cambió el equipo mientras tanto. Ya ves la lista actual: revísala antes de volver a intentarlo.",
  INVALID_REAUTHENTICATION: "La contraseña no es correcta.",
  ACCOUNT_LOCKED: "Hubo demasiados intentos fallidos. Espera unos minutos y vuelve a intentarlo.",
  REAUTHENTICATION_REQUIRED: "La confirmación caducó. Escribe tu contraseña otra vez.",
  RATE_LIMIT_EXCEEDED: "Llegaste al límite de intentos. Vuelve a intentarlo más tarde.",
  SESSION_CHANGED: "La sesión cambió en otra pestaña. Recarga la página para continuar.",
  INVALID_CSRF_TOKEN: "Tu sesión se renovó. Vuelve a intentarlo."
};

/** What to tell the person about a failure: the server's texts are in English and never shown. */
export function describeError(error: unknown): string {
  if (isStaleBuildError(error)) return "El panel se actualizó mientras estaba abierto. Recarga la página para continuar.";
  if (isNetworkError(error)) return "No pudimos conectar con AuthCenter. Revisa tu conexión e inténtalo de nuevo.";
  if (!(error instanceof ApiError)) return "No pudimos completar la operación. Inténtalo de nuevo.";
  const known = MESSAGES[error.code];
  if (known) return known;
  const text = error.kind === "transient"
    ? "AuthCenter no está disponible en este momento. Inténtalo de nuevo en unos minutos."
    : "No pudimos completar la operación. Inténtalo de nuevo.";
  return error.traceId ? `${text} Referencia: ${error.traceId}` : text;
}
