import { type FormEvent, useEffect, useRef, useState } from "react";
import { ApiError } from "../../api/client";
import type { ApplicationRole, OrganizationInvitation, OrganizationRole } from "../../api/types";
import { Field } from "../../components/Field";
import { IdentityDialog } from "../IdentityDialog";
import { inSentence, mayHaveBeenCreated, roleLabel } from "../organizations";
import { Result } from "../Result";
import { useOrganization } from "../useOrganization";
import { alreadyText, describeInvitationError, isAboutAddress, readAddress, sentText } from "./invitations";
import { Refusal } from "./Refusal";
import type { InvitationChanges, Sending } from "./useInvitations";

interface InvitationFormProps {
  /** Those that there are now: what the form says of one goes with it. */
  invitations: OrganizationInvitation[];
  changes: InvitationChanges;
  /** Those of the application; without them, the invitation is to the team. */
  roles?: ApplicationRole[];
  /** Whoever is in the team, with those who are invited to it. */
  teamSize?: number;
  /** Only when it was opened by a button. */
  onClose?: () => void;
  onSent: () => void;
}

type Outcome = { sent: OrganizationInvitation; again: boolean } | { there: OrganizationInvitation } | { error: unknown; at: number };

/** Invites one person after another: it stays open, with the role that was chosen. */
export function InvitationForm({ invitations, changes, roles, teamSize, onClose, onSent }: InvitationFormProps) {
  const { organization } = useOrganization();
  const input = useRef<HTMLInputElement>(null);
  const roleInput = useRef<HTMLSelectElement>(null);
  const [email, setEmail] = useState("");
  const [chosen, setChosen] = useState(roles ? "" : "Reader");
  const [problem, setProblem] = useState<{ text: string } | null>(null);
  const [outcome, setOutcome] = useState<Outcome | null>(null);
  /** The address whose invitation waits for the identity to be confirmed. */
  const [asking, setAsking] = useState<string | null>(null);
  const [sending, setSending] = useState(false);
  const [openedAtFirst] = useState(Boolean(onClose));
  const byDefault = roles?.find((role) => role.isDefault);
  // Somebody deleted it: another one has to be chosen, and not none in its place.
  const roleGone = Boolean(roles && chosen && !roles.some(({ id }) => id === chosen));
  const shownRole = roles ? roles.find(({ id }) => id === chosen)?.name ?? null : chosen;
  const isListed = ({ id }: OrganizationInvitation) => invitations.some((invitation) => invitation.id === id);
  useEffect(() => { if (openedAtFirst) input.current?.focus(); }, [openedAtFirst]);
  // Also once the question about the identity is closed.
  useEffect(() => { if (problem) input.current?.focus(); }, [problem]);

  async function submit(event: FormEvent): Promise<void> {
    event.preventDefault();
    if (sending) return;
    setOutcome(null);
    const read = readAddress(email);
    if ("problem" in read) return setProblem({ text: read.problem });
    setProblem(null);
    if (roleGone) return roleInput.current?.focus();
    if (roles) await send(read.address);
    else setAsking(read.address);
  }

  async function send(address: string, proofToken?: string): Promise<void> {
    setSending(true);
    try {
      const sending = await changes.invite(address, { value: chosen, shown: shownRole }, proofToken);
      setAsking(null);
      if (sending) show(sending, false);
    } catch (error) {
      // What can be tried again from the question is told there.
      if (proofToken && (mayHaveBeenCreated(error) || (error instanceof ApiError && error.code === "REAUTHENTICATION_REQUIRED"))) throw error;
      setAsking(null);
      if (isAboutAddress(error)) setProblem({ text: describeInvitationError(error) });
      else setOutcome({ error, at: Date.now() });
    } finally {
      setSending(false);
    }
  }

  async function resend(invitation: OrganizationInvitation): Promise<void> {
    if (sending) return;
    setSending(true);
    try {
      const sending = await changes.resend(invitation);
      if (sending) show(sending, true);
      else setOutcome(null);
    } catch (error) {
      setOutcome({ error, at: Date.now() });
    } finally {
      setSending(false);
    }
  }

  function show(sending: Sending, again: boolean): void {
    onSent();
    if ("there" in sending) return setOutcome(sending);
    setOutcome({ sent: sending.sent, again });
    setEmail("");
  }

  const Title = roles ? "h3" : "h2";
  return (
    <>
      <form className="settings-panel panel-domain-form" aria-labelledby="invite-title" noValidate onSubmit={(event) => void submit(event)}>
        <Title className="panel-form-title" id="invite-title">Invitar a alguien</Title>
        {outcome && "sent" in outcome && isListed(outcome.sent) ? <Result key={outcome.sent.id} text={sentText(outcome.sent, outcome.again)} /> : null}
        <Field label="Correo" error={problem?.text} help={problem ? undefined : "Le llegará un enlace para aceptar, que vale 7 días."}>
          <input ref={input} type="text" inputMode="email" value={email} autoCapitalize="none" autoComplete="off" spellCheck={false} readOnly={sending} aria-invalid={Boolean(problem)} onChange={(event) => { setEmail(event.target.value); setProblem(null); }} />
        </Field>
        {!roles ? <MemberRoles role={chosen as OrganizationRole} onChoose={setChosen} /> : roles.length || roleGone ? (
          <Field label="Rol" help={roleGone ? undefined : "Qué será dentro de la aplicación."} error={roleGone ? "El rol que elegiste ya no existe. Elige otro." : undefined}>
            <select ref={roleInput} value={roleGone ? "gone" : chosen} aria-invalid={roleGone} onChange={(event) => setChosen(event.target.value)}>
              {roleGone ? <option value="gone" disabled>Elige un rol</option> : null}
              <option value="">{byDefault ? `${byDefault.name} (el habitual)` : "Sin rol"}</option>
              {roles.filter(({ id, isDefault }) => !isDefault || id === chosen).map(({ id, name }) => <option key={id} value={id}>{name}</option>)}
            </select>
          </Field>
        ) : null}
        {outcome && "there" in outcome && isListed(outcome.there) ? (
          <div className="alert alert--warning save-error">
            <p role="alert">{alreadyText(outcome.there, !roles, shownRole)}</p>
            <button className="button button--small button--secondary" type="button" aria-disabled={sending} onClick={() => void resend(outcome.there)}>{sending ? "Reenviando…" : "Reenviar"}</button>
          </div>
        ) : outcome && "error" in outcome ? <Refusal key={outcome.at} error={outcome.error} teamSize={teamSize} /> : null}
        <div className="form-footer">
          {onClose ? <button className="button button--secondary" type="button" disabled={sending} onClick={onClose}>Cerrar</button> : null}
          <button className="button" aria-disabled={sending}>{sending ? "Enviando…" : "Enviar la invitación"}</button>
        </div>
      </form>
      {asking ? (
        <IdentityDialog
          purpose="organization.member.change" title={`Invitar a ${asking}`} confirmLabel="Enviar la invitación"
          detail={chosen === "Administrator" ? `Si acepta, podrá cambiar el equipo y las aplicaciones de ${inSentence(organization.name)}, y cerrar la empresa.` : `Si acepta, verá el equipo y las aplicaciones de ${inSentence(organization.name)}, pero no podrá cambiar nada.`}
          onCancel={() => setAsking(null)} onProof={(proofToken) => send(asking, proofToken)}
        />
      ) : null}
    </>
  );
}

function MemberRoles({ role, onChoose }: { role: OrganizationRole; onChoose: (role: OrganizationRole) => void }) {
  return (
    <fieldset className="check-group panel-options">
      <legend>Papel</legend>
      {(["Reader", "Administrator"] as const).map((option) => (
        <label className="permission-option" key={option}>
          <input type="radio" name="invited-role" checked={role === option} onChange={() => onChoose(option)} />
          <span>
            <strong>{roleLabel(option)}</strong>
            <small>{option === "Reader" ? "Ve la empresa, su equipo y sus aplicaciones, pero no cambia nada." : "Además, invita y quita a gente, cambia las aplicaciones y puede cerrar la empresa."}</small>
          </span>
        </label>
      ))}
    </fieldset>
  );
}
