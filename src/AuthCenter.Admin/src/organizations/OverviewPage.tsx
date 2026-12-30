import { useQuery } from "@tanstack/react-query";
import { useState } from "react";
import { apiRequest } from "../api/client";
import type { OrganizationHome } from "../api/types";
import { PageHeader } from "../components/PageHeader";
import { StatusBadge } from "../components/StatusBadge";
import { formatDate } from "../utils/format";
import { ApplicationList } from "./applications/ApplicationList";
import { IdentityDialog } from "./IdentityDialog";
import { homeKey, roleLabel } from "./organizations";
import { useOrganization, useOrganizationChanges } from "./useOrganization";

/** Its applications; below, the state of the organization and closing it. */
export function OverviewPage() {
  const { organization, canManage, depart } = useOrganization();
  const { attempt, refusal } = useOrganizationChanges();
  const [closing, setClosing] = useState(false);
  const home = useQuery({ queryKey: homeKey, queryFn: ({ signal }) => apiRequest<OrganizationHome>("/api/organizations", { signal }) });

  async function close(proofToken: string): Promise<void> {
    const closed = await attempt(() => apiRequest<void>(`/api/organizations/${organization.id}/close`, { method: "POST", headers: { "X-AuthCenter-Reauthentication": proofToken } }));
    if (closed) depart("closed");
    else setClosing(false);
  }

  return (
    <>
      <PageHeader title={organization.name} />
      {refusal ? <p className="alert alert--error" role="alert">{refusal}</p> : null}
      <ApplicationList />
      {home.data && home.data.creationBlockedCode !== "ORGANIZATIONS_DISABLED" /* The guide is only published with self-service on. */
        ? <p className="panel-text">¿Es tu primera vez? La <a href="/guia-empresas" target="_blank" rel="noopener noreferrer">Guía para empresas<span className="sr-only"> (se abre en otra pestaña)</span></a> explica cada paso.</p>
        : null}
      <section className="settings-panel" aria-label="Datos de la empresa">
        <dl className="detail-list panel-details">
          <div><dt>Estado</dt><dd><StatusBadge active={organization.status === "Active"} activeLabel="Activa" inactiveLabel="Suspendida" /></dd></div>
          <div><dt>Tu papel</dt><dd>{roleLabel(organization.role)}</dd></div>
          <div><dt>Creada</dt><dd>{formatDate(organization.createdAt)}</dd></div>
        </dl>
      </section>
      {canManage ? (
        <section className="settings-panel settings-panel--actions panel-close" aria-labelledby="close-title">
          <div><h2 id="close-title">Cerrar la empresa</h2><p>Hazlo sólo si ya no la necesitas: sus aplicaciones dejan de funcionar.</p></div>
          <button className="button button--danger-quiet" type="button" onClick={() => setClosing(true)}>Cerrar la empresa</button>
        </section>
      ) : null}
      {closing ? (
        <IdentityDialog
          purpose="organization.close" title={`Cerrar ${organization.name}`} confirmLabel="Cerrar la empresa" dangerous
          detail="Sus aplicaciones dejarán de funcionar y nadie podrá entrar en ellas. La empresa desaparecerá del panel para todo el equipo. Sólo el administrador de AuthCenter puede volver a abrirla."
          onCancel={() => setClosing(false)} onProof={close}
        />
      ) : null}
    </>
  );
}
