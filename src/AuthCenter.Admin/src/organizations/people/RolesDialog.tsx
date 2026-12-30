import { type FormEvent, useEffect, useEffectEvent, useId, useRef, useState } from "react";
import type { ApplicationPerson, ApplicationPersonRole } from "../../api/types";
import { useModalDialog } from "../../hooks/useModalDialog";
import { inSentence } from "../organizations";
import { Result } from "../Result";
import { describePeopleError } from "./people";

interface RolesDialogProps {
  /** Of the person and of the application, as they go in a sentence. */
  name: string;
  application: string;
  roles: ApplicationPersonRole[];
  /** The person as they are now; null when they are not found any more. */
  read: () => Promise<ApplicationPerson | null>;
  /** Changes the roles of the person that was shown; false when they had others by then. */
  onSave: (shown: ApplicationPerson, roleIds: string[]) => Promise<boolean>;
  onLost: () => void;
  onCancel: () => void;
}

/**
 * The roles of a person in the application. They are read when it opens, and again if somebody else
 * changed them before they are saved: nobody takes away what they have not seen. Render it only while it is asked for.
 */
export function RolesDialog({ name, application, roles, read, onSave, onLost, onCancel }: RolesDialogProps) {
  const title = useRef<HTMLHeadingElement>(null);
  const dialog = useModalDialog(true, title);
  const titleId = useId();
  const detailId = useId();
  const [shown, setShown] = useState<ApplicationPerson | null>(null);
  const [chosen, setChosen] = useState<string[]>([]);
  const [busy, setBusy] = useState<"reading" | "saving" | null>("reading");
  const [failure, setFailure] = useState("");
  /** The last save was refused because somebody else had changed them. */
  const [conflict, setConflict] = useState(false);

  function receive(now: ApplicationPerson | null): void {
    if (!now) return onLost();
    setShown(now);
    setChosen(now.roles.map(({ id }) => id));
    setBusy(null);
  }
  function fail(error: unknown): void {
    setFailure(describePeopleError(error));
    setBusy(null);
  }
  const readAtFirst = useEffectEvent((isOpen: () => boolean) => read().then((now) => { if (isOpen()) receive(now); }, (error: unknown) => { if (isOpen()) fail(error); }));
  useEffect(() => {
    let open = true;
    void readAtFirst(() => open);
    return () => { open = false; };
  }, []);

  async function submit(event: FormEvent): Promise<void> {
    event.preventDefault();
    if (busy) return;
    setFailure("");
    setBusy(shown ? "saving" : "reading");
    if (shown) setConflict(false);
    try {
      if (shown && await onSave(shown, chosen)) return;
      if (shown) setConflict(true);
      // What was on screen is not what they have: if it cannot be read, it is not offered.
      setShown(null);
      receive(await read());
    } catch (error) {
      fail(error);
    }
  }

  // One that the list does not have yet is not taken away without being seen.
  const all = shown ? [...roles, ...shown.roles.filter(({ id }) => !roles.some((role) => role.id === id))] : [];
  const held = shown?.roles.map((role) => inSentence(role.name)).join(", ");
  return (
    <dialog ref={dialog} className="dialog" aria-labelledby={titleId} aria-describedby={detailId} onCancel={(event) => { event.preventDefault(); if (busy !== "saving") onCancel(); }}>
      <form onSubmit={(event) => void submit(event)}>
        <div className="dialog__content">
          <h2 className="panel-focus" id={titleId} ref={title} tabIndex={-1}>Roles de {name}</h2>
          <p id={detailId}>Los cambios valen desde la próxima vez que entre. Si ahora tiene abierta {application}, puede seguir como estaba hasta que la aplicación vuelva a comprobarlo.</p>
          {conflict && shown ? <Result text={`No se guardó: alguien cambió sus roles mientras tanto. ${held ? `Ahora tiene: ${held}.` : "Ahora no tiene ninguno."} Revísalos y vuelve a guardar.`} failed /> : null}
          {shown ? (
            <div className="dialog__fields">
              {all.map((role) => (
                <label className="checkbox-field" key={role.id}>
                  <input type="checkbox" checked={chosen.includes(role.id)} onChange={(event) => { if (!busy) setChosen(event.target.checked ? [...chosen, role.id] : chosen.filter((id) => id !== role.id)); }} />
                  <span><bdi>{role.name}</bdi></span>
                </label>
              ))}
            </div>
          ) : busy ? <p className="panel-text" role="status">Mirando qué roles tiene ahora…</p> : null}
          {failure ? <p className="alert alert--error" role="alert">{failure}</p> : null}
        </div>
        <div className="dialog__actions">
          <button className="button button--secondary" type="button" disabled={busy === "saving"} onClick={onCancel}>Cancelar</button>
          <button className="button" aria-disabled={busy !== null}>{busy === "saving" ? "Guardando…" : shown || busy ? "Guardar" : "Reintentar"}</button>
        </div>
      </form>
    </dialog>
  );
}
