import { useQuery } from "@tanstack/react-query";
import { useEffect, useRef, useState } from "react";
import { Link, useParams } from "react-router-dom";
import { apiRequest, ApiError } from "../../api/client";
import type { OrganizationApplication } from "../../api/types";
import { Breadcrumbs } from "../../components/Breadcrumbs";
import { PageHeader } from "../../components/PageHeader";
import { PageState } from "../../components/PageState";
import { IdentityDialog } from "../IdentityDialog";
import { LoadError } from "../LoadError";
import { isIdentifier, mayHaveBeenCreated } from "../organizations";
import { useMembershipLoss, useOrganization } from "../useOrganization";
import { AccessForm } from "./AccessForm";
import { applicationKey, applicationState, applicationsUrl, describeApplicationError, nobodyEnters, typeLabel } from "./applications";
import { ConnectionForm } from "./ConnectionForm";
import { Instructions } from "./Instructions";
import { LeaveQuestion } from "./LeaveQuestion";
import { NewSecretDialog } from "./NewSecretDialog";
import { LostDomainNotice, ProductionSection } from "./ProductionSection";
import { useApplicationChanges, useGone } from "./useApplications";

export default function ApplicationPage() {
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
  const { organization, canManage, secret, showSecret } = useOrganization();
  const { change, rotateSecret, refusal } = useApplicationChanges(application.id);
  const [deactivating, setDeactivating] = useState(false);
  const [activating, setActivating] = useState(false);
  const [unsavedAddresses, setUnsavedAddresses] = useState(false);
  const [failure, setFailure] = useState("");
  /** What it was turned to here. */
  const [turned, setTurned] = useState<boolean | null>(null);
  const state = useRef<HTMLDivElement>(null);
  const problem = useRef<HTMLParagraphElement>(null);
  const entryChoice = useRef<HTMLFieldSetElement>(null);
  const problemText = refusal || failure;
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

  async function deactivate(proofToken: string): Promise<void> {
    if (await change("/deactivate", { method: "POST", headers: { "X-AuthCenter-Reauthentication": proofToken } })) setTurned(false);
    setDeactivating(false);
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
      {!application.inTesting && application.productionProblems.length ? <LostDomainNotice application={application} /> : null}
      {canManage && nobodyEnters(application) ? (
        <div className="alert alert--warning save-error panel-closed">
          <p>Todavía no puede entrar nadie. Las invitaciones aún no están disponibles: para {application.inTesting ? "probarla" : "que entre gente"}, elige «Cualquiera con cuenta» y guarda.</p>
          <button className="button button--small button--secondary" type="button" onClick={() => entryChoice.current?.focus()}>Ir a «Quién entra»</button>
        </div>
      ) : null}
      <div className="panel-sections">
        <Instructions application={application} />
        <AccessForm application={application} entryChoice={entryChoice} />
        <ConnectionForm application={application} onUnsaved={setUnsavedAddresses} />
        <ProductionSection application={application} unsavedAddresses={unsavedAddresses} />
        {application.type === "Web" && canManage ? <SecretSection application={application} rotateSecret={rotateSecret} /> : null}
        {canManage && application.isActive ? (
          <section className="settings-panel panel-close" aria-labelledby="deactivate-title">
            <div><h2 id="deactivate-title">Desactivar la aplicación</h2><p>Nadie podrá entrar en ella hasta que la reactives. No se borra nada.</p></div>
            <button className="button button--danger-quiet" type="button" onClick={() => setDeactivating(true)}>Desactivar</button>
          </section>
        ) : null}
      </div>
      {deactivating ? (
        <IdentityDialog
          purpose="organization.application.deactivate" title={`Desactivar ${application.name}`} confirmLabel="Desactivar" dangerous
          detail="Nadie podrá entrar en ella hasta que la reactives. Se conservan sus personas, sus direcciones y su identificador."
          onCancel={() => setDeactivating(false)} onProof={deactivate}
        />
      ) : null}
      {secret?.applicationId === application.id ? <NewSecretDialog name={application.name} secret={secret.value} onClose={() => showSecret(null)} /> : null}
    </>
  );
}

interface SecretSectionProps {
  application: OrganizationApplication;
  rotateSecret: (proofToken: string) => Promise<string | null>;
}

function SecretSection({ application, rotateSecret }: SecretSectionProps) {
  const { showSecret } = useOrganization();
  const [asking, setAsking] = useState(false);
  const gone = useGone();
  const [rotating, setRotating] = useState(false);
  const [unanswered, setUnanswered] = useState(false);

  async function rotate(proofToken: string): Promise<void> {
    // They left while their password was being checked.
    if (gone.current) return;
    setRotating(true);
    try {
      const value = await rotateSecret(proofToken);
      if (value) {
        setUnanswered(false);
        showSecret({ applicationId: application.id, value });
      }
    } catch (error) {
      // Past the limit of requests nothing was changed.
      if (!mayHaveBeenCreated(error) || (error instanceof ApiError && error.status === 429)) throw error;
      setUnanswered(true);
    } finally {
      setRotating(false);
    }
    setAsking(false);
  }

  return (
    <section className="settings-panel" aria-labelledby="secret-title">
      <div className="panel-close">
        <div><h2 id="secret-title">Secreto</h2><p>Con él tu servidor demuestra que es él. Si lo perdiste o alguien más pudo verlo, cámbialo.</p></div>
        <button className="button button--secondary" type="button" onClick={() => setAsking(true)}>Cambiar el secreto</button>
      </div>
      {unanswered ? <p className="alert alert--error panel-notice" role="alert">No nos llegó el secreto nuevo y puede que el anterior ya no funcione. Cámbialo otra vez para tener uno que sirva.</p> : null}
      {asking ? (
        <IdentityDialog
          purpose="organization.application.rotate-secret" title={`Cambiar el secreto de ${application.name}`} confirmLabel="Cambiar el secreto" dangerous
          detail="El actual deja de funcionar en cuanto lo confirmes: nadie podrá entrar en la aplicación hasta que pongas el nuevo en tu servidor."
          onCancel={() => setAsking(false)} onProof={rotate}
        />
      ) : null}
      <LeaveQuestion
        active={rotating} title="¿Salir mientras se cambia el secreto?" detail="El actual puede dejar de funcionar y quizá no veas el nuevo: tendrías que cambiarlo otra vez."
        leaveLabel="Salir" stayLabel="Esperar"
      />
    </section>
  );
}
