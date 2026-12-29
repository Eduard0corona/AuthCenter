import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { Link, useParams } from "react-router-dom";
import { apiRequest } from "../../api/client";
import type { OrganizationDetail } from "../../api/types";
import { useSession } from "../../auth/session";
import { Breadcrumbs } from "../../components/Breadcrumbs";
import { HistoryLink } from "../../components/HistoryLink";
import { PageHeader } from "../../components/PageHeader";
import { PageState } from "../../components/PageState";
import { StatusBadge } from "../../components/StatusBadge";
import { formatDate, formatDay } from "../../utils/format";
import { OrganizationActionDialog } from "./OrganizationActionDialog";
import { actionTexts, allowedActions, describeOrganizationError, domainState, organizationStatus, type OrganizationAction } from "./organizations";
import { OrganizationStatusBadge } from "./OrganizationStatusBadge";

/** What a change touches: the organization and, with it, its applications and their clients. */
const AFFECTED = ["organizations", "applications", "application", "oauth-clients", "oauth-client"];

export default function OrganizationDetailPage() {
  const { organizationId } = useParams();
  const { permissions } = useSession();
  const queryClient = useQueryClient();
  const [action, setAction] = useState<OrganizationAction | null>(null);
  const [feedback, setFeedback] = useState("");
  const [outdated, setOutdated] = useState(false);
  const feedbackMessage = useRef<HTMLParagraphElement>(null);
  const outdatedMessage = useRef<HTMLDivElement>(null);
  const organization = useQuery({
    queryKey: ["organization", organizationId],
    queryFn: ({ signal }) => apiRequest<OrganizationDetail>(`/api/organization-administration/${organizationId}`, { signal })
  });
  // The button that opened the dialog may be gone: what happened takes the focus, and is read aloud.
  useEffect(() => { if (feedback) feedbackMessage.current?.focus(); }, [feedback]);
  useEffect(() => { if (outdated) outdatedMessage.current?.focus(); }, [outdated]);

  const back = <Link className="button button--secondary" to="/organizations">Volver al listado</Link>;
  if (organization.isPending) return <PageState title="Cargando empresa" busy />;
  if (!organization.data) return <PageState title="No pudimos cargar la empresa" detail={describeOrganizationError(organization.error)} tone="error" action={<div className="button-group"><button className="button" type="button" onClick={() => void organization.refetch()}>Reintentar</button>{back}</div>} />;

  const current = organization.data;
  const canReadApplications = permissions.has("AUTHCENTER_APPLICATIONS_READ");
  const canReadClients = permissions.has("AUTHCENTER_OAUTH_CLIENTS_READ");
  const canReadUsers = permissions.has("AUTHCENTER_USERS_READ");
  const canReadLog = permissions.has("AUTHCENTER_AUDIT_LOGS_READ");
  const actions = permissions.has("AUTHCENTER_ORGANIZATIONS_WRITE") ? allowedActions(current.status) : [];

  function open(next: OrganizationAction): void {
    setFeedback("");
    setAction(next);
  }

  function finish(saved: OrganizationDetail, message: string): void {
    setAction(null);
    setOutdated(false);
    setFeedback(message);
    queryClient.setQueryData(["organization", organizationId], saved);
    for (const key of AFFECTED) void queryClient.invalidateQueries({ queryKey: [key] });
  }

  async function reload(): Promise<void> {
    const fresh = await organization.refetch();
    if (fresh.isError) return;
    setOutdated(false);
    setFeedback("Ya ves la versión actual.");
  }

  return <>
    <Breadcrumbs items={[{ label: "Empresas", to: "/organizations" }, { label: current.name }]} />
    <PageHeader eyebrow="Empresa" title={current.name} description="Su estado, su equipo, sus dominios y sus aplicaciones. Los dominios y lo que hay dentro de las aplicaciones sólo los cambia su equipo." actions={<><HistoryLink entityName="Organization" entityId={current.id} label="Ver historial de su estado" />{back}</>} />
    {feedback ? <p className="alert alert--success" role="status" tabIndex={-1} ref={feedbackMessage}>{feedback}</p> : null}
    {outdated ? <div className="alert alert--error save-error" role="alert" tabIndex={-1} ref={outdatedMessage}>
      <p>{current.name} cambió mientras la veías, así que no se hizo el cambio. Carga la versión actual y revísala antes de volver a intentarlo.</p>
      {organization.isError ? <p>{describeOrganizationError(organization.error)}</p> : null}
      <button className="button button--small button--secondary" type="button" disabled={organization.isFetching} onClick={() => void reload()}>Cargar la versión actual</button>
    </div> : null}
    {current.status === "Suspended" ? <p className="alert alert--warning">Está suspendida: sus aplicaciones están apagadas y su equipo no puede cambiar nada.{current.statusReason ? <> Motivo, que su equipo también ve: <strong>{current.statusReason}</strong></> : null}</p> : null}
    {current.status === "Closed" ? <p className="alert">Su equipo la cerró: sus aplicaciones están apagadas y ya no aparece en el panel de empresas.</p> : null}
    {!current.hasAdministrator && current.status !== "Closed" ? <p className="alert alert--warning">Nadie puede administrar esta empresa: no tiene ningún administrador que pueda entrar al panel.</p> : null}

    <section className="settings-panel" aria-labelledby="organization-summary">
      <div className="settings-panel__heading"><div><h2 id="organization-summary">Resumen</h2></div><OrganizationStatusBadge status={current.status} /></div>
      <dl className="detail-list">
        <div><dt>Creada</dt><dd>{formatDate(current.createdAt)}</dd></div>
        {current.status === "Active" ? null : <div><dt>{organizationStatus(current.status).label} desde</dt><dd>{formatDate(current.statusChangedAt)}</dd></div>}
        <div><dt>Términos aceptados</dt><dd>Versión {current.acceptedTermsVersion}</dd></div>
        <div><dt>Miembros</dt><dd>{current.memberCount}</dd></div>
        <div><dt>Aplicaciones</dt><dd>{current.applicationCount}</dd></div>
      </dl>
    </section>

    <section className="settings-panel settings-panel--actions" aria-labelledby="organization-team">
      <div className="settings-panel__heading"><div><h2 id="organization-team">Equipo</h2><p>Los administradores deciden quién entra; los lectores sólo consultan.</p></div></div>
      {current.members.length === 0 ? <p className="muted">No tiene a nadie en su equipo.</p> : <div className="data-table" tabIndex={0} role="region" aria-label="Equipo, desplazamiento horizontal"><table>
        <caption className="sr-only">Equipo</caption>
        <thead><tr><th scope="col">Persona</th><th scope="col">Papel</th><th scope="col">Cuenta</th><th scope="col">Desde</th></tr></thead>
        <tbody>{current.members.map((member) => <tr key={member.userId}>
          <td>{canReadUsers ? <Link to={`/users/${member.userId}`}><strong>{member.fullName}</strong></Link> : <strong>{member.fullName}</strong>}<span className="cell-detail">{member.email}</span></td>
          <td>{member.role === "Administrator" ? "Administrador" : "Lector"}</td>
          <td><StatusBadge active={member.isActive} activeLabel="Activa" inactiveLabel="Inactiva" />{member.isActive && !member.canOpenPanel ? <span className="cell-detail">Sin acceso al panel</span> : null}</td>
          <td>{formatDate(member.joinedAt)}</td>
        </tr>)}</tbody>
      </table></div>}
      {/* Each change is recorded under the membership, not under the organization. */}
      {canReadLog ? <div className="button-group"><Link className="button button--secondary" to="/system-log?entity=OrganizationMember">Ver cambios en los equipos de todas las empresas</Link></div> : null}
    </section>

    {current.domains.length > 0 ? <section className="settings-panel settings-panel--actions" aria-labelledby="organization-domains">
      <div className="settings-panel__heading"><div><h2 id="organization-domains">Dominios</h2><p>Para pasar a producción, las direcciones de una aplicación tienen que estar en dominios comprobados.</p></div></div>
      <div className="data-table" tabIndex={0} role="region" aria-label="Dominios, desplazamiento horizontal"><table>
        <caption className="sr-only">Dominios</caption>
        <thead><tr><th scope="col">Dominio</th><th scope="col">Estado</th><th scope="col">Desde</th></tr></thead>
        <tbody>{current.domains.map((domain) => <tr key={domain.name}>
          <td><strong className="cell-domain">{domain.name}</strong></td>
          <td>
            <span className={`status-badge status-badge--${domainState(domain).tone}`}>{domainState(domain).label}</span>
            {domain.losesOn ? <span className="cell-detail">Dejará de estar comprobado el {formatDay(domain.losesOn)} si no vemos su registro</span> : null}
          </td>
          <td>{formatDate(domain.lostAt ?? domain.verifiedAt)}</td>
        </tr>)}</tbody>
      </table></div>
    </section> : null}

    {current.applications.length > 0 ? <section className="settings-panel settings-panel--actions" aria-labelledby="organization-applications">
      <div className="settings-panel__heading"><div><h2 id="organization-applications">Sus aplicaciones</h2><p>Las que su equipo registró en AuthCenter.</p></div></div>
      <div className="data-table" tabIndex={0} role="region" aria-label="Aplicaciones, desplazamiento horizontal"><table>
        <caption className="sr-only">Aplicaciones</caption>
        <thead><tr><th scope="col">Aplicación</th><th scope="col">Etapa</th><th scope="col">Estado</th></tr></thead>
        <tbody>{current.applications.map((application) => <tr key={application.id}>
          <td>{canReadApplications ? <Link to={`/applications/${application.id}`}><strong>{application.name}</strong></Link> : <strong>{application.name}</strong>}<span className="cell-detail mono">{application.code}</span></td>
          <td>{application.productionAt ? <>En producción<span className="cell-detail">Desde {formatDate(application.productionAt)}</span></> : "En pruebas"}</td>
          <td><StatusBadge active={application.isActive} activeLabel="Activa" inactiveLabel="Inactiva" /></td>
        </tr>)}</tbody>
      </table></div>
      {canReadApplications || canReadClients ? <div className="button-group">
        {canReadApplications ? <Link className="button button--secondary" to={`/applications?organizationId=${current.id}`}>Ver sus aplicaciones</Link> : null}
        {canReadClients ? <Link className="button button--secondary" to={`/oauth-clients?organizationId=${current.id}`}>Ver sus OAuth clients</Link> : null}
      </div> : null}
    </section> : null}

    {actions.length > 0 ? <section className="settings-panel settings-panel--actions" aria-labelledby="organization-actions">
      <div className="settings-panel__heading"><div><h2 id="organization-actions">Cambiar la empresa</h2><p>Cada acción pide un motivo y tu contraseña, y antes de confirmarla te dice qué causa.</p></div></div>
      {current.status === "Closed" ? <p className="muted">Para nombrar un administrador, primero reábrela.</p> : null}
      <div className="button-group">{actions.map((item) => <button className={`button ${item === "suspend" ? "button--danger-quiet" : "button--secondary"}`} type="button" key={item} disabled={outdated} onClick={() => open(item)}>{actionTexts(item, current.name, current.status).open}</button>)}</div>
    </section> : null}
    {action ? <OrganizationActionDialog organization={current} action={action} onCancel={() => setAction(null)} onDone={finish} onOutdated={() => { setAction(null); setOutdated(true); }} /> : null}
  </>;
}
