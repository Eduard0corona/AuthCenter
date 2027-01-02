/** What the events of companies and of whoever enters their applications say in plain words. Of any other, the System Log only gives the code. */
const EVENT_NAMES: Record<string, string> = {
  ORGANIZATION_CREATED: "Empresa creada",
  ORGANIZATION_SUSPENDED: "Empresa suspendida",
  ORGANIZATION_REACTIVATED: "Empresa reactivada",
  ORGANIZATION_CLOSED: "Empresa cerrada",
  ORGANIZATION_REOPENED: "Empresa reabierta",
  ORGANIZATION_MEMBER_JOINED: "Alguien entró en el equipo de una empresa",
  ORGANIZATION_MEMBER_ROLE_CHANGED: "Papel cambiado en el equipo de una empresa",
  ORGANIZATION_MEMBER_REMOVED: "Alguien dejó de estar en el equipo de una empresa",
  ORGANIZATION_ADMINISTRATOR_APPOINTED: "Administrador de una empresa nombrado desde la consola",
  ORGANIZATION_APPLICATION_CREATED: "Una empresa creó una aplicación",
  ORGANIZATION_APPLICATION_UPDATED: "Una empresa cambió el nombre de su aplicación o quién entra",
  ORGANIZATION_APPLICATION_CONNECTION_CHANGED: "Una empresa cambió las direcciones de su aplicación",
  ORGANIZATION_APPLICATION_ACCESS_CHANGED: "Una empresa cambió cómo se entra en su aplicación",
  ORGANIZATION_APPLICATION_APPEARANCE_CHANGED: "Una empresa cambió la apariencia de su aplicación",
  ORGANIZATION_APPLICATION_SECRET_ROTATED: "Una empresa cambió el secreto de su aplicación",
  ORGANIZATION_APPLICATION_ACTIVATED: "Una empresa reactivó su aplicación",
  ORGANIZATION_APPLICATION_DEACTIVATED: "Una empresa desactivó su aplicación",
  ORGANIZATION_APPLICATION_PROMOTED: "Una empresa pasó su aplicación a producción",
  ORGANIZATION_DOMAIN_ADDED: "Una empresa añadió un dominio",
  ORGANIZATION_DOMAIN_VERIFIED: "Una empresa comprobó un dominio",
  ORGANIZATION_DOMAIN_LOST: "Una empresa perdió un dominio comprobado",
  ORGANIZATION_DOMAIN_REMOVED: "Una empresa quitó un dominio",
  ORGANIZATION_SIGN_ON_SAVED: "Una empresa guardó su proveedor de identidad",
  ORGANIZATION_SIGN_ON_DRAFT_DISCARDED: "Una empresa descartó el proveedor de identidad que preparaba",
  ORGANIZATION_SIGN_ON_TESTED: "Una empresa probó su proveedor de identidad",
  ORGANIZATION_SIGN_ON_ACTIVATED: "Una empresa activó el inicio de sesión con su proveedor",
  ORGANIZATION_SIGN_ON_CHANGED: "Una empresa cambió cómo se entra con su proveedor",
  ORGANIZATION_SIGN_ON_DEACTIVATED: "Una empresa desactivó el inicio de sesión con su proveedor",
  ORGANIZATION_INVITATION_SENT: "Una empresa envió una invitación",
  ORGANIZATION_INVITATION_CANCELED: "Una empresa canceló una invitación",
  ORGANIZATION_PERSON_REMOVED: "Una empresa quitó a una persona de su aplicación",
  ORGANIZATION_PERSON_ROLES_CHANGED: "Una empresa cambió los roles de una persona en su aplicación",
  ORGANIZATION_ROLE_CREATED: "Una empresa creó un rol en su aplicación",
  ORGANIZATION_ROLE_DELETED: "Una empresa borró un rol de su aplicación",

  APPLICATION_JOIN_OFFERED: "Se ofreció entrar en el panel de empresas",
  APPLICATION_JOINED: "Alguien aceptó entrar en una aplicación",
  APPLICATION_LEFT: "Alguien salió de una aplicación de una empresa",
  APPLICATION_SIGNED_OUT: "Alguien cerró su sesión en una aplicación de una empresa",

  EMAIL_CONFIRMED: "Correo confirmado",
  EMAIL_CONFIRMATION_RESENT: "Correo de confirmación enviado otra vez",
  ACCOUNT_TAKEN_BACK: "Cuenta sin confirmar devuelta al dueño del correo",
  CHANGE_PASSWORD: "Contraseña cambiada",
  REQUEST_EMAIL_CHANGE: "Cambio de correo pedido",
  CONFIRM_EMAIL_CHANGE: "Cambio de correo confirmado",
  DELETE_ACCOUNT: "Cuenta borrada por su dueño"
};

export function eventName(action: string): string | null {
  return Object.hasOwn(EVENT_NAMES, action) ? EVENT_NAMES[action]! : null;
}
