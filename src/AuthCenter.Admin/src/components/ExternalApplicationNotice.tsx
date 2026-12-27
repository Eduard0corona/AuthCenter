import { Link } from "react-router-dom";
import type { ApplicationOwner } from "../api/catalog";
import { useSession } from "../auth/session";

/** Why something of an organization's application cannot be changed here; nothing when it is internal. */
export function ExternalApplicationNotice({ owner }: { owner: ApplicationOwner | null }) {
  const { permissions } = useSession();
  if (!owner) return null;
  const name = permissions.has("AUTHCENTER_ORGANIZATIONS_READ") ? <Link to={`/organizations/${owner.id}`}>{owner.name}</Link> : owner.name;
  // Many company names already end with a period: «S.A. de C.V.»
  return <p className="alert alert--info">Esta aplicación es de {name}{owner.name.endsWith(".") ? " " : ". "}Sólo su equipo la cambia{permissions.has("AUTHCENTER_ORGANIZATIONS_WRITE") ? "; tú puedes suspender la empresa." : "."}</p>;
}

/** The organization of an external record, in a list. */
export function OwnerLabel({ owner }: { owner: ApplicationOwner | null }) {
  return owner ? <span className="cell-detail">Empresa: {owner.name}</span> : null;
}
