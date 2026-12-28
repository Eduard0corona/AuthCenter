import { useEffect, useRef } from "react";
import type { ApplicationFormState } from "./useApplications";

/** How saving a part of the application went, next to its button. */
export function SaveFooter({ form, what, label }: { form: ApplicationFormState; what: string; label: string }) {
  const { sending, saved, failure, refusal, outdated, discard } = form;
  const result = useRef<HTMLParagraphElement>(null);
  useEffect(() => { if (saved) result.current?.focus(); }, [saved]);
  return (
    <>
      {outdated ? (
        <div className="alert alert--error save-error" role="alert">
          <p>Alguien cambió {what} mientras escribías. Para no borrar su cambio, carga lo actual y vuelve a hacer el tuyo.</p>
          <button className="button button--small button--secondary" type="button" onClick={discard}>Cargar lo actual</button>
        </div>
      ) : failure || refusal ? <p className="alert alert--error panel-notice" role="alert">{failure || refusal}</p> : null}
      {saved ? <p className="alert alert--success panel-notice panel-focus" role="status" ref={result} tabIndex={-1}>Guardado.</p> : null}
      <div className="form-footer"><button className="button" disabled={sending || outdated}>{sending ? "Guardando…" : label}</button></div>
    </>
  );
}
