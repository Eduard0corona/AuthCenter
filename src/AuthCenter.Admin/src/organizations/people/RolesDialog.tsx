import { type FormEvent, useId, useState } from "react";
import type { ApplicationPersonRole } from "../../api/types";
import { useModalDialog } from "../../hooks/useModalDialog";
import { describePeopleError } from "./people";

interface RolesDialogProps {
  /** Of the person and of the application, as they go in a sentence. */
  name: string;
  application: string;
  held: ApplicationPersonRole[];
  roles: ApplicationPersonRole[];
  onSave: (roleIds: string[]) => Promise<void>;
  onCancel: () => void;
}

/** The roles of a person in the application. Render it only while it is asked for. */
export function RolesDialog({ name, application, held, roles, onSave, onCancel }: RolesDialogProps) {
  const dialog = useModalDialog(true);
  const titleId = useId();
  const detailId = useId();
  const [chosen, setChosen] = useState(() => held.map(({ id }) => id));
  const [saving, setSaving] = useState(false);
  const [failure, setFailure] = useState("");
  // One given since the list was read is not taken away without being seen.
  const all = [...roles, ...held.filter(({ id }) => !roles.some((role) => role.id === id))];

  async function save(event: FormEvent): Promise<void> {
    event.preventDefault();
    if (saving) return;
    setSaving(true);
    setFailure("");
    try {
      await onSave(chosen);
    } catch (error) {
      setFailure(describePeopleError(error));
    } finally {
      setSaving(false);
    }
  }

  return (
    <dialog ref={dialog} className="dialog" aria-labelledby={titleId} aria-describedby={detailId} onCancel={(event) => { event.preventDefault(); if (!saving) onCancel(); }}>
      <form onSubmit={(event) => void save(event)}>
        <div className="dialog__content">
          <h2 id={titleId}>Roles de {name}</h2>
          <p id={detailId}>Los cambios valen desde la próxima vez que entre. Si ahora está dentro de {application}, saldrá en 15 minutos como mucho.</p>
          <div className="dialog__fields">
            {all.map((role) => (
              <label className="checkbox-field" key={role.id}>
                <input type="checkbox" checked={chosen.includes(role.id)} onChange={(event) => setChosen(event.target.checked ? [...chosen, role.id] : chosen.filter((id) => id !== role.id))} />
                <span><bdi>{role.name}</bdi></span>
              </label>
            ))}
          </div>
          {failure ? <p className="alert alert--error" role="alert">{failure}</p> : null}
        </div>
        <div className="dialog__actions">
          <button className="button button--secondary" type="button" disabled={saving} onClick={onCancel}>Cancelar</button>
          <button className="button" aria-disabled={saving}>{saving ? "Guardando…" : "Guardar"}</button>
        </div>
      </form>
    </dialog>
  );
}
