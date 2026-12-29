import { Fragment, useState } from "react";
import type { OrganizationInvitation, OrganizationInvitationState, OrganizationRole } from "../../api/types";
import { ConfirmDialog } from "../../components/ConfirmDialog";
import { roleLabel } from "../organizations";
import { Result } from "../Result";
import { useOrganization } from "../useOrganization";
import { alreadyText, INVITATIONS_TITLE, inOrder, invitationDates, pendingCount, resentText, sentText } from "./invitations";
import { Refusal } from "./Refusal";
import type { InvitationChanges } from "./useInvitations";

/** An application may have thousands of accepted ones. */
const SHOWN_AT_ONCE = 20;

interface InvitationListProps {
  invitations: OrganizationInvitation[];
  changes: InvitationChanges;
  /** Whoever is in the team, with those who are invited to it; only of those to the team. */
  teamSize?: number;
  /** Nobody is invited to an application that is off. */
  canSend: boolean;
}

/** Where the last change was made, and what it did. */
type Done = { on: OrganizationInvitation; text: string; warning: boolean } | { gone: OrganizationInvitation; index: number };

export function InvitationList({ invitations, changes, teamSize, canSend }: InvitationListProps) {
  const [shown, setShown] = useState(SHOWN_AT_ONCE);
  const [done, setDone] = useState<Done | null>(null);
  const list = inOrder(invitations);
  const pending = pendingCount(invitations);
  const gone = done && "gone" in done ? done : null;
  const farewell = gone ? <li key={gone.gone.id}><Result text={`${gone.gone.state === "Expired" ? "Borraste" : "Cancelaste"} la invitación a ${gone.gone.email}.`} /></li> : null;
  return (
    <section className="panel-part" aria-labelledby={INVITATIONS_TITLE}>
      <div className="panel-part__heading"><h2 className="panel-focus" id={INVITATIONS_TITLE} tabIndex={-1}>Invitaciones</h2>{pending ? <span className="panel-part__count">{pending} {pending === 1 ? "pendiente" : "pendientes"}</span> : null}</div>
      {list.length || gone ? (
        <ul className="panel-list" aria-labelledby={INVITATIONS_TITLE}>
          {list.slice(0, shown).map((invitation, index) => (
            <Fragment key={invitation.id}>
              {gone?.index === index ? farewell : null}
              <InvitationRow
                invitation={invitation} changes={changes} canSend={canSend} teamSize={teamSize}
                done={done && "on" in done && done.on.id === invitation.id ? done : null} onDone={setDone} onStart={() => setDone(null)} onGone={() => setDone({ gone: invitation, index })}
              />
            </Fragment>
          ))}
          {gone && gone.index >= Math.min(list.length, shown) ? farewell : null}
        </ul>
      ) : <p className="panel-text">Ahora no hay ninguna.</p>}
      {list.length > shown ? <button className="button button--secondary" type="button" onClick={() => setShown(shown + SHOWN_AT_ONCE)}>Ver más invitaciones</button> : null}
    </section>
  );
}

const STATES: Record<OrganizationInvitationState, { label: string; badge: string }> = {
  Pending: { label: "Pendiente", badge: "inactive" },
  Accepted: { label: "Aceptada", badge: "active" },
  Expired: { label: "Caducada", badge: "warning" }
};

interface InvitationRowProps {
  invitation: OrganizationInvitation;
  changes: InvitationChanges;
  canSend: boolean;
  teamSize: number | undefined;
  /** What was just done from here. */
  done: { text: string; warning: boolean } | null;
  onStart: () => void;
  /** Of the invitation that there is now, which is another one each time it is sent. */
  onDone: (done: Done) => void;
  onGone: () => void;
}

function InvitationRow({ invitation, changes, canSend, teamSize, done, onStart, onDone, onGone }: InvitationRowProps) {
  const { canManage } = useOrganization();
  const [busy, setBusy] = useState<"resend" | "cancel" | null>(null);
  const [asking, setAsking] = useState(false);
  const [failure, setFailure] = useState<{ error: unknown; at: number } | null>(null);
  const { email, state, role } = invitation;
  const toTeam = teamSize !== undefined;
  const { label, badge } = STATES[state];
  const whom = <span className="sr-only"> la invitación a {email}</span>;

  async function run(what: "resend" | "cancel", change: () => Promise<void>): Promise<void> {
    if (busy) return;
    setBusy(what);
    setFailure(null);
    onStart();
    try {
      await change();
    } catch (error) {
      setFailure({ error, at: Date.now() });
    } finally {
      setBusy(null);
      setAsking(false);
    }
  }

  const resend = () => run("resend", async () => {
    const sending = await changes.resend(invitation);
    if (!sending) return;
    if ("sent" in sending) onDone({ on: sending.sent, text: sentText(sending.sent, true), warning: false });
    else onDone({ on: sending.there, text: `No se envió nada ahora: ${alreadyText(sending.there, toTeam)}`, warning: true });
  });
  const cancel = () => run("cancel", async () => {
    const canceled = await changes.cancel(invitation);
    if (canceled === "gone") onGone();
    else if (canceled) onDone({ on: canceled.there, text: resentText(canceled.there), warning: true });
  });

  return (
    <li className="panel-row panel-row--invitation">
      <div className="panel-member__person">
        <strong>{email}</strong><span className={`status-badge status-badge--${badge}`}>{label}</span>
        {role ? <span className="tag">{toTeam ? roleLabel(role as OrganizationRole) : role}</span> : null}
        <span className="cell-detail">{invitationDates(invitation)}</span>
      </div>
      {canManage && state !== "Accepted" ? (
        <div className="button-group panel-row__actions">
          {canSend ? <button className="button button--small button--secondary" type="button" aria-disabled={busy !== null} onClick={() => void resend()}>{busy === "resend" ? "Reenviando…" : "Reenviar"}{whom}</button> : null}
          <button className="button button--small button--danger-quiet" type="button" aria-disabled={busy !== null} onClick={() => { if (state === "Expired") void cancel(); else if (!busy) setAsking(true); }}>{state === "Expired" ? "Borrar" : "Cancelar"}{whom}</button>
        </div>
      ) : null}
      {failure ? <Refusal key={failure.at} error={failure.error} teamSize={teamSize} focused /> : done ? <Result key={done.text} text={done.text} warning={done.warning} /> : null}
      {asking ? (
        <ConfirmDialog
          open busy={busy === "cancel"} title={`Cancelar la invitación a ${email}`} confirmLabel="Cancelar la invitación" cancelLabel="Volver" dangerous onConfirm={() => void cancel()} onCancel={() => setAsking(false)}
          detail="El enlace que recibió dejará de servir. Si cambias de idea, podrás invitar otra vez a esta persona."
        />
      ) : null}
    </li>
  );
}
