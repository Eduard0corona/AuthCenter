import { useEffect, useRef } from "react";
import type { ApplicationFormState } from "./useApplications";

interface SaveFooterProps {
  form: ApplicationFormState;
  what: string;
  label: string;
  /** What to know once it is saved. */
  savedNote?: string;
  /** The rest of what the form was saying of what was written. */
  onDiscard: () => void;
}

/** How saving a part of the application went, next to its button. */
export function SaveFooter({ form, what, label, savedNote, onDiscard }: SaveFooterProps) {
  const { sending, saved, failure, refusal, outdated, notices, discard } = form;
  const result = useRef<HTMLParagraphElement>(null);
  useEffect(() => { if (saved) result.current?.focus(); }, [saved]);
  return (
    <>
      {notices.map((text) => <p className="alert alert--warning panel-notice" key={text}>{text}</p>)}
      {outdated ? (
        <div className="alert alert--error save-error" role="alert">
          <p>Alguien cambió {what} mientras escribías. Para no borrar su cambio, carga lo actual y vuelve a hacer el tuyo.</p>
          <button className="button button--small button--secondary" type="button" onClick={() => { discard(); onDiscard(); }}>Cargar lo actual</button>
        </div>
      ) : failure || refusal ? <p className="alert alert--error panel-notice" role="alert">{failure || refusal}</p> : null}
      {saved ? <p className="alert alert--success panel-notice panel-focus" role="status" ref={result} tabIndex={-1}>Guardado.{savedNote ? ` ${savedNote}` : ""}</p> : null}
      <div className="form-footer"><button className="button" disabled={sending || outdated}>{sending ? "Guardando…" : label}</button></div>
    </>
  );
}
