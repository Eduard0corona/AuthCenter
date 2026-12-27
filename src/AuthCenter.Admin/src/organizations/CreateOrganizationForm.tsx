import { type FormEvent, type ReactNode, useEffect, useId, useRef, useState } from "react";
import { apiRequest, ApiError } from "../api/client";
import type { Organization, OrganizationHome } from "../api/types";
import { Field } from "../components/Field";
import { type CreationAttempt, creationAttempt, describeError, httpsUrl, mayHaveBeenCreated, NAME_RULE, nameError } from "./organizations";

interface CreateOrganizationFormProps {
  home: OrganizationHome;
  /** Opened from the list, under its own heading, by whoever already has one. */
  additional: boolean;
  onCreated: (organization: Organization) => Promise<void>;
  /** The server decided otherwise than the home said: reads the home again. */
  onRefused: () => Promise<void>;
  /** The request had no answer: reads the list again, and tells whether it has an organization it did not have; null when it could not be read. */
  onUnanswered: () => Promise<boolean | null>;
  /** Only when there is something to go back to. */
  onCancel?: () => void;
}

const FOUND = "La empresa sí se creó: ya está en tu lista.";
const UNKNOWN = "No pudimos comprobar si la empresa ya se creó, así que no enviamos otra. Vuelve a intentarlo.";

export function CreateOrganizationForm({ home, additional, onCreated, onRefused, onUnanswered, onCancel }: CreateOrganizationFormProps) {
  const termsVersion = home.termsVersion ?? "";
  const nameInput = useRef<HTMLInputElement>(null);
  const termsInput = useRef<HTMLInputElement>(null);
  const attempt = useRef<CreationAttempt | null>(null);
  const termsErrorId = useId();
  const [name, setName] = useState("");
  // The version that was accepted, not just that one was: another version starts unaccepted.
  const [accepted, setAccepted] = useState<string | null>(null);
  const [nameProblem, setNameProblem] = useState<string | null>(null);
  const [termsMissing, setTermsMissing] = useState(false);
  const [termsRefused, setTermsRefused] = useState(false);
  const [failure, setFailure] = useState("");
  const [sending, setSending] = useState(false);
  const termsAccepted = accepted === termsVersion;
  const termsChanged = termsRefused || (accepted !== null && !termsAccepted);
  useEffect(() => { if (additional) nameInput.current?.focus(); }, [additional]);

  async function submit(event: FormEvent): Promise<void> {
    event.preventDefault();
    if (sending) return;
    const problem = nameError(name);
    setNameProblem(problem);
    setTermsMissing(!termsAccepted);
    setFailure("");
    if (problem) return nameInput.current?.focus();
    if (!termsAccepted) return termsInput.current?.focus();

    setSending(true);
    const body = JSON.stringify({ name: name.trim(), acceptedTermsVersion: accepted });
    try {
      // Another name is another organization: not before knowing that the first one was not created.
      if (attempt.current && attempt.current.body !== body) {
        const found = await onUnanswered();
        if (found) attempt.current = null;
        if (found !== false) {
          setFailure(found ? FOUND : UNKNOWN);
          return;
        }
      }
      attempt.current = creationAttempt(attempt.current, body);
      await onCreated(await apiRequest<Organization>("/api/organizations", { method: "POST", body, headers: { "Idempotency-Key": attempt.current.key } }));
    } catch (error) {
      if (!mayHaveBeenCreated(error)) attempt.current = null;
      await explain(error);
    } finally {
      setSending(false);
    }
  }

  async function explain(error: unknown): Promise<void> {
    const code = error instanceof ApiError ? error.code : "";
    if (code === "VALIDATION_FAILED") {
      setNameProblem(describeError(error));
      nameInput.current?.focus();
    } else if (code === "TERMS_CHANGED") {
      setAccepted(null);
      setTermsRefused(true);
      await onRefused();
    } else {
      setFailure(describeError(error));
      if (mayHaveBeenCreated(error)) lookForIt();
      else if (error instanceof ApiError) await onRefused();
    }
  }

  /** Not waited for: without a connection it does not end until there is one again. */
  function lookForIt(): void {
    const unanswered = attempt.current;
    void onUnanswered().then((found) => {
      if (!found || attempt.current !== unanswered) return;
      attempt.current = null;
      setFailure(FOUND);
    });
  }

  return (
    <form className="settings-panel" aria-label="Nueva empresa" noValidate onSubmit={(event) => void submit(event)}>
      {additional ? <h2 className="panel-form-title">Nueva empresa</h2> : null}
      <Field label="Nombre de la empresa" help={nameProblem ? undefined : NAME_RULE} error={nameProblem ?? undefined}>
        <input ref={nameInput} value={name} maxLength={120} autoComplete="organization" readOnly={sending} aria-invalid={Boolean(nameProblem)} onChange={(event) => setName(event.target.value)} />
      </Field>
      {termsChanged ? <p className="alert alert--warning panel-notice" role="alert">Los términos cambiaron. Léelos otra vez y acéptalos para continuar.</p> : null}
      <div>
        <label className="checkbox-field">
          <input
            ref={termsInput} type="checkbox" checked={termsAccepted} aria-invalid={termsMissing} aria-describedby={termsMissing ? termsErrorId : undefined}
            onChange={(event) => { if (sending) return; setAccepted(event.target.checked ? termsVersion : null); setTermsMissing(false); setTermsRefused(false); }}
          />
          <span>Acepto los <Document url={home.termsUrl}>términos del servicio</Document> y las <Document url={home.dataProcessingUrl}>condiciones de tratamiento de datos</Document>.</span>
        </label>
        {termsMissing ? <p className="field-error panel-field-error" id={termsErrorId}>Para crear la empresa hay que aceptar los términos y las condiciones.</p> : null}
      </div>
      {failure ? <p className="alert alert--error panel-notice" role="alert">{failure}</p> : null}
      <div className="form-footer">{onCancel ? <button className="button button--secondary" type="button" disabled={sending} onClick={onCancel}>Cancelar</button> : null}<button className="button" disabled={sending}>{sending ? "Creando…" : "Crear empresa"}</button></div>
    </form>
  );
}

function Document({ url, children }: { url: string | null; children: ReactNode }) {
  const href = httpsUrl(url);
  return href ? <a href={href} target="_blank" rel="noopener noreferrer">{children}<span className="sr-only"> (se abre en otra pestaña)</span></a> : children;
}
