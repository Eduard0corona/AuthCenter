import { useQuery } from "@tanstack/react-query";
import { Suspense, useEffect, useRef, useState } from "react";
import { Link, NavLink, Outlet, useParams } from "react-router-dom";
import { apiRequest, ApiError } from "../../api/client";
import type { OrganizationApplication } from "../../api/types";
import { Breadcrumbs } from "../../components/Breadcrumbs";
import { PageHeader } from "../../components/PageHeader";
import { PageState } from "../../components/PageState";
import { LoadError } from "../LoadError";
import { isIdentifier } from "../organizations";
import { useMembershipLoss, useOrganization } from "../useOrganization";
import { applicationKey, applicationState, applicationsUrl, describeApplicationError, typeLabel } from "./applications";
import { LeaveQuestion } from "./LeaveQuestion";
import { UnprovenNotice } from "./ProductionSection";
import { type ApplicationContext, useApplicationChanges } from "./useApplications";

/** Around the pages of one application: reads it, and has its title, its notices and its tabs. */
export default function ApplicationShell() {
  const { applicationId } = useParams();
  return isIdentifier(applicationId) ? <StoredApplication key={applicationId} applicationId={applicationId} /> : <NotFound />;
}

function StoredApplication({ applicationId }: { applicationId: string }) {
  const { organization } = useOrganization();
  const query = useQuery({
    queryKey: applicationKey(organization.id, applicationId),
    queryFn: ({ signal }) => apiRequest<OrganizationApplication>(`${applicationsUrl(organization.id)}/${applicationId}`, { signal })
  });
  const lost = useMembershipLoss(query.error);

  if (query.isPending || lost) return <PageState title="Abriendo la aplicación" busy />;
  if (query.error instanceof ApiError && query.error.code === "APPLICATION_NOT_FOUND") return <NotFound />;
  if (!query.data) return <LoadError title="No pudimos abrir la aplicación" error={query.error} onRetry={() => void query.refetch()} />;
  return <OpenApplication application={query.data} />;
}

function NotFound() {
  const { organization } = useOrganization();
  return <PageState tone="forbidden" title="No encontramos esta aplicación" detail="La aplicación no existe o no es de esta empresa." action={<Link className="button" to={`/${organization.id}`}>Ver las aplicaciones</Link>} />;
}

function OpenApplication({ application }: { application: OrganizationApplication }) {
  const context = useOrganization();
  const { organization, canManage } = context;
  const { change, refusal } = useApplicationChanges(application.id);
  const [activating, setActivating] = useState(false);
  const [failure, setFailure] = useState("");
  /** What it was turned to here. */
  const [turned, setTurned] = useState<boolean | null>(null);
  const [unsaved, setUnsaved] = useState(false);
  const state = useRef<HTMLDivElement>(null);
  const problem = useRef<HTMLParagraphElement>(null);
  const problemText = refusal || failure;
  const base = `/${organization.id}/aplicaciones/${application.id}`;
  // The button that turned it on or off is gone, so the focus goes to the result.
  useEffect(() => { if (turned === application.isActive) state.current?.focus(); }, [turned, application.isActive]);
  // It is above the button that failed, which may be gone too.
  useEffect(() => { if (problemText) problem.current?.focus(); }, [problemText]);

  async function activate(): Promise<void> {
    setActivating(true);
    setFailure("");
    try {
      if (await change("/activate", { method: "POST" })) setTurned(true);
    } catch (error) {
      setFailure(describeApplicationError(error));
    } finally {
      setActivating(false);
    }
  }

  return (
    <>
      <Breadcrumbs items={[{ label: "Aplicaciones", to: `/${organization.id}` }, { label: application.name }]} />
      <PageHeader title={application.name} description={`${typeLabel(application.type)} · ${applicationState(application, application.maxPeopleInTesting)}`} />
      {problemText ? <p className="alert alert--error panel-focus" role="alert" ref={problem} tabIndex={-1}>{problemText}</p> : null}
      {application.isActive
        ? turned ? <div className="alert alert--success panel-focus" role="status" ref={state} tabIndex={-1}>Vuelve a funcionar, con la misma configuración de antes.</div> : null
        : (
          <div className="alert alert--warning save-error panel-focus" role="status" ref={state} tabIndex={-1}>
            <p><strong>Esta aplicación está desactivada.</strong> Nadie puede entrar en ella.</p>
            {canManage ? <button className="button button--small" type="button" disabled={activating} onClick={() => void activate()}>{activating ? "Reactivando…" : "Reactivar"}</button> : null}
          </div>
        )}
      {!application.inTesting && application.productionProblems.length ? <UnprovenNotice application={application} /> : null}
      <nav className="panel-nav panel-tabs" aria-label="Aplicación">
        <div>
          <NavLink to={base} end>Conexión</NavLink>
          <NavLink to={`${base}/personas`}>Personas</NavLink>
          <NavLink to={`${base}/acceso`}>Acceso</NavLink>
          <NavLink to={`${base}/apariencia`}>Apariencia</NavLink>
        </div>
      </nav>
      <Suspense fallback={<PageState title="Abriendo la página" busy />}>
        <Outlet context={{ ...context, application, unsaved, onUnsaved: setUnsaved, onTurnedOff: () => setTurned(false) } satisfies ApplicationContext} />
      </Suspense>
      <LeaveQuestion
        active={unsaved && canManage} title="¿Salir sin guardar?" detail="Se perderá lo que cambiaste en esta página."
        leaveLabel="Salir sin guardar" stayLabel="Seguir aquí"
      />
    </>
  );
}
