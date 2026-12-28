import { ApiError } from "../../api/client";
import { errorMessage } from "../../api/errors";
import type { OrganizationDetail, OrganizationDomainState, OrganizationStatus } from "../../api/types";

export type OrganizationAction = "suspend" | "reactivate" | "reopen" | "appoint";

/** The purpose of the identity proof that every change needs. */
export const CHANGE_PURPOSE = "admin.organization.change";

const STATUSES: Record<OrganizationStatus, { label: string; tone: "active" | "warning" | "inactive" }> = {
  Active: { label: "Activa", tone: "active" },
  Suspended: { label: "Suspendida", tone: "warning" },
  Closed: { label: "Cerrada", tone: "inactive" }
};

export function organizationStatus(status: OrganizationStatus) {
  return STATUSES[status] ?? { label: status, tone: "inactive" as const };
}

const DOMAIN_STATES: Record<OrganizationDomainState, { label: string; tone: "active" | "warning" | "inactive" }> = {
  Pending: { label: "Sin comprobar", tone: "inactive" },
  Verified: { label: "Comprobado", tone: "active" },
  Lost: { label: "Ya no está comprobado", tone: "warning" }
};

/** With the words of the organizations panel. */
export function domainState({ state, losesOn }: Pick<OrganizationDetail["domains"][number], "state" | "losesOn">) {
  if (losesOn) return { label: "Por revisar", tone: "warning" as const };
  return DOMAIN_STATES[state] ?? { label: state, tone: "inactive" as const };
}

const ACTIONS: Record<OrganizationStatus, OrganizationAction[]> = {
  Active: ["appoint", "suspend"],
  Suspended: ["reactivate", "appoint"],
  // Closing first does not avoid being suspended.
  Closed: ["reopen", "suspend"]
};

/** The changes that the server accepts in each state. */
export function allowedActions(status: OrganizationStatus): OrganizationAction[] {
  return ACTIONS[status] ?? [];
}

interface ActionTexts {
  /** The button that opens the dialog. */
  open: string;
  title: string;
  /** What the action causes. */
  detail: string;
  confirm: string;
  reasonHelp: string;
  done: (email: string) => string;
}

const PRIVATE_REASON = "Queda en el historial; el equipo de la empresa no lo ve.";

export function actionTexts(action: OrganizationAction, name: string, status: OrganizationStatus): ActionTexts {
  switch (action) {
    case "suspend":
      return {
        open: "Suspender",
        title: `Suspender ${name}`,
        detail: status === "Closed"
          ? "Sus aplicaciones ya están apagadas. Su equipo verá otra vez la empresa, sin poder cambiar nada, y no podrá reabrirse: sólo un administrador de AuthCenter puede reactivarla."
          : "Se apagan sus aplicaciones: nadie puede entrar en ellas y quien ya está dentro sale en cuanto vence su acceso. Su equipo sigue viendo la empresa, pero no puede cambiar nada, y quien la administra no puede crear otra. Podrás reactivarla después.",
        confirm: "Suspender",
        reasonHelp: "El equipo de la empresa verá este motivo.",
        done: () => `${name} quedó suspendida.`
      };
    case "reactivate":
      return {
        open: "Reactivar",
        title: `Reactivar ${name}`,
        detail: "Se encienden las aplicaciones que se apagaron al suspenderla, o al cerrarla si se cerró antes; las que ya estaban apagadas antes siguen así. Las personas tendrán que iniciar sesión de nuevo y su equipo podrá volver a hacer cambios.",
        confirm: "Reactivar",
        reasonHelp: PRIVATE_REASON,
        done: () => `${name} quedó activa.`
      };
    case "reopen":
      return {
        open: "Reabrir",
        title: `Reabrir ${name}`,
        detail: "Se encienden las aplicaciones que se apagaron al cerrarla; las que ya estaban apagadas antes siguen así. Las personas tendrán que iniciar sesión de nuevo y su equipo volverá a ver la empresa y a administrarla.",
        confirm: "Reabrir",
        reasonHelp: PRIVATE_REASON,
        done: () => `${name} quedó activa.`
      };
    case "appoint":
      return {
        open: "Nombrar administrador",
        title: `Nombrar administrador de ${name}`,
        detail: "Esa persona podrá administrar la empresa y su equipo. Si todavía no es parte de la empresa, entrará en ella. Al confirmar, todo el equipo recibirá un correo con su nombre.",
        confirm: "Nombrar",
        reasonHelp: PRIVATE_REASON,
        done: (email) => `${email} ya administra «${name}».`
      };
  }
}

export interface ChangeValues {
  email: string;
  reason: string;
}

export type ChangeErrors = Partial<ChangeValues>;

export const MAX_REASON = 500;

export function validateChange(action: OrganizationAction, values: ChangeValues): { ok: true; payload: { email?: string; reason: string } } | { ok: false; errors: ChangeErrors } {
  const email = values.email.trim();
  const reason = values.reason.trim();
  const errors: ChangeErrors = {};
  if (action === "appoint" && !/^[^\s@]+@[^\s@]+$/.test(email)) errors.email = "Escribe un correo válido.";
  if (!reason) errors.reason = "Escribe el motivo.";
  else if (reason.length > MAX_REASON) errors.reason = `El motivo puede tener hasta ${MAX_REASON} caracteres.`;
  if (Object.keys(errors).length > 0) return { ok: false, errors };
  return { ok: true, payload: action === "appoint" ? { email, reason } : { reason } };
}

const MESSAGES: Record<string, string> = {
  ORGANIZATION_NOT_FOUND: "La empresa no existe o ya fue eliminada.",
  ORGANIZATION_STATE_INVALID: "La empresa cambió de estado, así que no se hizo el cambio.",
  USER_NOT_ELIGIBLE: "Esa persona no puede administrar la empresa: necesita una cuenta de AuthCenter activa y con el correo confirmado. Revisa el correo o pídele que se registre y lo confirme.",
  USER_ALREADY_ADMINISTRATOR: "Esa persona ya es administradora de la empresa.",
  PANEL_ACCESS_WITHDRAWN: "A esa persona se le retiró el acceso al panel de empresas, así que no podría entrar. Devuélveselo en su página de usuario y vuelve a nombrarla.",
  ACCOUNT_LOCKED: "Hubo demasiados intentos fallidos. Espera unos minutos y vuelve a intentarlo.",
  REAUTHENTICATION_REQUIRED: "La confirmación caducó. Escribe tu contraseña otra vez.",
  RATE_LIMIT_EXCEEDED: "Hay demasiadas solicitudes. Espera un momento e inténtalo de nuevo.",
  IDEMPOTENCY_KEY_IN_PROGRESS: "El cambio todavía se está haciendo. Espera un momento antes de volver a intentarlo.",
  IDEMPOTENCY_KEY_REUSED: "No se pudo repetir la solicitud. Cierra esta ventana y vuelve a empezar."
};

export function describeOrganizationError(error: unknown): string {
  return errorMessage(error, MESSAGES);
}

/** The organization changed since it was read: trying again makes no sense before seeing it. */
export function isOutdated(error: unknown): boolean {
  return error instanceof ApiError && (error.status === 412 || error.code === "ORGANIZATION_STATE_INVALID" || error.code === "CONCURRENCY_CONFLICT");
}

/** The filters of the list, from the address. */
export function organizationFilters(params: URLSearchParams) {
  const status = params.get("status") ?? "";
  const withoutAdministrator = params.get("withoutAdministrator") ?? "";
  const pageSize = Number(params.get("pageSize"));
  return {
    search: params.get("search") ?? "",
    status: status in STATUSES ? status : "",
    withoutAdministrator: ["true", "false"].includes(withoutAdministrator) ? withoutAdministrator : "",
    page: Math.max(1, Number(params.get("page")) || 1),
    pageSize: [20, 50, 100].includes(pageSize) ? pageSize : 20
  };
}
