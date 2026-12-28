import { useRef, useState } from "react";
import { apiRequest } from "../../api/client";
import type { OrganizationDetail } from "../../api/types";
import { Field } from "../../components/Field";
import { ReauthenticationDialog } from "../../components/ReauthenticationDialog";
import { actionTexts, CHANGE_PURPOSE, describeOrganizationError, isOutdated, validateChange, type ChangeErrors, type OrganizationAction } from "./organizations";

interface OrganizationActionDialogProps {
  organization: OrganizationDetail;
  action: OrganizationAction;
  onCancel: () => void;
  onDone: (saved: OrganizationDetail, message: string) => void;
  /** The organization is no longer as the page shows it. */
  onOutdated: () => void;
}

/** Asks for the reason (and whom to appoint) and the password, and makes the change. Mounted while it is open. */
export function OrganizationActionDialog({ organization, action, onCancel, onDone, onOutdated }: OrganizationActionDialogProps) {
  const texts = actionTexts(action, organization.name, organization.status);
  const email = useRef<HTMLInputElement>(null);
  const reason = useRef<HTMLTextAreaElement>(null);
  const [errors, setErrors] = useState<ChangeErrors>({});
  // What was checked is what is sent, whatever is typed while the identity is verified.
  const payload = useRef<{ email?: string; reason: string } | null>(null);

  function validate(): boolean {
    const result = validateChange(action, { email: email.current?.value ?? "", reason: reason.current?.value ?? "" });
    payload.current = result.ok ? result.payload : null;
    setErrors(result.ok ? {} : result.errors);
    if (!result.ok) (result.errors.email ? email : reason).current?.focus();
    return result.ok;
  }

  async function change(proof: string): Promise<void> {
    try {
      const saved = await apiRequest<OrganizationDetail>(`/api/organization-administration/${organization.id}/${action === "appoint" ? "administrators" : action}`, {
        method: "POST", body: JSON.stringify(payload.current), headers: { "X-AuthCenter-Reauthentication": proof }
      });
      onDone(saved, texts.done(payload.current?.email ?? ""));
    } catch (error) {
      if (!isOutdated(error)) throw error;
      onOutdated();
    }
  }

  return (
    <ReauthenticationDialog open purpose={CHANGE_PURPOSE} title={texts.title} detail={texts.detail} confirmLabel={texts.confirm} dangerous={action === "suspend"} eyebrow="Confirma tu identidad" note="Es la contraseña de tu cuenta de AuthCenter. El cambio queda en el historial." describeError={describeOrganizationError} onCancel={onCancel} onProof={change} initialFocus={action === "appoint" ? email : reason} validate={validate}>
      {action === "appoint" ? <Field label="Correo de la persona" help="Necesita una cuenta de AuthCenter activa y con el correo confirmado." error={errors.email}><input ref={email} inputMode="email" autoComplete="off" autoCapitalize="none" spellCheck={false} aria-invalid={errors.email ? true : undefined} /></Field> : null}
      <Field label="Motivo" help={texts.reasonHelp} error={errors.reason}><textarea ref={reason} rows={3} aria-invalid={errors.reason ? true : undefined} /></Field>
    </ReauthenticationDialog>
  );
}
