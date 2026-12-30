import { type FormEvent, type ReactNode, useRef, useState } from "react";
import { Link } from "react-router-dom";
import type { ApplicationRole } from "../../api/types";
import { Field } from "../../components/Field";
import { PageState } from "../../components/PageState";
import { LoadError } from "../LoadError";
import { useRoleList } from "../people/usePeople";
import { useMembershipLoss } from "../useOrganization";
import { ACCESS, accessConsequences, accessRequest, domainsProblem, domainText, mixesAlphabets, readableDomain, waysIn } from "./access";
import { entryLabel, whoEntered } from "./applications";
import { SaveFooter } from "./SaveFooter";
import { useApplicationForm, useOpenApplication } from "./useApplications";

/** «Acceso»: who enters the application and how they sign in. */
export default function AccessPage() {
  const { application } = useOpenApplication();
  const roles = useRoleList(application.id);
  const lost = useMembershipLoss(roles.error);

  if (roles.isPending || lost) return <PageState title="Cargando el acceso" busy />;
  if (!roles.data) return <LoadError title="No pudimos cargar el acceso" error={roles.error} onRetry={() => void roles.refetch()} />;
  return <AccessForm roles={roles.data} />;
}

const PASSKEYS = "Las passkeys funcionan siempre.";

function AccessForm({ roles }: { roles: ApplicationRole[] }) {
  const { organization, canManage, application } = useOpenApplication();
  const form = useApplicationForm(ACCESS);
  const domainsInput = useRef<HTMLTextAreaElement>(null);
  const firstOption = useRef<HTMLInputElement>(null);
  const [problem, setProblem] = useState<string | null>(null);
  /** The way in that somebody tried to turn off being the only one. */
  const [needed, setNeeded] = useState<"allowPassword" | "allowEmailLink" | null>(null);
  const { values, edit, sending } = form;
  const { entry, allowPassword, allowEmailLink, requireMfa, domains, defaultRoleId } = values;
  const full = whoEntered(application);
  const notice = full ? <p className="alert alert--warning panel-notice">{full}</p> : null;

  if (!canManage) {
    const { access } = application;
    return (
      <section className="settings-panel" aria-labelledby="access-title">
        <h2 className="panel-form-title" id="access-title">Acceso</h2>
        {form.refusal ? <p className="alert alert--error panel-notice" role="alert">{form.refusal}</p> : null}
        <dl className="panel-values">
          <Value label="Quién entra">{entryLabel(access.entry)}</Value>
          <Value label="Con qué entran">{waysIn(access)}. {PASSKEYS}</Value>
          <Value label="Segundo factor">{access.requireMfa ? "Se pide a todos" : "Sólo a quien lo tenga puesto en su cuenta"}</Value>
          <Value label="Correos que se admiten">{access.emailDomains.length ? access.emailDomains.map((domain) => <span className="panel-line" key={domain}>{domainText(domain)}</span>) : "Todos"}</Value>
          <Value label="Rol habitual">{roles.find(({ id }) => id === access.defaultRoleId)?.name ?? "Ninguno"}</Value>
        </dl>
        {notice}
      </section>
    );
  }

  function toggle(way: "allowPassword" | "allowEmailLink"): void {
    if (sending) return;
    const other = way === "allowPassword" ? allowEmailLink : allowPassword;
    if (values[way] && !other) return setNeeded(way);
    setNeeded(null);
    edit({ [way]: !values[way] });
  }

  async function submit(event: FormEvent): Promise<void> {
    event.preventDefault();
    const wrong = domainsProblem(domains);
    setProblem(wrong);
    if (wrong) return domainsInput.current?.focus();
    // Everything else is chosen, so it can only be a domain that the server knows better.
    if (await form.save()) {
      setProblem("AuthCenter no acepta alguno de estos dominios. Revisa que estén bien escritos.");
      domainsInput.current?.focus();
    }
  }

  const request = domainsProblem(domains) ? null : accessRequest(values);
  const consequences = request ? accessConsequences(application.access, request, roles) : [];
  const mixed = request?.emailDomains.filter((domain) => mixesAlphabets(readableDomain(domain))) ?? [];
  const limit = application.inTesting ? ` Hasta ${application.maxPeopleInTesting} personas mientras esté en pruebas.` : "";
  return (
    <form className="settings-panel panel-access" aria-label="Acceso" noValidate onSubmit={(event) => void submit(event)}>
      <Options legend="Quién entra">
        {(["InviteOnly", "Open"] as const).map((option, index) => (
          <Option
            key={option} type="radio" name="entry" checked={entry === option} title={entryLabel(option)} onChange={() => { if (!sending) edit({ entry: option }); }} {...(index ? {} : { input: firstOption })}
            detail={option === "Open"
              ? `${allowPassword ? "Quien tenga una cuenta de AuthCenter o se la cree al entrar" : "Quien ya tenga una cuenta de AuthCenter"}, y acepte compartir sus datos.${domains.trim() ? " Con un correo de los que se admiten, más abajo." : ""}${limit}`
              : "Sólo la gente que invites en «Personas». Quien ya entró puede seguir entrando."}
          />
        ))}
        {notice}
      </Options>
      <Options legend="Con qué entran" note={PASSKEYS}>
        <Option type="checkbox" checked={allowPassword} title="Contraseña" detail="La de su cuenta de AuthCenter." onChange={() => toggle("allowPassword")} />
        <Option type="checkbox" checked={allowEmailLink} title="Enlace por correo" detail="Escriben su correo y reciben un enlace que los deja dentro, sin contraseña." onChange={() => toggle("allowEmailLink")} />
        {needed ? (
          <p className="field-error panel-field-error" role="alert">
            {needed === "allowPassword" ? "La contraseña es ahora la única forma de entrar. Activa antes el enlace por correo." : "El enlace por correo es ahora la única forma de entrar. Activa antes la contraseña."}
          </p>
        ) : null}
      </Options>
      <Options legend="Segundo factor">
        <Option type="checkbox" checked={requireMfa} title="Pedirlo a todos" detail="Además de lo anterior, un código de una app de su teléfono. Así no basta con robar una contraseña. A quien entra con una passkey no se le pide." onChange={() => { if (!sending) edit({ requireMfa: !requireMfa }); }} />
      </Options>
      <Field
        label="Correos que se admiten" error={problem ?? undefined}
        help={problem ? undefined : "Escribe los dominios de tus correos, uno por línea, como acme.com: así sólo entra e invitas a gente con un correo de esos. Vacío, se admiten todos. Quien ya está dentro sigue."}
      >
        <textarea
          ref={domainsInput} value={domains} rows={Math.min(Math.max(domains.split("\n").length, 2), 10)} placeholder="acme.com" readOnly={sending} spellCheck={false} autoComplete="off" autoCapitalize="none"
          aria-invalid={Boolean(problem)} onChange={(event) => { setProblem(null); edit({ domains: event.target.value }); }}
        />
      </Field>
      {mixed.map((domain) => <p className="alert alert--warning panel-notice panel-line" key={domain}>«{readableDomain(domain)}» mezcla letras de varios alfabetos. En internet es {domain}.</p>)}
      {roles.length || defaultRoleId ? (
        <Field label="Rol habitual" help="Lo recibe quien entra por primera vez, si su invitación no le da otro. Los que ya están dentro no cambian.">
          <select value={defaultRoleId ?? ""} onChange={(event) => { if (!sending) edit({ defaultRoleId: event.target.value || null }); }}>
            <option value="">Ninguno</option>
            {roles.map(({ id, name }) => <option key={id} value={id}>{name}</option>)}
            {defaultRoleId && !roles.some(({ id }) => id === defaultRoleId) ? <option value={defaultRoleId} disabled>Un rol que se borró</option> : null}
          </select>
        </Field>
      ) : <p className="panel-text">Si creas roles en <Link to={`/${organization.id}/aplicaciones/${application.id}/personas`}>Personas</Link>, aquí podrás dar uno a quien entre.</p>}
      {consequences.length ? (
        <div className="alert alert--info panel-consequences">
          <p>Cuando guardes:</p>
          <ul>{consequences.map((text) => <li key={text}>{text}</li>)}</ul>
        </div>
      ) : null}
      <SaveFooter form={form} what="el acceso" label="Guardar acceso" onDiscard={() => { setProblem(null); setNeeded(null); firstOption.current?.focus(); }} />
    </form>
  );
}

function Value({ label, children }: { label: string; children: ReactNode }) {
  return <div><dt>{label}</dt><dd>{children}</dd></div>;
}

function Options({ legend, note, children }: { legend: string; note?: string; children: ReactNode }) {
  return (
    <fieldset className="check-group panel-options">
      <legend>{legend}</legend>
      {children}
      {note ? <p className="panel-text">{note}</p> : null}
    </fieldset>
  );
}

interface OptionProps {
  type: "radio" | "checkbox";
  name?: string;
  checked: boolean;
  title: string;
  detail: string;
  input?: React.Ref<HTMLInputElement>;
  onChange: () => void;
}

function Option({ title, detail, input, ...control }: OptionProps) {
  return (
    <label className="permission-option">
      <input ref={input} {...control} />
      <span><strong>{title}</strong><small>{detail}</small></span>
    </label>
  );
}
