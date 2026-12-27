import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useState } from "react";
import { Link, Navigate, useLocation, useNavigate, useSearchParams } from "react-router-dom";
import { apiRequest } from "../api/client";
import type { Organization, OrganizationHome } from "../api/types";
import { useSession } from "../auth/session";
import { Icon } from "../components/Icon";
import { PageHeader } from "../components/PageHeader";
import { PageState } from "../components/PageState";
import { CreateOrganizationForm } from "./CreateOrganizationForm";
import { LoadError } from "./LoadError";
import { creationBlockedReason, homeKey, organizationKey, roleLabel } from "./organizations";

/** Choosing an organization or creating one. Whoever has a single one goes straight to it, unless they ask for the list. */
export function HomePage() {
  const { user } = useSession();
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const [search] = useSearchParams();
  const notice = (useLocation().state as { notice?: string } | null)?.notice;
  const [formOpen, setFormOpen] = useState(false);
  const [refused, setRefused] = useState(false);
  const home = useQuery({ queryKey: homeKey, queryFn: ({ signal }) => apiRequest<OrganizationHome>("/api/organizations", { signal }) });

  if (home.isPending) return <PageState title="Cargando tus empresas" busy />;
  if (!home.data) return <LoadError title="No pudimos cargar tus empresas" error={home.error} onRetry={() => void home.refetch()} />;

  const { canCreate, creationBlockedCode, organizations } = home.data;
  const [only] = organizations;
  if (only && organizations.length === 1 && !search.has("elegir")) return <Navigate to={`/${only.id}`} replace />;

  async function openCreated(created: Organization): Promise<void> {
    queryClient.setQueryData(organizationKey(created.id), created);
    queryClient.setQueryData<OrganizationHome>(homeKey, (current) => current && { ...current, organizations: [...current.organizations, created] });
    // Whether another one may be created has to be read again.
    await queryClient.invalidateQueries({ queryKey: homeKey, refetchType: "none" });
    await navigate(`/${created.id}`, { replace: true });
  }

  const title = only ? "Tus empresas" : canCreate ? "Crea tu empresa" : "Todavía no tienes empresas";
  const description = only ? "Elige con cuál quieres trabajar." : canCreate ? "Quedarás como su administrador." : undefined;
  return (
    <>
      <PageHeader
        title={title}
        {...(description ? { description } : {})}
        actions={only && canCreate && !formOpen ? <button className="button button--secondary" type="button" onClick={() => setFormOpen(true)}>Crear otra empresa</button> : null}
      />
      {notice ? <p className="alert alert--success" role="status">{notice}</p> : null}
      {only ? (
        <ul className="panel-list" aria-label="Tus empresas">
          {organizations.map((organization) => (
            <li key={organization.id}>
              <Link className="module-card" to={`/${organization.id}`}>
                <span className="module-card__icon"><Icon name="group" /></span>
                <span className="module-card__text">
                  <strong>{organization.name}</strong>
                  <span>{roleLabel(organization.role)}{organization.status === "Suspended" ? " · Suspendida" : ""}</span>
                </span>
                <Icon name="arrow" className="module-card__arrow" />
              </Link>
            </li>
          ))}
        </ul>
      ) : null}
      {canCreate
        ? only && !formOpen ? null : <CreateOrganizationForm home={home.data} additional={Boolean(only)} onCreated={openCreated} onRefused={async () => { setRefused(true); await home.refetch(); }} />
        : <p className="alert alert--info" role={refused ? "alert" : undefined}>{creationBlockedReason(creationBlockedCode)}</p>}
      {only ? null : <p className="muted panel-hint">Entraste con la cuenta <strong>{user.email ?? user.name}</strong>. Si esperabas ver una empresa, comprueba que sea la correcta.</p>}
    </>
  );
}
