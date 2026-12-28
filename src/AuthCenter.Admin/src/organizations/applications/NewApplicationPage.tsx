import { useQueryClient } from "@tanstack/react-query";
import { type FormEvent, type ReactNode, useEffect, useId, useRef, useState } from "react";
import { Link, useNavigate } from "react-router-dom";
import { apiRequest, ApiError } from "../../api/client";
import type { ApplicationType, CreatedOrganizationApplication, OrganizationApplicationList, OrganizationApplicationSummary } from "../../api/types";
import { Breadcrumbs } from "../../components/Breadcrumbs";
import { ConfirmDialog } from "../../components/ConfirmDialog";
import { Field } from "../../components/Field";
import { PageHeader } from "../../components/PageHeader";
import { PageState } from "../../components/PageState";
import { LoadError } from "../LoadError";
import { type CreationAttempt, creationAttempt, mayHaveBeenCreated, NAME_RULE, nameError } from "../organizations";
import { useMembershipLoss, useOrganization, useOrganizationChanges } from "../useOrganization";
import { applicationKey, applicationsKey, applicationsUrl, describeApplicationError, limitReached, typeLabel } from "./applications";
import { urlHelp, urlProblem } from "./connection";
import { useApplicationList } from "./useApplications";
import { useLeaveQuestion } from "./useLeaveQuestion";

const TYPES: Record<ApplicationType, string> = {
  Web: "Tus páginas las genera un servidor que puede guardar un secreto, como ASP.NET, PHP o Node.js. Si tienes dudas, es la más segura.",
  Browser: "Es sólo JavaScript que corre en el navegador, sin servidor propio, como React o Vue en un alojamiento de archivos. No lleva secreto."
};

export default function NewApplicationPage() {
  const { organization, canManage } = useOrganization();
  const list = useApplicationList();
  const lost = useMembershipLoss(list.error);
  const [sent, setSent] = useState(false);
  const home = `/${organization.id}`;

  if (!canManage)
    return <Unavailable home={home}>{organization.status === "Active" ? "Sólo quien administra la empresa puede crear aplicaciones." : "Mientras la empresa esté suspendida no se pueden crear aplicaciones."}</Unavailable>;
  if (list.isPending || lost) return <PageState title="Preparando la nueva aplicación" busy />;
  if (!list.data) return <LoadError title="No pudimos comprobar si puedes crear otra aplicación" error={list.error} onRetry={() => void list.refetch()} />;
  // What was sent may be what reached the limit: only this form can bring its secret.
  if (!list.data.canCreate && !sent) return <Unavailable home={home}>{limitReached(list.data.applications)}</Unavailable>;
  return (
    <>
      <Breadcrumbs items={[{ label: "Aplicaciones", to: home }, { label: "Nueva aplicación" }]} />
      <PageHeader title="Nueva aplicación" description="Con estos datos AuthCenter prepara la conexión. Después verás los pasos para terminarla en tu código." />
      <NewApplicationForm
        home={home} applications={list.data.applications} onSent={setSent}
        readAgain={async () => { const { data, isError } = await list.refetch(); return isError || !data ? null : data; }}
      />
    </>
  );
}

function Unavailable({ home, children }: { home: string; children: string }) {
  return <PageState tone="forbidden" title="No puedes crear otra aplicación" detail={children} action={<Link className="button" to={home}>Ver las aplicaciones</Link>} />;
}

/** What was sent, and the applications that there were before. */
interface Sent extends CreationAttempt {
  name: string;
  type: ApplicationType;
  url: string;
  known: Set<string>;
  /** They were told that it was created: sending other values is asking for another one. */
  told?: boolean;
  /** The server, or what is before it, answered that it was not finished, and not yet how it ended. */
  running?: boolean;
}

/** Whether the answer says that it goes on: the server's own, or that of a gateway that stopped waiting. */
const goesOn = (error: unknown) => error instanceof ApiError && (error.code === "IDEMPOTENCY_KEY_IN_PROGRESS" || error.status === 502 || error.status === 504);

interface NewApplicationFormProps {
  home: string;
  applications: OrganizationApplicationSummary[];
  /** Whether there is a creation that the server may have made and did not refuse. */
  onSent: (pending: boolean) => void;
  /** Null when it could not be read. */
  readAgain: () => Promise<OrganizationApplicationList | null>;
}

function NewApplicationForm({ home, applications, onSent, readAgain }: NewApplicationFormProps) {
  const { organization, showSecret } = useOrganization();
  const { attempt, refusal, clearRefusal } = useOrganizationChanges(describeApplicationError);
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const nameInput = useRef<HTMLInputElement>(null);
  const typeInput = useRef<HTMLInputElement>(null);
  const urlInput = useRef<HTMLInputElement>(null);
  const typeProblemId = useId();
  const sent = useRef<Sent | null>(null);
  const [name, setName] = useState("");
  const [type, setType] = useState<ApplicationType | null>(null);
  const [url, setUrl] = useState("");
  const [problems, setProblems] = useState<{ name?: string | null; type?: string | null; url?: string | null }>({});
  const [failure, setFailure] = useState<ReactNode>(null);
  const [sending, setSending] = useState(false);
  const { asking, stay, leave } = useLeaveQuestion(sending);
  const gone = useRef(false);
  useEffect(() => {
    gone.current = false;
    return () => { gone.current = true; };
  }, []);

  async function submit(event: FormEvent): Promise<void> {
    event.preventDefault();
    if (sending) return;
    const found = { name: nameError(name), type: type ? null : "Elige una de las dos.", url: urlProblem(url.trim()) };
    setProblems(found);
    setFailure(null);
    clearRefusal();
    if (found.name) return nameInput.current?.focus();
    if (!type) return typeInput.current?.focus();
    if (found.url) return urlInput.current?.focus();

    setSending(true);
    try {
      await create(type);
    } catch (error) {
      if (mayHaveBeenCreated(error)) {
        // A lost connection or a limit of requests says nothing of the one that was running; a failure of the server, that it ended.
        if (sent.current && goesOn(error)) sent.current.running = true;
        else if (sent.current && error instanceof ApiError && error.status === 500) sent.current.running = false;
        lookForIt(error);
      }
      else {
        refused();
        explain(error);
      }
    } finally {
      setSending(false);
    }
  }

  async function create(chosen: ApplicationType): Promise<void> {
    // It is where the secret is shown, once: without that page, nothing is created.
    await import("./ApplicationPage");
    const values = { name: name.trim(), type: chosen, url: url.trim() };
    const body = JSON.stringify(values);
    // Other values are another application: not before knowing that the first one was not created.
    if (sent.current && sent.current.body !== body && !sent.current.told) {
      const list = await readAgain();
      const made = list && madeOf(sent.current, list);
      if (!list || made) {
        setFailure(made ? <Made application={made} home={home} /> : `No pudimos comprobar si «${sent.current.name}» ya se creó, así que no enviamos otra. Vuelve a intentarlo.`);
        if (made) sent.current.told = true;
        return;
      }
      if (sent.current.running) return setFailure(<Running sent={sent.current} onRestore={restore} />);
    }
    // They left while the page or the list was being read.
    if (gone.current) return;
    const next = creationAttempt(sent.current, body);
    if (next !== sent.current) sent.current = { ...next, ...values, known: new Set(applications.map((application) => application.id)) };
    onSent(true);
    const done = await attempt(async () => {
      const created = await apiRequest<CreatedOrganizationApplication>(applicationsUrl(organization.id), { method: "POST", body, headers: { "Idempotency-Key": next.key } });
      openCreated(created);
    });
    if (!done) refused();
  }

  /** Back to what was sent, the only thing that may be sent again meanwhile. */
  function restore(previous: Sent): void {
    setName(previous.name);
    setType(previous.type);
    setUrl(previous.url);
    setProblems({});
    setFailure(null);
    nameInput.current?.focus();
  }

  function refused(): void {
    sent.current = null;
    onSent(false);
  }

  function openCreated({ application, clientSecret }: CreatedOrganizationApplication): void {
    void queryClient.invalidateQueries({ queryKey: applicationsKey(organization.id), exact: true });
    // They were told that they would not see its secret.
    if (gone.current) return;
    queryClient.setQueryData(applicationKey(organization.id, application.id), application);
    if (clientSecret) showSecret({ applicationId: application.id, value: clientSecret });
    void navigate(`${home}/aplicaciones/${application.id}`, { replace: true });
  }

  /** Not waited for: without a connection it does not end until there is one again. */
  function lookForIt(error: unknown): void {
    const unanswered = sent.current;
    explain(error);
    if (!unanswered) return;
    void readAgain().then((list) => {
      if (sent.current === unanswered && list && madeOf(unanswered, list))
        setFailure(`«${unanswered.name}» sí se creó, pero no nos llegó la respuesta. Pulsa otra vez «Crear aplicación» para terminar: no se creará otra.`);
    });
  }

  function explain(error: unknown): void {
    if (!(error instanceof ApiError) || error.code !== "VALIDATION_FAILED") return setFailure(describeApplicationError(error));
    // The details are in English and do not name the field, but each one starts by it.
    const wrongUrl = error.details.some((detail) => detail.startsWith("The address"));
    const wrongName = !wrongUrl || error.details.some((detail) => detail.startsWith("The name"));
    setProblems({ name: wrongName ? NAME_RULE : null, url: wrongUrl ? "AuthCenter no acepta esta dirección. Revisa que esté bien escrita." : null });
    (wrongName ? nameInput : urlInput).current?.focus();
  }

  return (
    <form className="settings-panel" aria-label="Nueva aplicación" noValidate onSubmit={(event) => void submit(event)}>
      <Field label="Nombre de la aplicación" help={problems.name ? undefined : "Lo verá la gente al entrar."} error={problems.name ?? undefined}>
        <input ref={nameInput} value={name} maxLength={120} autoComplete="off" readOnly={sending} aria-invalid={Boolean(problems.name)} onChange={(event) => setName(event.target.value)} />
      </Field>
      <fieldset className="check-group panel-options">
        <legend>Tipo de aplicación</legend>
        {(["Web", "Browser"] as const).map((option) => (
          <label className="permission-option" key={option}>
            <input ref={option === "Web" ? typeInput : undefined} type="radio" name="type" checked={type === option} aria-describedby={problems.type ? typeProblemId : undefined} onChange={() => { if (sending) return; setType(option); setProblems({ ...problems, type: null }); }} />
            <span><strong>{typeLabel(option)}</strong><small>{TYPES[option]}</small></span>
          </label>
        ))}
        {problems.type ? <p className="field-error panel-field-error" id={typeProblemId}>{problems.type}</p> : <p className="field-help panel-field-help">No se puede cambiar después.</p>}
      </fieldset>
      <Field label="Dirección de la aplicación" help={problems.url ? undefined : urlHelp(type)} error={problems.url ?? undefined}>
        <input ref={urlInput} type="url" value={url} autoComplete="off" spellCheck={false} readOnly={sending} aria-invalid={Boolean(problems.url)} onChange={(event) => setUrl(event.target.value)} />
      </Field>
      {failure || refusal ? <div className="alert alert--error panel-notice" role="alert">{failure || refusal}</div> : null}
      <div className="form-footer"><Link className="button button--secondary" to={home}>Cancelar</Link><button className="button" disabled={sending}>{sending ? "Creando…" : "Crear aplicación"}</button></div>
      <ConfirmDialog
        open={asking} title="¿Salir mientras se crea la aplicación?" confirmLabel="Salir" cancelLabel="Esperar" dangerous
        detail={type === "Browser" ? "Puede que se cree igualmente. Si es así, la verás en la lista." : "Puede que se cree igualmente, pero no verás su secreto: tendrías que cambiarlo por otro."}
        onConfirm={leave} onCancel={stay}
      />
    </form>
  );
}

function madeOf({ name, type, known }: Sent, { applications }: OrganizationApplicationList): OrganizationApplicationSummary | undefined {
  return applications.find((application) => !known.has(application.id) && application.name === name && application.type === type);
}

function Running({ sent, onRestore }: { sent: Sent; onRestore: (sent: Sent) => void }) {
  return (
    <>
      <p>«{sent.name}» todavía puede estar creándose. Para no crear dos, espera un momento y vuelve a enviar sus mismos datos.</p>
      <p><button className="button button--small button--secondary" type="button" onClick={() => onRestore(sent)}>Volver a poner sus datos</button></p>
    </>
  );
}

function Made({ application, home }: { application: OrganizationApplicationSummary; home: string }) {
  return (
    <>
      «{application.name}» sí se creó. {application.type === "Web" ? "Su secreto no nos llegó: ábrela y cámbialo por uno nuevo. " : ""}
      <Link to={`${home}/aplicaciones/${application.id}`}>Abrir «{application.name}»</Link>. Si además quieres otra, pulsa «Crear aplicación».
    </>
  );
}
