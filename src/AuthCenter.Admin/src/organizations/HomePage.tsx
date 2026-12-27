import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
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
  const location = useLocation();
  const [notice] = useState(() => (location.state as { notice?: string } | null)?.notice);
  const [form, setForm] = useState<"unopened" | "open" | "cancelled">("unopened");
  const openForm = useRef<HTMLButtonElement>(null);
  const [refused, setRefused] = useState(false);
  const home = useQuery({ queryKey: homeKey, queryFn: ({ signal }) => apiRequest<OrganizationHome>("/api/organizations", { signal }) });

  // The browser keeps the state of an address: it would say it again on reload or on coming back.
  useEffect(() => {
    if (location.state) void navigate({ pathname: location.pathname, search: location.search }, { replace: true, state: null });
  }, [location, navigate]);
  useEffect(() => { if (form === "cancelled") openForm.current?.focus(); }, [form]);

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

  async function lookForNew(): Promise<boolean | null> {
    const known = new Set(organizations.map((organization) => organization.id));
    const { data, isError } = await home.refetch();
    return isError || !data ? null : data.organizations.some((organization) => !known.has(organization.id));
  }

  const title = only ? "Tus empresas" : canCreate ? "Crea tu empresa" : "Todavía no tienes empresas";
  const description = only ? "Elige con cuál quieres trabajar." : canCreate ? "Quedarás como su administrador." : undefined;
  return (
    <>
      <PageHeader
        title={title}
        {...(description ? { description } : {})}
        actions={only && canCreate && form !== "open" ? <button ref={openForm} className="button button--secondary" type="button" onClick={() => setForm("open")}>Crear otra empresa</button> : null}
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
        ? only && form !== "open" ? null : (
          <CreateOrganizationForm
            home={home.data} additional={Boolean(only)} onCreated={openCreated} onRefused={async () => { setRefused(true); await home.refetch(); }} onUnanswered={lookForNew}
            {...(only ? { onCancel: () => setForm("cancelled") } : {})}
          />
        )
        : <p className="alert alert--info" role={refused ? "alert" : undefined}>{creationBlockedReason(creationBlockedCode)}</p>}
      {only ? null : <p className="muted panel-hint">Entraste con la cuenta <strong>{user.email ?? user.name}</strong>. Si esperabas ver una empresa, comprueba que sea la correcta.</p>}
    </>
  );
}
