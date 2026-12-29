import { type ChangeEvent, type FormEvent, useRef, useState } from "react";
import { Link } from "react-router-dom";
import { Field } from "../../components/Field";
import { useDebouncedValue } from "../../hooks/useDebouncedValue";
import { APPEARANCE, APPEARANCE_FIELDS, type AppearanceProblems, appearanceProblems, appearanceRequest, type AppearanceValues, colorProblems, LINK_FIELDS, readColor, refusedAppearance } from "./appearance";
import { SaveFooter } from "./SaveFooter";
import { type LogoState, SignInPreview } from "./SignInPreview";
import { useApplicationForm, useOpenApplication } from "./useApplications";

const COLORS = {
  primaryColor: { label: "Color de los botones", help: "También es el de los enlaces." },
  backgroundColor: { label: "Color del fondo", help: "Tiene que ser claro: el texto es oscuro." }
};

const LINKS: Record<(typeof LINK_FIELDS)[number], { label: string; help: string }> = {
  logoUrl: { label: "Dirección del logo", help: "La de la imagen, como https://acme.com/logo.png. Se ve pequeño, en un cuadrado: mejor si no es alargado." },
  supportUrl: { label: "Página de ayuda", help: "Quien no pueda entrar la abrirá en «Soporte»." },
  privacyUrl: { label: "Página de privacidad", help: "Se abre en «Privacidad»." },
  termsUrl: { label: "Página de términos", help: "Se abre en «Términos»." }
};

const LOGO_FAILED = "No pudimos cargar esta imagen, y quien entre tampoco la verá. Comprueba que la dirección sea la de la imagen y no la de una página, y que se abra sin iniciar sesión.";
const LOGO_HUGE = "Esta imagen es muy grande para lo pequeña que se ve, y tardará en aparecer. Usa una de unos 200 píxeles de lado.";

/** «Apariencia»: how the sign-in of the application looks. */
export default function AppearancePage() {
  const { organization, canManage, application } = useOpenApplication();
  const { inTesting, access } = application;
  const form = useApplicationForm(APPEARANCE);
  const { values, sending } = form;
  const controls = useRef<Partial<Record<keyof AppearanceValues, HTMLInputElement | null>>>({});
  const [problems, setProblems] = useState<AppearanceProblems>({});
  const [loaded, setLoaded] = useState<{ logo: string; state: LogoState } | null>(null);
  const request = appearanceRequest(values);
  const written = appearanceProblems(values);
  // Not at every key: each one would be asked to its server.
  const logo = useDebouncedValue(written.logoUrl ? "" : request.logoUrl ?? "", 500);
  const logoState = loaded?.logo === logo ? loaded.state : "loading";
  const [primary, background] = [readColor(values.primaryColor) ?? application.appearance.primaryColor, readColor(values.backgroundColor) ?? application.appearance.backgroundColor];
  const preview = (
    <SignInPreview primary={primary} background={background} values={values} logo={logo} logoState={logoState} onLogo={(state) => setLoaded({ logo, state })} access={access} inTesting={inTesting} />
  );

  if (!canManage)
    return (
      <section className="settings-panel" aria-labelledby="appearance-title">
        <h2 className="panel-form-title" id="appearance-title">Apariencia</h2>
        {form.refusal ? <p className="alert alert--error panel-notice" role="alert">{form.refusal}</p> : null}
        <div className="panel-appearance">
          <dl className="panel-values">
            <div><dt>Nombre de la aplicación</dt><dd>{application.appearance.name}</dd></div>
            {(["primaryColor", "backgroundColor"] as const).map((field) => <div key={field}><dt>{COLORS[field].label}</dt><dd><code>{application.appearance[field]}</code></dd></div>)}
            {LINK_FIELDS.map((field) => <div key={field}><dt>{LINKS[field].label}</dt>{application.appearance[field] ? <dd><code>{application.appearance[field]}</code></dd> : <dd className="muted">Ninguna</dd>}</div>)}
          </dl>
          {preview}
        </div>
        {inTesting && application.appearance.logoUrl ? <p className="panel-text">El logo se verá cuando la aplicación pase a producción.</p> : null}
      </section>
    );

  // As they are chosen, while there is something to choose again.
  const shown: AppearanceProblems = { ...problems, ...colorProblems(values.primaryColor, values.backgroundColor) };

  function show(found: AppearanceProblems): boolean {
    setProblems(found);
    const all = { ...found, ...colorProblems(values.primaryColor, values.backgroundColor) };
    const first = APPEARANCE_FIELDS.find((field) => all[field]);
    if (first) controls.current[first]?.focus();
    return Boolean(first);
  }

  async function submit(event: FormEvent): Promise<void> {
    event.preventDefault();
    if (show(written)) return;
    const refused = await form.save();
    if (refused && !show(refusedAppearance(refused.code, refused.details, values, application)))
      form.setFailure("AuthCenter no aceptó alguno de los datos. Revisa que estén bien escritos.");
  }

  function edit(field: keyof AppearanceValues, value: string): void {
    if (problems[field]) setProblems(Object.fromEntries(Object.entries(problems).filter(([wrong]) => wrong !== field)));
    form.edit({ [field]: value });
  }

  const control = (field: keyof AppearanceValues) => ({
    value: values[field], readOnly: sending, autoComplete: "off", "aria-invalid": Boolean(shown[field]),
    onChange: (event: ChangeEvent<HTMLInputElement>) => edit(field, event.target.value)
  });

  return (
    <form className="settings-panel" aria-label="Apariencia" noValidate onSubmit={(event) => void submit(event)}>
      <div className="panel-appearance">
        <div className="panel-appearance__fields">
          <Field label="Nombre de la aplicación" help={shown.name ? undefined : "Lo ve la gente al entrar y en sus invitaciones."} error={shown.name}>
            <input {...control("name")} ref={(node) => { controls.current.name = node; }} maxLength={120} />
          </Field>
          {(["primaryColor", "backgroundColor"] as const).map((field) => (
            <div className="panel-color" key={field}>
              <Field label={COLORS[field].label} help={shown[field] ? undefined : COLORS[field].help} error={shown[field]}>
                <input {...control(field)} ref={(node) => { controls.current[field] = node; }} spellCheck={false} maxLength={20} />
              </Field>
              <input
                type="color" aria-label={`Elegir el ${COLORS[field].label.toLowerCase()}`} value={(field === "primaryColor" ? primary : background).toLowerCase()} disabled={sending}
                onChange={(event) => edit(field, event.target.value.toUpperCase())}
              />
            </div>
          ))}
          {LINK_FIELDS.map((field) => (
            <div className="panel-link" key={field}>
              <Field label={LINKS[field].label} help={shown[field] ? undefined : LINKS[field].help} error={shown[field]}>
                <input {...control(field)} ref={(node) => { controls.current[field] = node; }} type="url" spellCheck={false} />
              </Field>
              {field === "logoUrl" && logo && logoState === "failed" ? <p className="alert alert--warning panel-notice" role="status">{LOGO_FAILED}</p> : null}
              {field === "logoUrl" && logo && logoState === "huge" ? <p className="alert alert--warning panel-notice" role="status">{LOGO_HUGE}</p> : null}
              {field === "logoUrl" && inTesting ? <p className="panel-text">El logo se verá cuando la aplicación pase a producción.</p> : null}
            </div>
          ))}
          <p className="panel-text">
            Las direcciones son opcionales y empiezan por https://. {inTesting ? "Para pasar a producción tendrán que estar en un " : "En producción, las nuevas tienen que estar en un "}
            <Link to={`/${organization.id}/dominios`}>dominio comprobado</Link>.
          </p>
        </div>
        {preview}
      </div>
      <SaveFooter
        form={form} what="la apariencia" label="Guardar apariencia" savedNote="Quien abrió la entrada hace poco puede verla como antes hasta 5 minutos más."
        onDiscard={() => { setProblems({}); controls.current.name?.focus(); }}
      />
    </form>
  );
}
