import { useId, useRef, useState } from "react";
import { useModalDialog } from "../hooks/useModalDialog";

interface SecretRevealDialogProps {
  open: boolean;
  secret: string;
  title: string;
  onClose: () => void;
  /** Whose memory keeps it while it is open; by default, the console's. */
  keptBy?: string;
  /**
   * Holds the secret until the person says that they saved it: the second Escape, which browsers do
   * not let a page refuse, opens it again. Copying it comes first, and without permission leaves it selected for the keyboard.
   */
  guarded?: boolean;
}

export function SecretRevealDialog({ open, secret, title, onClose, keptBy = "de la consola", guarded = false }: SecretRevealDialogProps) {
  const dialog = useModalDialog(open);
  const titleId = useId();
  const value = useRef<HTMLElement>(null);
  const [copied, setCopied] = useState(false);
  const [copyError, setCopyError] = useState(false);

  async function copy(): Promise<void> {
    try {
      await navigator.clipboard.writeText(secret);
      setCopied(true);
      setCopyError(false);
    } catch {
      setCopyError(true);
      if (guarded && value.current) window.getSelection()?.selectAllChildren(value.current);
    }
  }

  const copyFirst = guarded && !copied;
  return <dialog ref={dialog} className="dialog" aria-labelledby={titleId} onCancel={(event) => event.preventDefault()} onClose={() => { if (guarded && open) dialog.current?.showModal(); }}>
    <div className="dialog__content">
      <p className="eyebrow">Secreto de un solo uso</p>
      <h2 id={titleId}>{title}</h2>
      <p>Guárdalo ahora en un gestor seguro. AuthCenter no podrá volver a mostrar este valor.</p>
      <div className="secret-reveal"><code ref={value}>{secret}</code></div>
      {copyError ? <p className="alert alert--error" role="alert">No pudimos copiarlo automáticamente. Selecciona el valor y cópialo manualmente.</p> : null}
      {copied ? <p className="alert alert--success" role="status">Secreto copiado. Evita pegarlo en chats, tickets o logs.</p> : <p className="alert alert--warning">Cerrar esta ventana elimina el secreto de la memoria {keptBy}.</p>}
    </div>
    <div className={`dialog__actions ${guarded ? "dialog__actions--in-order" : ""}`.trim()}>
      <button className={`button ${copyFirst ? "" : "button--secondary"}`.trim()} type="button" onClick={() => void copy()}>{copied ? "Copiado" : "Copiar secreto"}</button>
      <button className={`button ${copyFirst ? "button--secondary" : ""}`.trim()} type="button" onClick={() => { setCopied(false); setCopyError(false); onClose(); }}>Ya guardé el secreto</button>
    </div>
  </dialog>;
}
