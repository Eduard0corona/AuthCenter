import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { lazy, Suspense, useState } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { applicationOwner } from "../../api/catalog";
import { apiRequest } from "../../api/client";
import { errorMessage } from "../../api/errors";
import type { ApplicationBranding, ApplicationSummary, PagedResult } from "../../api/types";
import { useSession } from "../../auth/session";
import { OwnerLabel } from "../../components/ExternalApplicationNotice";
import { OrganizationFilter } from "../../components/OrganizationFilter";
import { Logo } from "../../components/Logo";
import { PageHeader } from "../../components/PageHeader";
import { PageState } from "../../components/PageState";
import { Pagination } from "../../components/Pagination";
import { StatusBadge } from "../../components/StatusBadge";
import { buildQuery } from "../../utils/format";
import type { BrandingFormValues } from "./branding";

const BrandingDialog = lazy(() => import("./BrandingDialog").then((module) => ({ default: module.BrandingDialog })));

export default function ApplicationsPage() {
  const { permissions } = useSession();
  const canWrite = permissions.has("AUTHCENTER_APPLICATIONS_WRITE");
  const [params, setParams] = useSearchParams();
  const page = Math.max(1, Number(params.get("page")) || 1);
  const pageSize = [20, 50, 100].includes(Number(params.get("pageSize"))) ? Number(params.get("pageSize")) : 20;
  const canReadOrganizations = permissions.has("AUTHCENTER_ORGANIZATIONS_READ");
  const organizationId = canReadOrganizations ? params.get("organizationId") ?? "" : "";
  const [selected, setSelected] = useState<ApplicationSummary | null>(null);
  const [feedback, setFeedback] = useState("");
  const queryClient = useQueryClient();
  const applications = useQuery({
    queryKey: ["applications", page, pageSize, organizationId],
    queryFn: ({ signal }) => apiRequest<PagedResult<ApplicationSummary>>(`/api/applications?${buildQuery({ page, pageSize, organizationId })}`, { signal })
  });
  const updateBranding = useMutation({
    mutationFn: ({ id, values }: { id: string; values: BrandingFormValues }) => apiRequest<ApplicationBranding>(`/api/applications/${id}/branding`, {
      method: "PUT",
      body: JSON.stringify({
        ...values,
        logoUrl: values.logoUrl || null,
        supportUrl: values.supportUrl || null,
        privacyUrl: values.privacyUrl || null,
        termsUrl: values.termsUrl || null
      })
    }),
    onSuccess: async () => {
      setFeedback("El branding se actualizó sin perder enlaces existentes.");
      setSelected(null);
      await queryClient.invalidateQueries({ queryKey: ["applications"] });
    }
  });

  function update(name: "page" | "pageSize" | "organizationId", value: string): void {
    setParams((current) => {
      const next = new URLSearchParams(current);
      if (value) next.set(name, value); else next.delete(name);
      if (name !== "page") next.set("page", "1");
      return next;
    });
  }

  return (
    <>
      <PageHeader eyebrow="Aplicaciones" title="Aplicaciones y branding" description="Administra identidad, registro y autenticación desde rutas que puedes compartir." actions={canWrite ? <Link className="button" to="/applications/new">Nueva aplicación</Link> : undefined} />
      {canReadOrganizations ? <section className="toolbar" aria-label="Filtros de aplicaciones"><OrganizationFilter value={organizationId} onChange={(value) => update("organizationId", value)} /></section> : null}
      {feedback ? <p className="alert alert--success" role="status">{feedback}</p> : null}
      {applications.isPending ? <PageState title="Cargando aplicaciones" busy /> : null}
      {applications.isError ? <PageState title="No pudimos cargar aplicaciones" detail={errorMessage(applications.error)} tone="error" action={<button className="button" type="button" onClick={() => void applications.refetch()}>Reintentar</button>} /> : null}
      {applications.data && applications.data.items.length === 0 ? <PageState title="No hay aplicaciones" detail={organizationId ? "Esta empresa no tiene aplicaciones." : "Registra la primera aplicación."} /> : null}
      {applications.data?.items.length ? <><div className="application-grid">{applications.data.items.map((application) => (
        <article className="application-card" key={application.id}>
          <div className="application-card__heading"><span className="application-logo" style={{ background: application.branding?.backgroundColor ?? "#f8fafc", color: application.branding?.primaryColor ?? "#2563eb" }}><Logo src={application.branding?.logoUrl}>{application.code.slice(0, 2)}</Logo></span><StatusBadge active={application.isActive} activeLabel="Activa" inactiveLabel="Inactiva" /></div>
          <div><p className="eyebrow">{application.code}</p><h2>{application.branding?.displayName ?? application.name}</h2><p>{application.description ?? "Sin descripción"}</p><OwnerLabel owner={applicationOwner(application)} /></div>
          <div className="application-card__links">{application.branding?.privacyUrl ? <span>Privacidad ✓</span> : <span>Privacidad pendiente</span>}{application.branding?.termsUrl ? <span>Términos ✓</span> : <span>Términos pendientes</span>}</div>
          <div className="application-card__actions"><Link className="button button--secondary" to={`/applications/${application.id}`}>Ver configuración</Link>{canWrite && !applicationOwner(application) ? <button className="button button--quiet" type="button" onClick={() => { updateBranding.reset(); setSelected(application); }}>Branding</button> : null}</div>
        </article>
      ))}</div><Pagination page={applications.data.page} pageSize={applications.data.pageSize} totalCount={applications.data.totalCount} totalPages={applications.data.totalPages} onPageChange={(value) => update("page", String(value))} onPageSizeChange={(value) => update("pageSize", String(value))} /></> : null}
      {selected ? <Suspense fallback={<p className="alert" role="status">Cargando editor de branding…</p>}><BrandingDialog application={selected} busy={updateBranding.isPending} error={updateBranding.error ? errorMessage(updateBranding.error) : ""} onClose={() => { if (!updateBranding.isPending) setSelected(null); }} onSave={async (values) => { await updateBranding.mutateAsync({ id: selected.id, values }); }} /></Suspense> : null}
    </>
  );
}

