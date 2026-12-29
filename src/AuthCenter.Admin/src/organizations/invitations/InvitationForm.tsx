import { type FormEvent, useEffect, useRef, useState } from "react";
import { ApiError } from "../../api/client";
import type { ApplicationRole, OrganizationInvitation, OrganizationRole } from "../../api/types";
import { Field } from "../../components/Field";
import { longDate } from "../../utils/format";
import { IdentityDialog } from "../IdentityDialog";
import { inSentence, mayHaveBeenCreated, roleLabel } from "../organizations";
import { Result } from "../Result";
import { useOrganization } from "../useOrganization";
import { describeInvitationError, isAboutAddress, readAddress, sentText } from "./invitations";
import type { InvitationChanges } from "./useInvitations";

interface InvitationFormProps {
  changes: InvitationChanges;
  /** Those of the application; without them, the invitation is to the team. */
  roles?: ApplicationRole[];
  /** Whoever is in the team, with those who are invited to it. */
  teamSize?: number;
  /** Only when it was opened by a button. */
  onClose?: () => void;
  onSent: () => void;
}

type Outcome = { sent: OrganizationInvitation; again: boolean } | { error: unknown; there?: OrganizationInvitation | undefined };

/** Invites one person after another: it stays open, with the role that was chosen. */
export function InvitationForm({ changes, roles, teamSize, onClose, onSent }: InvitationFormProps) {
  const { organization } = useOrganization();
  const input = useRef<HTMLInputElement>(null);
  const [email, setEmail] = useState("");
  const [chosen, setChosen] = useState(roles ? "" : "Reader");
  const [problem, setProblem] = useState<{ text: string } | null>(null);
  const [outcome, setOutcome] = useState<Outcome | null>(null);
  /** The address whose invitation waits for the identity to be confirmed. */
  const [asking, setAsking] = useState<string | null>(null);
  const [sending, setSending] = useState(false);
  const opened = Boolean(onClose);
  const byDefault = roles?.find((role) => role.isDefault);
  // One that is not there any more is not sent.
  const role = roles && !roles.some(({ id }) => id === chosen) ? "" : chosen;
  const [openedAtFirst] = useState(opened);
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
    if (roles) await send(read.address);
    else setAsking(read.address);
  }

  async function send(address: string, proofToken?: string): Promise<void> {
    setSending(true);
    try {
      const sent = await changes.invite(address, role, proofToken);
      setAsking(null);
      if (sent) show(sent, false);
    } catch (error) {
      // What can be tried again from the question is told there.
      if (proofToken && (mayHaveBeenCreated(error) || (error instanceof ApiError && error.code === "REAUTHENTICATION_REQUIRED"))) throw error;
      setAsking(null);
      if (isAboutAddress(error)) setProblem({ text: describeInvitationError(error) });
      else setOutcome({ error, there: error instanceof ApiError && error.code === "ALREADY_INVITED" ? changes.pendingFor(address) : undefined });
    } finally {
      setSending(false);
    }
  }

  async function resend(invitation: OrganizationInvitation): Promise<void> {
    if (sending) return;
    setSending(true);
    try {
      const sent = await changes.resend(invitation);
      if (sent) show(sent, true);
      else setOutcome(null);
    } catch (error) {
      setOutcome({ error });
    } finally {
      setSending(false);
    }
  }

  function show(sent: OrganizationInvitation, again: boolean): void {
    setOutcome({ sent, again });
    setEmail("");
    onSent();
  }

  return (
    <>
      <form className="settings-panel panel-domain-form" aria-label="Invitar a alguien" noValidate onSubmit={(event) => void submit(event)}>
        {outcome && "sent" in outcome ? <Result key={outcome.sent.id} text={sentText(outcome.sent, outcome.again)} /> : null}
        <Field label="Correo" error={problem?.text} help={problem ? undefined : "Le llegará un enlace para aceptar, que vale 7 días."}>
          <input ref={input} type="text" inputMode="email" value={email} autoCapitalize="none" autoComplete="off" spellCheck={false} readOnly={sending} aria-invalid={Boolean(problem)} onChange={(event) => { setEmail(event.target.value); setProblem(null); }} />
        </Field>
        {!roles ? <MemberRoles role={chosen as OrganizationRole} onChoose={setChosen} /> : roles.length ? (
          <Field label="Rol" help="Qué será dentro de la aplicación.">
            <select value={role} onChange={(event) => setChosen(event.target.value)}>
              <option value="">{byDefault ? `El de quien entra: ${byDefault.name}` : "Sin rol"}</option>
              {roles.filter(({ isDefault }) => !isDefault).map(({ id, name }) => <option key={id} value={id}>{name}</option>)}
            </select>
          </Field>
        ) : null}
        {outcome && "error" in outcome ? (
          outcome.there ? (
            <div className="alert alert--warning save-error">
              <p role="alert">{alreadyText(outcome.there, roles ? roles.find(({ id }) => id === role)?.name ?? null : role, !roles)}</p>
              <button className="button button--small button--secondary" type="button" aria-disabled={sending} onClick={() => void resend(outcome.there!)}>{sending ? "Reenviando…" : "Reenviar"}</button>
            </div>
          ) : <p className="alert alert--error panel-notice" role="alert">{describeInvitationError(outcome.error, teamSize)}</p>
        ) : null}
        <div className="form-footer">
          {onClose ? <button className="button button--secondary" type="button" disabled={sending} onClick={onClose}>Cerrar</button> : null}
          <button className="button" aria-disabled={sending}>{sending ? "Enviando…" : "Enviar la invitación"}</button>
        </div>
      </form>
      {asking ? (
        <IdentityDialog
          purpose="organization.member.change" title={`Invitar a ${asking}`} confirmLabel="Enviar la invitación"
          detail={role === "Administrator" ? `Si acepta, podrá cambiar el equipo y las aplicaciones de ${inSentence(organization.name)}, y cerrar la empresa.` : `Si acepta, verá el equipo y las aplicaciones de ${inSentence(organization.name)}, pero no podrá cambiar nada.`}
          onCancel={() => setAsking(null)} onProof={(proofToken) => send(asking, proofToken)}
        />
      ) : null}
    </>
  );
}

/** That it is sent with the role that it had, when another one was chosen now. */
function alreadyText({ email, role, expiresAt }: OrganizationInvitation, chosen: string | null, toTeam: boolean): string {
  const has = role === null ? "" : toTeam ? `, como ${roleLabel(role as OrganizationRole).toLowerCase()}` : `, con el rol «${role}»`;
  const other = role === chosen ? "" : ` Para darle otro ${toTeam ? "papel" : "rol"}, cancélala y hazle una nueva.`;
  return `${email} ya tiene una invitación pendiente${has}, que caduca el ${longDate(expiresAt)}. Puedes enviársela otra vez.${other}`;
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
