import { useState } from "react";
import { Link } from "react-router-dom";
import { ApiError } from "../../api/client";
import type { OrganizationApplication } from "../../api/types";
import { IdentityDialog } from "../IdentityDialog";
import { pendingCount } from "../invitations/invitations";
import { useInvitationList } from "../invitations/useInvitations";
import { mayHaveBeenCreated } from "../organizations";
import { Result } from "../Result";
import { useOrganization } from "../useOrganization";
import { AccessForm } from "./AccessForm";
import { nobodyEnters } from "./applications";
import { ConnectionForm } from "./ConnectionForm";
import { Instructions } from "./Instructions";
import { LeaveQuestion } from "./LeaveQuestion";
import { NewSecretDialog } from "./NewSecretDialog";
import { ProductionSection } from "./ProductionSection";
import { useApplicationChanges, useGone, useOpenApplication } from "./useApplications";

/** «Conexión»: how to connect the application, who enters it and taking it to production. */
export default function ApplicationPage() {
  const { application, canManage, secret, showSecret, onTurnedOff } = useOpenApplication();
  const { change, rotateSecret, refusal } = useApplicationChanges(application.id);
  const [deactivating, setDeactivating] = useState(false);
  const [unsavedAddresses, setUnsavedAddresses] = useState(false);

  async function deactivate(proofToken: string): Promise<void> {
    if (await change("/deactivate", { method: "POST", headers: { "X-AuthCenter-Reauthentication": proofToken } })) onTurnedOff();
    setDeactivating(false);
  }

  return (
    <>
      {refusal ? <Result key={refusal} text={refusal} failed /> : null}
      <NobodyEntersNotice />
      <div className="panel-sections">
        <Instructions application={application} />
        <AccessForm application={application} />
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

/** Whoever has just registered it has to know that nobody can enter, and what to do about it. */
function NobodyEntersNotice() {
  const { organization, canManage, application } = useOpenApplication();
  const closed = canManage && nobodyEnters(application);
  const invitations = useInvitationList(application.id, closed);
  if (!closed || !invitations.data || pendingCount(invitations.data)) return null;
  return (
    <div className="alert alert--warning save-error panel-closed">
      <p>Todavía no puede entrar nadie. Invita a la primera persona o, más abajo, elige «Cualquiera con cuenta».</p>
      <Link className="button button--small button--secondary" to={`/${organization.id}/aplicaciones/${application.id}/personas`}>Invitar a alguien</Link>
    </div>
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
