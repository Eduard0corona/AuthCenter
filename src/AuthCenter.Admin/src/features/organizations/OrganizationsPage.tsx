import { keepPreviousData, useQuery } from "@tanstack/react-query";
import { useCallback } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { apiRequest } from "../../api/client";
import type { OrganizationListItem, PagedResult } from "../../api/types";
import { DebouncedTextField } from "../../components/DebouncedTextField";
import { PageHeader } from "../../components/PageHeader";
import { PageState } from "../../components/PageState";
import { Pagination } from "../../components/Pagination";
import { buildQuery, formatDate } from "../../utils/format";
import { describeOrganizationError, organizationFilters } from "./organizations";
import { OrganizationStatusBadge } from "./OrganizationStatusBadge";

export default function OrganizationsPage() {
  const [params, setParams] = useSearchParams();
  const filters = organizationFilters(params);
  const organizations = useQuery({
    queryKey: ["organizations", filters],
    placeholderData: keepPreviousData,
    queryFn: ({ signal }) => apiRequest<PagedResult<OrganizationListItem>>(`/api/organization-administration?${buildQuery(filters)}`, { signal })
  });
  const update = useCallback((name: string, value: string, replace = false) => {
    setParams((current) => {
      const next = new URLSearchParams(current);
      if (value) next.set(name, value); else next.delete(name);
      if (name !== "page") next.delete("page");
      return next;
    }, { replace });
  }, [setParams]);
  const commitSearch = useCallback((value: string) => update("search", value, true), [update]);
  const filtered = Boolean(filters.search || filters.status || filters.withoutAdministrator);
  const data = organizations.data;

  return <>
    <PageHeader eyebrow="Empresas" title="Empresas" description="Las que se registraron en AuthCenter, con su equipo y sus aplicaciones. Ábrelas para suspenderlas, reactivarlas o nombrar a quien las administre." />
    <section className="toolbar toolbar--wide" aria-label="Filtros de empresas">
      <DebouncedTextField label="Buscar" value={filters.search} onCommit={commitSearch} placeholder="Nombre o correo" />
      <label className="field"><span>Estado</span><select value={filters.status} onChange={(event) => update("status", event.target.value)}><option value="">Todos</option><option value="Active">Activas</option><option value="Suspended">Suspendidas</option><option value="Closed">Cerradas</option></select></label>
      <label className="field"><span>Administración</span><select value={filters.withoutAdministrator} onChange={(event) => update("withoutAdministrator", event.target.value)}><option value="">Todas</option><option value="true">Sin administrador</option><option value="false">Con administrador</option></select></label>
    </section>
    {organizations.isPending ? <PageState title="Cargando empresas" busy /> : null}
    {organizations.isError ? <PageState title="No pudimos cargar las empresas" detail={describeOrganizationError(organizations.error)} tone="error" action={<button className="button" type="button" onClick={() => void organizations.refetch()}>Reintentar</button>} /> : null}
    {data && data.items.length === 0 ? <PageState title={filtered ? "Sin resultados" : "Todavía no hay empresas"} detail={filtered ? "No encontramos empresas con estos filtros." : "Aparecerán aquí cuando alguien cree una en el panel de empresas."} action={filtered ? <button className="button button--secondary" type="button" onClick={() => setParams({})}>Quitar filtros</button> : undefined} /> : null}
    {data?.items.length ? <>
      <div className="data-table" tabIndex={0} role="region" aria-label="Empresas, desplazamiento horizontal" aria-busy={organizations.isFetching || undefined}><table>
        <caption className="sr-only">Empresas</caption>
        <thead><tr><th scope="col">Empresa</th><th scope="col">Estado</th><th scope="col">Miembros</th><th scope="col">Aplicaciones</th><th scope="col">Creada</th><th scope="col"><span className="sr-only">Acciones</span></th></tr></thead>
        <tbody>{data.items.map((organization) => <tr key={organization.id}>
          <td><strong>{organization.name}</strong></td>
          <td><OrganizationStatusBadge status={organization.status} />{organization.hasAdministrator ? null : <> <span className="status-badge status-badge--warning">Sin administrador</span></>}</td>
          <td>{organization.memberCount}</td>
          <td>{organization.applicationCount}</td>
          <td>{formatDate(organization.createdAt)}</td>
          <td className="table-action"><Link className="button button--small button--secondary" to={`/organizations/${organization.id}`}>Abrir<span className="sr-only"> {organization.name}</span></Link></td>
        </tr>)}</tbody>
      </table></div>
      <Pagination page={data.page} pageSize={data.pageSize} totalCount={data.totalCount} totalPages={data.totalPages} onPageChange={(value) => update("page", String(value))} onPageSizeChange={(value) => update("pageSize", String(value))} />
    </> : null}
  </>;
}
