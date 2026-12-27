import { useEffect, useId, useRef, useState, type ReactNode, type RefObject } from "react";
import { apiRequest, ApiError } from "../api/client";
import { useModalDialog } from "../hooks/useModalDialog";

interface ReauthenticationDialogProps {
  open: boolean;
  purpose: string;
  title: string;
  detail: string;
  confirmLabel: string;
  dangerous?: boolean;
  onCancel: () => void;
  onProof: (proofToken: string) => Promise<void>;
  eyebrow?: string;
  /** Whose password it is. */
  note?: string;
  /** The text of a failure; by default, the server's message. */
  describeError?: (error: unknown) => string;
  /** What else the action needs, above the password. */
  children?: ReactNode;
  /** The field that takes the focus, instead of the password. */
  initialFocus?: RefObject<HTMLElement | null>;
  /** Checks those fields; when it answers false, no proof is asked for. */
  validate?: () => boolean;
}

const serverMessage = (error: unknown) => error instanceof ApiError ? error.message : "No pudimos verificar tu identidad.";

interface ProofResponse { proofToken: string; assuranceLevel: string; expiresIn: number; }

export function ReauthenticationDialog({ open, purpose, title, detail, confirmLabel, dangerous = false, onCancel, onProof, eyebrow = "Step-up obligatorio", note = "Se valida contra tu sesión administrativa y nunca corresponde a la cuenta objetivo.", describeError = serverMessage, children, initialFocus, validate }: ReauthenticationDialogProps) {
  const password = useRef<HTMLInputElement>(null);
  const dialog = useModalDialog(open, initialFocus ?? password);
  const titleId = useId();
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const errorMessage = useRef<HTMLParagraphElement>(null);
  // On a small screen it is below the visible part of the dialog.
  useEffect(() => { if (error) errorMessage.current?.scrollIntoView?.({ block: "nearest" }); }, [error]);
  async function submit(event: React.FormEvent) { event.preventDefault(); if (validate && !validate()) { setError(""); return; } const value = password.current?.value ?? ""; if (!value) { setError("Escribe tu contraseña actual."); return; } setBusy(true); setError(""); try { const proof = await apiRequest<ProofResponse>("/api/auth/reauth/password", { method: "POST", body: JSON.stringify({ purpose, password: value }) }); if (password.current) password.current.value = ""; await onProof(proof.proofToken); } catch (caught) { setError(describeError(caught)); } finally { setBusy(false); } }
  return <dialog ref={dialog} className="dialog" aria-labelledby={titleId} onCancel={event => { event.preventDefault(); if (!busy) onCancel(); }}><form onSubmit={event => void submit(event)}><div className="dialog__content"><p className="eyebrow">{eyebrow}</p><h2 id={titleId}>{title}</h2><p>{detail}</p>{children ? <div className="dialog__fields">{children}</div> : null}<label className="field"><span>Tu contraseña actual</span><input ref={password} type="password" autoComplete="current-password" disabled={busy} /></label><p className="muted">{note}</p>{error ? <p className="alert alert--error" role="alert" ref={errorMessage}>{error}</p> : null}</div><div className="dialog__actions"><button className="button button--secondary" type="button" onClick={onCancel} disabled={busy}>Cancelar</button><button className={`button ${dangerous ? "button--danger" : ""}`} disabled={busy}>{busy ? "Verificando…" : confirmLabel}</button></div></form></dialog>;
}
