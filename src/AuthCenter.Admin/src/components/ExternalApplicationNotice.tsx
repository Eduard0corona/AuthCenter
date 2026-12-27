import { Link } from "react-router-dom";
import type { ApplicationOwner } from "../api/catalog";
import { useSession } from "../auth/session";

/** Why something of an organization's application cannot be changed here; nothing when it is internal. */
export function ExternalApplicationNotice({ owner, subject = "Esta aplicación" }: { owner: ApplicationOwner | null; /** Which application, where the page is not about a single one. */ subject?: string }) {
  const { permissions } = useSession();
  if (!owner) return null;
  const name = permissions.has("AUTHCENTER_ORGANIZATIONS_READ") ? <Link to={`/organizations/${owner.id}`}>{owner.name}</Link> : owner.name;
  // Many company names already end with a period: «S.A. de C.V.»
  return <p className="alert alert--info">{subject} es de {name}{owner.name.endsWith(".") ? " " : ". "}Sólo su equipo la cambia{permissions.has("AUTHCENTER_ORGANIZATIONS_WRITE") ? "; tú puedes suspender la empresa." : "."}</p>;
}

/** The organization of an external record, in a list. */
export function OwnerLabel({ owner }: { owner: ApplicationOwner | null }) {
  return owner ? <span className="cell-detail">Empresa: {owner.name}</span> : null;
}

/** Why actions are missing when it could not be known which applications are external. */
export function OwnersUnavailable({ onRetry }: { onRetry: () => void }) {
  return <div className="alert alert--error save-error" role="alert">
    <p>No pudimos comprobar qué aplicaciones son de una empresa, así que faltan las acciones que dependen de eso.</p>
    <button className="button button--small button--secondary" type="button" onClick={onRetry}>Reintentar</button>
  </div>;
}
