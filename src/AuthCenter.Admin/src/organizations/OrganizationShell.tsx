import { useQuery, useQueryClient } from "@tanstack/react-query";
import { Suspense, useEffect, useRef, useState } from "react";
import { Link, Navigate, NavLink, Outlet, useLocation, useParams } from "react-router-dom";
import { apiRequest } from "../api/client";
import type { Organization } from "../api/types";
import { PageState } from "../components/PageState";
import { LoadError } from "./LoadError";
import { forgetOrganization, isIdentifier, isNoLongerMember, ORGANIZATION_LIST, organizationKey } from "./organizations";
import type { Departure, NewSecret, OrganizationContext } from "./useOrganization";

/** Around the pages of one organization: reads it, and says so when the person no longer belongs to it. */
export function OrganizationShell() {
  const { organizationId } = useParams();
  return isIdentifier(organizationId) ? <Membership key={organizationId} organizationId={organizationId} /> : <NotAMember />;
}

function Membership({ organizationId }: { organizationId: string }) {
  const [departure, setDeparture] = useState<{ why: Departure; name: string } | null>(null);
  // The pages are gone before their data is dropped, so none of them asks for it again.
  if (departure) return <Departed organizationId={organizationId} {...departure} />;
  return <OpenOrganization organizationId={organizationId} onDepart={(why, name) => setDeparture({ why, name })} />;
}

function OpenOrganization({ organizationId, onDepart }: { organizationId: string; onDepart: (why: Departure, name: string) => void }) {
  const { pathname } = useLocation();
  const [secret, showSecret] = useState<NewSecret | null>(null);
  const query = useQuery({
    queryKey: organizationKey(organizationId),
    queryFn: ({ signal }) => apiRequest<Organization>(`/api/organizations/${organizationId}`, { signal })
  });
  const notMember = isNoLongerMember(query.error);
  useEffect(() => { if (notMember) onDepart("notMember", ""); }, [notMember, onDepart]);

  if (query.isPending || notMember) return <PageState title="Abriendo la empresa" busy />;
  if (!query.data) return <LoadError title="No pudimos abrir la empresa" error={query.error} onRetry={() => void query.refetch()} />;

  const organization = query.data;
  const active = organization.status === "Active";
  const context: OrganizationContext = {
    organization,
    canManage: active && organization.role === "Administrator",
    depart: (why) => onDepart(why, organization.name),
    secret, showSecret
  };
  return (
    <>
      <nav className="panel-nav" aria-label="Empresa">
        <div>
          <NavLink to={`/${organizationId}`} end className={({ isActive }) => isActive || pathname.startsWith(`/${organizationId}/aplicaciones`) ? "active" : ""}>Aplicaciones</NavLink>
          <NavLink to={`/${organizationId}/equipo`}>Equipo</NavLink>
          <NavLink to={`/${organizationId}/dominios`}>Dominios</NavLink>
          <NavLink to={`/${organizationId}/actividad`}>Actividad</NavLink>
        </div>
        <Link to={ORGANIZATION_LIST}>Cambiar de empresa</Link>
      </nav>
      {active ? null : (
        <div className="alert alert--warning panel-notice">
          <p><strong>Esta empresa está suspendida.</strong> Puedes consultarla, pero no cambiar nada.</p>
          {organization.statusReason ? <p>Motivo: <span>{organization.statusReason}</span></p> : null}
        </div>
      )}
      <Suspense fallback={<PageState title="Abriendo la página" busy />}><Outlet context={context} /></Suspense>
    </>
  );
}

function Departed({ organizationId, why, name }: { organizationId: string; why: Departure; name: string }) {
  const queryClient = useQueryClient();
  useEffect(() => forgetOrganization(queryClient, organizationId), [organizationId, queryClient]);
  if (why === "notMember") return <NotAMember />;
  return <Navigate to={ORGANIZATION_LIST} replace state={{ notice: why === "closed" ? `${name} quedó cerrada.` : `Saliste de «${name}».` }} />;
}

function NotAMember() {
  // It takes the place of a page or a dialog that had the focus.
  const notice = useRef<HTMLDivElement>(null);
  useEffect(() => notice.current?.focus(), []);
  return (
    <div className="panel-focus" ref={notice} tabIndex={-1}>
      <PageState tone="forbidden" title="No encontramos esta empresa" detail="La empresa no existe o ya no perteneces a ella." action={<Link className="button" to="/">Ir a tus empresas</Link>} />
    </div>
  );
}
