import { type FormEvent, type RefObject, useRef, useState } from "react";
import type { OrganizationApplication } from "../../api/types";
import { Field } from "../../components/Field";
import { NAME_RULE, nameError } from "../organizations";
import { useOrganization } from "../useOrganization";
import { entryLabel, nobodyEnters, whoEntered } from "./applications";
import { SaveFooter } from "./SaveFooter";
import { type ApplicationPart, useApplicationForm } from "./useApplications";

const ACCESS: ApplicationPart<Pick<OrganizationApplication, "name" | "entry">> = {
  read: ({ name, entry }) => ({ name, entry }),
  request: ({ name, entry }) => ({ name: name.trim(), entry })
};

/** The name and who enters; for whoever cannot change them, only the latter: the name is the title. */
export function AccessForm({ application, entryChoice }: { application: OrganizationApplication; entryChoice: RefObject<HTMLFieldSetElement | null> }) {
  const { canManage } = useOrganization();
  const form = useApplicationForm(application, ACCESS);
  const nameInput = useRef<HTMLInputElement>(null);
  const [problem, setProblem] = useState<string | null>(null);
  const { name, entry } = form.values;
  // At the top of the page.
  const told = nobodyEnters(application);
  const full = whoEntered(application);
  const limit = application.inTesting ? `: hasta ${application.maxPeopleInTesting} personas mientras esté en pruebas` : "";
  const notice = full ? <p className="alert alert--warning panel-notice">{full}</p> : null;

  if (!canManage)
    return (
      <section className="settings-panel" aria-labelledby="access-title">
        <h2 className="panel-form-title" id="access-title">Quién entra</h2>
        {form.refusal ? <p className="alert alert--error panel-notice" role="alert">{form.refusal}</p> : null}
        <p className="panel-text">{entryLabel(application.entry)}.</p>
        {notice}
      </section>
    );

  async function submit(event: FormEvent): Promise<void> {
    event.preventDefault();
    const wrong = nameError(name);
    setProblem(wrong);
    if (wrong) return nameInput.current?.focus();
    if (await form.save("", application.version)) {
      setProblem(NAME_RULE);
      nameInput.current?.focus();
    }
  }

  return (
    <section aria-labelledby="access-title">
      <form className="settings-panel" noValidate onSubmit={(event) => void submit(event)}>
        <h2 className="panel-form-title" id="access-title">Nombre y quién entra</h2>
        <Field label="Nombre de la aplicación" help={problem ? undefined : "Lo ve la gente al entrar."} error={problem ?? undefined}>
          <input ref={nameInput} value={name} maxLength={120} autoComplete="off" readOnly={form.sending} aria-invalid={Boolean(problem)} onChange={(event) => form.edit({ name: event.target.value })} />
        </Field>
        <fieldset className="check-group panel-options panel-focus" ref={entryChoice} tabIndex={-1}>
          <legend>Quién entra</legend>
          {(["InviteOnly", "Open"] as const).map((option) => (
            <label className="permission-option" key={option}>
              <input type="radio" name="entry" checked={entry === option} onChange={() => { if (!form.sending) form.edit({ entry: option }); }} />
              <span>
                <strong>{entryLabel(option)}</strong>
                <small>{option === "Open" ? `Quien tenga una cuenta de AuthCenter y acepte compartir sus datos${limit}.` : `Sólo la gente que invites.${told ? "" : " Las invitaciones aún no están disponibles."} Quien ya entró puede seguir entrando.`}</small>
              </span>
            </label>
          ))}
        </fieldset>
        {notice}
        <SaveFooter form={form} what="el nombre o quién entra" label="Guardar cambios" onDiscard={() => { setProblem(null); nameInput.current?.focus(); }} />
      </form>
    </section>
  );
}
