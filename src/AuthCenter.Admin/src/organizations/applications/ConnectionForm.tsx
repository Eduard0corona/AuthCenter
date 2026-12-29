import { type FormEvent, useEffect, useRef, useState } from "react";
import { Link } from "react-router-dom";
import type { ApplicationType, OrganizationApplication } from "../../api/types";
import { Field } from "../../components/Field";
import { useOrganization } from "../useOrganization";
import { ADDRESS_FIELDS, type AddressProblems, type AddressTexts, addressTexts, connectionProblems, connectionRequest, refusedAddresses } from "./connection";
import { SaveFooter } from "./SaveFooter";
import { type ApplicationPart, useApplicationForm } from "./useApplications";

interface AddressField {
  label: string;
  /** How the documentation of the libraries calls it. */
  technicalName: string;
  help: string;
  /** What is added to the help while it may be tried on the own computer. */
  testing?: string;
  /** The only type of application that uses it. */
  only?: ApplicationType;
}

const FIELDS: Record<keyof AddressTexts, AddressField> = {
  redirectUris: { label: "Direcciones de regreso", technicalName: "Redirect URIs", help: "A dónde vuelve la gente después de entrar. Una por línea, escrita igual que en tu código." },
  postLogoutRedirectUris: { label: "Direcciones de salida", technicalName: "Post-logout redirect URIs", help: "A dónde vuelve después de cerrar sesión. Una por línea." },
  allowedOrigins: { label: "Sitios que se conectan", technicalName: "Allowed origins", help: "Desde qué sitios se comunica tu página con AuthCenter: sólo el principio de la dirección, como https://tienda.acme.com. Uno por línea.", only: "Browser" },
  backchannelLogoutUri: { label: "Aviso de cierre de sesión", technicalName: "Back-channel logout URI", help: "AuthCenter avisa aquí a tu servidor cuando alguien cierra su sesión.", testing: " Tiene que estar en internet: déjalo vacío mientras trabajas en tu equipo.", only: "Web" }
};

const CONNECTION: ApplicationPart<AddressTexts> = { read: addressTexts, request: connectionRequest };

interface ConnectionFormProps {
  application: OrganizationApplication;
  /** Hears whether something written is not saved yet. */
  onUnsaved: (unsaved: boolean) => void;
}

export function ConnectionForm({ application, onUnsaved }: ConnectionFormProps) {
  const { organization, canManage } = useOrganization();
  const { inTesting } = application;
  const form = useApplicationForm(application, CONNECTION);
  const { unsaved } = form;
  useEffect(() => onUnsaved(unsaved), [onUnsaved, unsaved]);
  const controls = useRef<Partial<Record<keyof AddressTexts, HTMLTextAreaElement | HTMLInputElement | null>>>({});
  const [problems, setProblems] = useState<AddressProblems>({});
  const stored = addressTexts(application);
  // One of the other type is not shown, unless it has something: it would be saved without being seen.
  const fields = ADDRESS_FIELDS.filter((field) => !FIELDS[field].only || FIELDS[field].only === application.type || stored[field]);

  if (!canManage)
    return (
      <section className="settings-panel" aria-labelledby="connection-title">
        <h2 className="panel-form-title" id="connection-title">Direcciones</h2>
        {form.refusal ? <p className="alert alert--error panel-notice" role="alert">{form.refusal}</p> : null}
        <dl className="panel-values">
          {fields.map((field) => (
            <div key={field}>
              <dt><Name field={field} /></dt>
              {stored[field] ? stored[field].split("\n").map((address) => <dd key={address}><code>{address}</code></dd>) : <dd className="muted">Ninguna</dd>}
            </div>
          ))}
        </dl>
      </section>
    );

  function show(found: AddressProblems): boolean {
    setProblems(found);
    const first = ADDRESS_FIELDS.find((field) => found[field]);
    if (first) controls.current[first]?.focus();
    return Boolean(first);
  }

  async function submit(event: FormEvent): Promise<void> {
    event.preventDefault();
    if (show(connectionProblems(form.values, !inTesting))) return;
    const refused = await form.save("/connection", application.connectionVersion);
    if (refused && !show(refusedAddresses(refused.details, form.values, refused.code === "ADDRESS_NOT_IN_VERIFIED_DOMAIN" ? stored : undefined)))
      form.setFailure("AuthCenter no aceptó alguna de las direcciones. Revisa que estén bien escritas.");
  }

  return (
    <section aria-labelledby="connection-title">
      <form className="settings-panel panel-addresses" noValidate onSubmit={(event) => void submit(event)}>
        <div>
          <h2 className="panel-form-title" id="connection-title">Direcciones</h2>
          <p className="panel-text">AuthCenter sólo lleva a la gente a las direcciones de estas listas. {inTesting
            ? "Si pruebas en tu equipo, añade también las de localhost."
            : <>En producción sólo valen las que empiezan por https:// y están en un <Link to={`/${organization.id}/dominios`}>dominio comprobado</Link>. Para trabajar en tu equipo, crea otra aplicación.</>}</p>
        </div>
        {fields.map((field) => {
          const control = {
            value: form.values[field], readOnly: form.sending, spellCheck: false, autoComplete: "off", "aria-invalid": Boolean(problems[field]),
            onChange: (event: { target: { value: string } }) => form.edit({ [field]: event.target.value })
          };
          return (
            <Field key={field} label={<Name field={field} />} help={problems[field] ? undefined : FIELDS[field].help + (inTesting ? FIELDS[field].testing ?? "" : "")} error={problems[field]}>
              {field === "backchannelLogoutUri"
                ? <input {...control} type="url" ref={(node) => { controls.current[field] = node; }} />
                : <textarea {...control} wrap="off" rows={Math.min(Math.max(form.values[field].split("\n").length, 2), 10)} ref={(node) => { controls.current[field] = node; }} />}
            </Field>
          );
        })}
        <SaveFooter form={form} what="las direcciones" label="Guardar direcciones" onDiscard={() => { setProblems({}); controls.current.redirectUris?.focus(); }} />
      </form>
    </section>
  );
}

function Name({ field }: { field: keyof AddressTexts }) {
  return <>{FIELDS[field].label} <small className="panel-technical">{FIELDS[field].technicalName}</small></>;
}
