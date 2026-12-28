import { type FormEvent, useEffect, useRef, useState } from "react";
import { Link } from "react-router-dom";
import { ApiError } from "../../api/client";
import type { OrganizationDomain, OrganizationDomainState } from "../../api/types";
import { ConfirmDialog } from "../../components/ConfirmDialog";
import { Field } from "../../components/Field";
import { PageHeader } from "../../components/PageHeader";
import { PageState } from "../../components/PageState";
import { useDebouncedValue } from "../../hooks/useDebouncedValue";
import { type Copied, Value } from "../Copyable";
import { LoadError } from "../LoadError";
import { useMembershipLoss, useOrganization } from "../useOrganization";
import { deadline, describeDomainError, domainPreview, longDate, providerNames, provenText, readDomain, rightRecordName } from "./domains";
import { type DomainChanges, useDomainChanges, useDomainList } from "./useDomains";

/** The address of the public pages. */
const CONTACT = "hola@eduardocorona.org";

/** Whether its record has to be created or put back. */
const isMissing = ({ state, failedChecks }: OrganizationDomain) => state !== "Verified" || failedChecks > 0;

/** The domain that the form brought, which may have been there. */
interface Arrival { id: string; already: boolean }

export default function DomainsPage() {
  const { canManage } = useOrganization();
  const list = useDomainList();
  const lost = useMembershipLoss(list.error);
  const changes = useDomainChanges();
  const [form, setForm] = useState<"unopened" | "open" | "cancelled">("unopened");
  const [arrived, setArrived] = useState<Arrival | null>(null);
  const [removed, setRemoved] = useState("");
  const openForm = useRef<HTMLButtonElement>(null);
  const refusal = useRef<HTMLParagraphElement>(null);
  const feedback = useRef<HTMLParagraphElement>(null);
  useEffect(() => { if (form === "cancelled") openForm.current?.focus(); }, [form]);
  // The domain they speak of may be gone, with the button that had the focus.
  useEffect(() => { if (changes.refusal) refusal.current?.focus(); }, [changes.refusal]);
  useEffect(() => { if (removed) feedback.current?.focus(); }, [removed]);

  if (list.isPending || lost) return <PageState title="Cargando los dominios" busy />;
  if (!list.data) return <LoadError title="No pudimos cargar los dominios" error={list.error} onRetry={() => void list.refetch()} />;

  const { domains, canAdd } = list.data;
  const mayAdd = canManage && canAdd;
  const missing = domains.filter(isMissing).length;

  function show(arrival: Arrival): void {
    setForm("unopened");
    setRemoved("");
    setArrived(arrival);
  }

  return (
    <>
      <PageHeader
        title="Dominios" description="Demuestra cuáles son tuyos para pasar tus aplicaciones a producción."
        actions={mayAdd && domains.length && form !== "open" ? <button ref={openForm} className="button button--secondary" type="button" onClick={() => setForm("open")}>Añadir dominio</button> : null}
      />
      {changes.refusal ? <p className="alert alert--error panel-focus" role="alert" ref={refusal} tabIndex={-1}>{changes.refusal}</p> : null}
      {removed ? <p className="alert alert--success panel-focus" role="status" ref={feedback} tabIndex={-1}>Quitaste {removed}.</p> : null}
      {canManage && !canAdd ? <p className="alert alert--info">La empresa ya tiene el máximo de dominios ({domains.length}). Para añadir otro, quita antes uno que no uses.</p> : null}
      {mayAdd && (form === "open" || !domains.length) ? <DomainForm changes={changes} onAdded={show} {...(domains.length ? { onCancel: () => setForm("cancelled") } : {})} /> : null}
      {domains.length ? (
        <ul className="panel-list" aria-label="Dominios">
          {domains.map((domain) => (
            <DomainCard
              key={domain.id} domain={domain} changes={changes} alone={missing === 1} arrival={arrived?.id === domain.id ? arrived : null}
              onRemoving={() => setRemoved("")} onRemoved={() => setRemoved(domain.name)}
            />
          ))}
        </ul>
      ) : mayAdd ? null : (
        <div className="panel-empty">
          <strong>Todavía no hay dominios</strong>
          <p>Aquí verás los que la empresa añada y si ya demostró que son suyos.</p>
        </div>
      )}
    </>
  );
}

interface DomainFormProps {
  changes: DomainChanges;
  onAdded: (arrival: Arrival) => void;
  /** Only when there is a list to go back to. */
  onCancel?: () => void;
}

function DomainForm({ changes, onAdded, onCancel }: DomainFormProps) {
  const input = useRef<HTMLInputElement>(null);
  const [typed, setTyped] = useState("");
  const [problem, setProblem] = useState("");
  const [failure, setFailure] = useState("");
  const [sending, setSending] = useState(false);
  const opened = Boolean(onCancel);
  const preview = domainPreview(typed);
  const settled = useDebouncedValue(preview, 1000);
  useEffect(() => { if (opened) input.current?.focus(); }, [opened]);

  function explain(text: string): void {
    setProblem(text);
    input.current?.focus();
  }

  async function submit(event: FormEvent): Promise<void> {
    event.preventDefault();
    if (sending) return;
    setFailure("");
    const read = readDomain(typed);
    if ("problem" in read) return explain(read.problem);
    setSending(true);
    try {
      const arrival = await changes.add(read.name);
      if (arrival) onAdded(arrival);
    } catch (error) {
      if (error instanceof ApiError && error.code === "VALIDATION_FAILED") explain(describeDomainError(error));
      else setFailure(describeDomainError(error));
    } finally {
      setSending(false);
    }
  }

  return (
    <form className="settings-panel panel-domain-form" aria-label="Añadir dominio" noValidate onSubmit={(event) => void submit(event)}>
      <div>
        <Field label="Dominio" error={problem || undefined} help={problem ? undefined : "Uno tuyo, como acme.com: sirve para todos sus subdominios. No vale el que te presta una plataforma, como azurewebsites.net."}>
          <input ref={input} value={typed} inputMode="url" autoCapitalize="none" autoComplete="off" spellCheck={false} readOnly={sending} aria-invalid={Boolean(problem)} onChange={(event) => { setTyped(event.target.value); setProblem(""); }} />
        </Field>
        {preview ? <p className="panel-domain-preview" aria-hidden="true">{preview}</p> : null}
        {/* Not at every key press. */}
        <p className="sr-only" role="status">{settled}</p>
      </div>
      {failure ? <p className="alert alert--error panel-notice" role="alert">{failure}</p> : null}
      <div className="form-footer">
        {onCancel ? <button className="button button--secondary" type="button" disabled={sending} onClick={onCancel}>Cancelar</button> : null}
        <button className="button" disabled={sending}>{sending ? "Añadiendo…" : "Añadir dominio"}</button>
      </div>
    </form>
  );
}

interface DomainCardProps {
  domain: OrganizationDomain;
  changes: DomainChanges;
  /** The only one whose record is missing: its steps are what comes next. */
  alone: boolean;
  arrival: Arrival | null;
  onRemoving: () => void;
  onRemoved: () => void;
}

function DomainCard({ domain, changes, alone, arrival, onRemoving, onRemoved }: DomainCardProps) {
  const { organization, canManage } = useOrganization();
  const title = useRef<HTMLHeadingElement>(null);
  const steps = useRef<HTMLDetailsElement>(null);
  const success = useRef<HTMLParagraphElement>(null);
  // Only to begin with: another domain does not close what somebody is reading.
  const [startsOpen] = useState(alone);
  const [checking, setChecking] = useState(false);
  const [removing, setRemoving] = useState<"asked" | "sent" | null>(null);
  const [outcome, setOutcome] = useState<{ foundFrom: OrganizationDomainState } | { checking: boolean; error: unknown; at: number } | null>(null);
  const missing = isMissing(domain);
  const found = outcome && "foundFrom" in outcome && !missing ? outcome.foundFrom : null;
  // What a check said goes with what it was about: somebody else may have proven the domain since.
  const failed = outcome && "error" in outcome && (missing || !outcome.checking) ? outcome : null;
  // Among several that wait for their record, those that need somebody now.
  const prominent = alone || arrival !== null || domain.state !== "Pending";
  const whom = <span className="sr-only"> {domain.name}</span>;

  useEffect(() => {
    if (!arrival) return;
    if (steps.current) steps.current.open = true;
    title.current?.focus();
  }, [arrival]);
  // The button is gone. Whoever went on with something else keeps their place.
  useEffect(() => { if (found && document.activeElement === document.body) success.current?.focus(); }, [found]);

  function showSteps(): void {
    if (!steps.current) return;
    steps.current.open = true;
    steps.current.querySelector("summary")?.focus();
  }

  async function check(): Promise<void> {
    if (checking) return;
    // What the last one said stays meanwhile: without it, the page would move under a second click.
    setChecking(true);
    try {
      setOutcome(await changes.check(domain) ? { foundFrom: domain.state } : null);
    } catch (error) {
      setOutcome({ checking: true, error, at: Date.now() });
    } finally {
      setChecking(false);
    }
  }

  async function remove(): Promise<void> {
    setRemoving("sent");
    setOutcome(null);
    onRemoving();
    try {
      if (await changes.remove(domain)) onRemoved();
    } catch (error) {
      setOutcome({ checking: false, error, at: Date.now() });
    } finally {
      setRemoving(null);
    }
  }

  return (
    <li className="settings-panel">
      <div className="panel-domain__heading">
        <div><h2 className="panel-form-title panel-focus" ref={title} tabIndex={-1}>{domain.name}</h2><StateBadge domain={domain} /></div>
        {canManage ? <button className="button button--small button--danger-quiet" type="button" onClick={() => setRemoving("asked")}>Quitar{whom}</button> : null}
      </div>
      <Situation domain={domain} />
      {missing ? <Steps domain={domain} canCheck={canManage} startsOpen={startsOpen} details={steps} /> : null}
      {canManage && missing ? (
        // What it says goes beside it or below: it does not move under a second click. Not disabled, which would lose the focus during the seconds that it takes.
        <div className="form-footer panel-beside">
          {checking ? <p className="panel-text" role="status">Buscando el registro en internet. Puede tardar unos segundos.</p> : null}
          <button className={`button ${prominent ? "" : "button--secondary"}`} type="button" aria-disabled={checking} onClick={() => void check()}>{checking ? "Comprobando…" : "Comprobar"}{whom}</button>
        </div>
      ) : null}
      {failed ? <Failure key={failed.at} error={failed.error} domain={domain} onShowSteps={showSteps} /> : null}
      {found ? (
        <p className="alert alert--success panel-notice panel-focus" role="status" ref={success} tabIndex={-1}>
          {provenText(domain.name, found)} Deja puesto el registro: AuthCenter lo busca cada semana.{found === "Pending" ? <> <Link to={`/${organization.id}`}>Ver las aplicaciones</Link></> : null}
        </p>
      ) : arrival?.already && !outcome && !checking ? <p className="panel-text" role="status">Ya estaba en la lista.</p> : null}
      <ConfirmDialog
        open={removing !== null} busy={removing === "sent"} title={`Quitar ${domain.name}`} confirmLabel="Quitar" dangerous onConfirm={() => void remove()} onCancel={() => setRemoving(null)}
        detail="Dejará de servir para pasar aplicaciones a producción y para añadirles direcciones. Si después lo añades otra vez, el registro tendrá otro valor y habrá que volver a comprobarlo."
      />
    </li>
  );
}

function StateBadge({ domain }: { domain: OrganizationDomain }) {
  if (domain.state === "Pending") return <span className="status-badge status-badge--inactive">Sin comprobar</span>;
  if (domain.state === "Lost") return <span className="status-badge status-badge--warning">Ya no está comprobado</span>;
  return isMissing(domain) ? <span className="status-badge status-badge--warning">Por revisar</span> : <span className="status-badge status-badge--active">Comprobado</span>;
}

function Situation({ domain }: { domain: OrganizationDomain }) {
  if (domain.state === "Lost")
    return <p className="alert alert--warning panel-notice">Dejó de estar comprobado el {longDate(domain.lostAt!)}. Tus aplicaciones siguen funcionando, pero no puedes añadirles direcciones de este dominio.</p>;
  if (domain.state === "Pending" || !isMissing(domain)) return null;
  const until = deadline(domain);
  return <p className="alert alert--warning panel-notice">No encontramos el registro en la última revisión.{until ? ` Vuelve a ponerlo ${until} o dejará de estar comprobado.` : ""}</p>;
}

interface StepsProps {
  domain: OrganizationDomain;
  canCheck: boolean;
  startsOpen: boolean;
  details: { current: HTMLDetailsElement | null };
}

/** For whoever has never touched a DNS, at any provider. */
function Steps({ domain, canCheck, startsOpen, details }: StepsProps) {
  const [copied, setCopied] = useState<Copied>(null);
  const names = providerNames(domain);
  const copyable = { copied, onCopied: setCopied };
  return (
    <details className="panel-guide" open={startsOpen} ref={details}>
      <summary>{domain.state === "Pending" ? "Cómo comprobarlo" : "Cómo volver a poner el registro"}</summary>
      <p className="panel-text">Un registro es una línea en la configuración del dominio. Sólo quien lo administra puede ponerla: así demuestras que es tuyo. No cambia tu web ni tu correo.</p>
      <ol className="panel-steps">
        <li><h3>Abre la configuración del dominio</h3><p>Entra donde compraste o administras el dominio y busca «DNS», «Zona DNS» o «Registros».</p></li>
        <li>
          <h3>Crea un registro con estos datos</h3>
          <dl className="panel-values"><div><dt>Tipo <small className="panel-technical">Type</small></dt><dd><code>TXT</code></dd></div></dl>
          <div className="panel-names">
            <p><strong>El nombre se escribe de una de estas formas, según tu proveedor.</strong> Mira los registros que ya tienes: si se llaman «@» o «www», sin tu dominio detrás, usa el corto; si lo llevan detrás, usa el completo. Si dudas, usa el completo: al comprobarlo te diremos si hay que acortarlo.</p>
            <dl className="panel-values">
              {names.map(({ managed, short }) => <Value key={managed} label={names.length > 1 ? `Nombre corto, si ahí administras ${managed}` : "Nombre corto"} technicalName="Name, Host" text={short} {...copyable} />)}
              <Value label="Nombre completo" technicalName="Name, Host" text={domain.recordName} {...copyable} />
            </dl>
          </div>
          <dl className="panel-values"><Value label="Valor" technicalName="Value, Content" text={domain.recordValue} {...copyable} /></dl>
          <p>Si te piden algo más, como el TTL, deja lo que viene puesto.</p>
        </li>
        <li>
          <h3>Compruébalo</h3>
          <p>{canCheck ? "Vuelve aquí y pulsa «Comprobar»." : "Después, quien administra la empresa podrá comprobarlo aquí."} El registro puede tardar en verse, a veces unas horas. No lo borres nunca: AuthCenter lo busca cada semana.</p>
        </li>
      </ol>
    </details>
  );
}

/** What went wrong with it, and what can be done about it. */
function Failure({ error, domain, onShowSteps }: { error: unknown; domain: OrganizationDomain; onShowSteps: () => void }) {
  const [copied, setCopied] = useState<Copied>(null);
  const code = error instanceof ApiError ? error.code : null;
  const right = rightRecordName(error);
  return (
    <div className="alert alert--error panel-notice panel-failure">
      <div role="alert">
        <p>
          {describeDomainError(error)}
          {code === "DOMAIN_UNAVAILABLE" ? <> <a href={`mailto:${CONTACT}?subject=${encodeURIComponent(`Comprobar el dominio ${domain.name}`)}`}>{CONTACT}</a></> : null}
        </p>
        {code === "DOMAIN_RECORD_NOT_FOUND" ? <p>Si ya pasaron unas horas, revisa que el nombre y el valor sean exactamente estos.</p> : null}
        {right ? <p>El nombre tiene que quedar así:</p> : null}
      </div>
      {code === "DOMAIN_RECORD_NOT_FOUND" ? <button className="button button--small button--secondary" type="button" onClick={onShowSteps}>Ver el nombre y el valor</button> : null}
      {right ? (
        <>
          <dl className="panel-values"><Value label="Nombre" technicalName="Name, Host" text={right} copied={copied} onCopied={setCopied} /></dl>
          <p>Si ya lo cambiaste, espera: el cambio puede tardar unas horas en verse.</p>
        </>
      ) : null}
    </div>
  );
}
