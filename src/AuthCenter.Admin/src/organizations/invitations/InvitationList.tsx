import { Fragment, useState } from "react";
import type { OrganizationInvitation, OrganizationInvitationState, OrganizationRole } from "../../api/types";
import { ConfirmDialog } from "../../components/ConfirmDialog";
import { roleLabel } from "../organizations";
import { Result } from "../Result";
import { useOrganization } from "../useOrganization";
import { describeInvitationError, INVITATIONS_TITLE, inOrder, invitationDates, pendingCount, sentText } from "./invitations";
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
type Done = { sent: OrganizationInvitation } | { gone: OrganizationInvitation; index: number };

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
                invitation={invitation} changes={changes} canSend={canSend} toTeam={teamSize !== undefined} describe={(error) => describeInvitationError(error, teamSize)}
                sent={done && "sent" in done && done.sent.id === invitation.id} onSent={(sent) => setDone({ sent })} onStart={() => setDone(null)} onGone={() => setDone({ gone: invitation, index })}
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
  toTeam: boolean;
  describe: (error: unknown) => string;
  /** It has just been sent again from here. */
  sent: boolean | null;
  onStart: () => void;
  onSent: (sent: OrganizationInvitation) => void;
  onGone: () => void;
}

function InvitationRow({ invitation, changes, canSend, toTeam, describe, sent, onStart, onSent, onGone }: InvitationRowProps) {
  const { canManage } = useOrganization();
  const [busy, setBusy] = useState<"resend" | "cancel" | null>(null);
  const [asking, setAsking] = useState(false);
  const [failure, setFailure] = useState<{ error: unknown; at: number } | null>(null);
  const { email, state, role } = invitation;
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
    const again = await changes.resend(invitation);
    if (again) onSent(again);
  });
  const cancel = () => run("cancel", async () => { if (await changes.cancel(invitation)) onGone(); });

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
      {failure ? <Result key={failure.at} text={describe(failure.error)} failed /> : sent ? <Result key={invitation.id} text={sentText(invitation, true)} /> : null}
      {asking ? (
        <ConfirmDialog
          open busy={busy === "cancel"} title={`Cancelar la invitación a ${email}`} confirmLabel="Cancelar la invitación" cancelLabel="Volver" dangerous onConfirm={() => void cancel()} onCancel={() => setAsking(false)}
          detail="El enlace que recibió dejará de servir. Si cambias de idea, podrás invitar otra vez a esta persona."
        />
      ) : null}
    </li>
  );
}
