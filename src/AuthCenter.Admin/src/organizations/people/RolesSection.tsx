import { type FormEvent, useEffect, useRef, useState } from "react";
import { ApiError } from "../../api/client";
import type { ApplicationRole } from "../../api/types";
import { ConfirmDialog } from "../../components/ConfirmDialog";
import { Field } from "../../components/Field";
import { Result } from "../Result";
import { useOrganization } from "../useOrganization";
import { inSentence } from "../organizations";
import { count, describePeopleError, roleNameError } from "./people";
import type { PeopleChanges } from "./usePeople";

/** The roles that the application can give: they are created and deleted, and their name does not change. */
export function RolesSection({ roles, changes }: { roles: ApplicationRole[]; changes: PeopleChanges }) {
  const { canManage } = useOrganization();
  const [done, setDone] = useState<{ created: ApplicationRole } | { deleted: ApplicationRole } | null>(null);
  return (
    <section className="panel-part" aria-labelledby="roles-title">
      <div className="panel-part__heading"><h2 id="roles-title">Roles</h2></div>
      <p className="panel-text">Un rol dice qué es cada persona dentro de tu aplicación, como «Cajero» o «Gerente». Lo que puede hacer cada uno lo decide la propia aplicación: si no los usa, no necesitas ninguno.</p>
      {done && "deleted" in done ? <Result key={done.deleted.id} text={`Borraste el rol ${inSentence(done.deleted.name)}.`} /> : null}
      {roles.length ? (
        <ul className="panel-list" aria-labelledby="roles-title">
          {roles.map((role) => (
            <RoleRow
              key={role.id} role={role} changes={changes} created={done !== null && "created" in done && done.created.id === role.id}
              onStart={() => setDone(null)} onDeleted={() => setDone({ deleted: role })}
            />
          ))}
        </ul>
      ) : <p className="panel-text">La aplicación todavía no tiene roles.</p>}
      {canManage ? <NewRoleForm changes={changes} onStart={() => setDone(null)} onCreated={(created) => setDone({ created })} /> : null}
    </section>
  );
}

interface RoleRowProps {
  role: ApplicationRole;
  changes: PeopleChanges;
  created: boolean;
  onStart: () => void;
  onDeleted: () => void;
}

function RoleRow({ role, changes, created, onStart, onDeleted }: RoleRowProps) {
  const { canManage } = useOrganization();
  const [question, setQuestion] = useState<"asked" | "sent" | null>(null);
  const [failure, setFailure] = useState<{ error: unknown; at: number } | null>(null);

  async function remove(): Promise<void> {
    setQuestion("sent");
    try {
      if (await changes.deleteRole(role)) onDeleted();
    } catch (error) {
      setFailure({ error, at: Date.now() });
    } finally {
      setQuestion(null);
    }
  }

  return (
    <li className="panel-row panel-row--short">
      <div className="panel-member__person">
        <strong><bdi>{role.name}</bdi></strong>{role.isDefault ? <span className="tag">Habitual</span> : null}
        <span className="cell-detail">{role.people ? count(role.people, "persona", "personas") : "Nadie lo tiene"}{role.isDefault ? ". Lo recibe quien entra si no le diste otro." : ""}</span>
      </div>
      {canManage ? (
        <div className="button-group panel-row__actions">
          <button className="button button--small button--danger-quiet" type="button" onClick={() => { setFailure(null); onStart(); setQuestion("asked"); }}>Borrar<span className="sr-only"> {role.name}</span></button>
        </div>
      ) : null}
      {failure ? <Result key={failure.at} text={describePeopleError(failure.error)} failed /> : created ? <Result text={`Creaste el rol ${inSentence(role.name)}.`} /> : null}
      {question ? (
        <ConfirmDialog
          open busy={question === "sent"} title={`Borrar el rol ${inSentence(role.name)}`} confirmLabel="Borrar" dangerous onConfirm={() => void remove()} onCancel={() => setQuestion(null)}
          detail="Ya no podrás dárselo a nadie. Si alguien lo tiene, no se borra."
        />
      ) : null}
    </li>
  );
}

function NewRoleForm({ changes, onStart, onCreated }: { changes: PeopleChanges; onStart: () => void; onCreated: (role: ApplicationRole) => void }) {
  const input = useRef<HTMLInputElement>(null);
  const [name, setName] = useState("");
  const [problem, setProblem] = useState<{ text: string } | null>(null);
  const [failure, setFailure] = useState("");
  const [sending, setSending] = useState(false);
  useEffect(() => { if (problem) input.current?.focus(); }, [problem]);

  async function submit(event: FormEvent): Promise<void> {
    event.preventDefault();
    if (sending) return;
    onStart();
    setFailure("");
    const wrong = roleNameError(name);
    setProblem(wrong ? { text: wrong } : null);
    if (wrong) return;
    setSending(true);
    try {
      const created = await changes.createRole(name.trim());
      if (created) {
        setName("");
        onCreated(created);
      }
    } catch (error) {
      const text = describePeopleError(error);
      if (error instanceof ApiError && (error.code === "VALIDATION_FAILED" || error.code === "ROLE_EXISTS")) setProblem({ text });
      else setFailure(text);
    } finally {
      setSending(false);
    }
  }

  return (
    <form className="settings-panel" aria-label="Crear un rol" noValidate onSubmit={(event) => void submit(event)}>
      <Field label="Nombre del rol nuevo" error={problem?.text} help={problem ? undefined : "Tu aplicación recibe este nombre tal cual, en el dato «role». No se puede cambiar después: tendrías que borrarlo y crear otro."}>
        <input ref={input} value={name} autoComplete="off" readOnly={sending} aria-invalid={Boolean(problem)} onChange={(event) => { setName(event.target.value); setProblem(null); }} />
      </Field>
      {failure ? <p className="alert alert--error panel-notice" role="alert">{failure}</p> : null}
      <div className="form-footer"><button className="button button--secondary" aria-disabled={sending}>{sending ? "Creando…" : "Crear rol"}</button></div>
    </form>
  );
}
