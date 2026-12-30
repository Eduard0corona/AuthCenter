import { useEffect, useRef, useState } from "react";
import { Link } from "react-router-dom";
import type { OrganizationApplication } from "../../api/types";
import { unproven } from "../domains/domains";
import { useDomainList } from "../domains/useDomains";
import { IdentityDialog } from "../IdentityDialog";
import { useOrganization } from "../useOrganization";
import { addressPlace } from "./appearance";
import { describePromotionError } from "./applications";
import { productionReason } from "./connection";
import { ProductionSummary } from "./ProductionSummary";
import { useApplicationChanges, useGone, useOpenApplication } from "./useApplications";

/** What a refusal to go to production speaks of. */
const situationOf = ({ productionProblems, isActive }: OrganizationApplication) => JSON.stringify([productionProblems, isActive]);

/** What an application in testing is missing to go to production, and going there; then, that it went. */
export function ProductionSection() {
  // What would go to production is what is stored.
  const { organization, canManage, application, unsaved } = useOpenApplication();
  const { change, latest, reread, refusal, clearRefusal } = useApplicationChanges(application.id, describePromotionError);
  const gone = useGone();
  /** As it is shown with the question: the page behind the dialog may be read again, and nobody has seen that one. */
  const [asked, setAsked] = useState<OrganizationApplication | null>(null);
  const summary = useRef<HTMLDivElement>(null);
  const [sent, setSent] = useState(false);
  const [sending, setSending] = useState(false);
  const situation = situationOf(application);
  const [seen, setSeen] = useState(situation);
  const [refusedIn, setRefusedIn] = useState("");
  // A refusal goes with its cause. The page may show the situation that caused it a moment after the refusal.
  if (situation !== seen) {
    setSeen(situation);
    if (refusal && situation !== refusedIn) clearRefusal();
  }
  const result = useRef<HTMLParagraphElement>(null);
  const { inTesting, isActive, productionProblems: problems } = application;
  const promoted = !inTesting && (sent || asked !== null);
  // The button is gone, or may be.
  useEffect(() => { if (promoted || refusal) result.current?.focus(); }, [promoted, refusal]);

  async function promote({ connectionVersion, version }: OrganizationApplication, proofToken: string): Promise<void> {
    // There is no way back: not for whoever left while their password was being checked.
    if (gone.current) return;
    setSent(true);
    setSending(true);
    const promotedNow = await change("/promote", { method: "POST", headers: { "X-AuthCenter-Reauthentication": proofToken }, body: JSON.stringify({ connectionVersion, version }) }).finally(() => setSending(false));
    if (!promotedNow) setRefusedIn(situationOf(latest() ?? application));
    setAsked(null);
  }

  function cancel(): void {
    setAsked(null);
    // The answer may be what was lost.
    if (sent) void reread();
  }

  if (promoted) return <p className="alert alert--success panel-notice panel-focus" role="status" ref={result} tabIndex={-1}>{application.name} ya está en producción. No hay límite de personas ni aviso a quien entra.</p>;
  if (!inTesting) return null;
  const domainMissing = problems.some((problem) => problem.reason === "DomainNotVerified");
  return (
    <section className="settings-panel" aria-labelledby="production-title">
      <div>
        <h2 className="panel-form-title" id="production-title">Pasar a producción</h2>
        <p className="panel-text">En pruebas entran hasta {application.maxPeopleInTesting} personas y se avisa a quien entra de que es una prueba. En producción no hay límite ni aviso{application.appearance.logoUrl ? ", y se ve su logo" : ""}.</p>
      </div>
      {refusal ? <p className="alert alert--error panel-notice panel-focus" role="alert" ref={result} tabIndex={-1}>{refusal}</p> : null}
      {refusal ? <ProductionSummary application={application} /> : null}
      {problems.length ? (
        <div>
          <p className="panel-text">Antes hay que arreglar estas direcciones:</p>
          <ul className="panel-missing">
            {problems.map((problem) => <li key={problem.address}><code>{problem.address}</code><Place application={application} address={problem.address} />: {productionReason(problem)}</li>)}
          </ul>
        </div>
      ) : <p className="panel-text">Todas sus direcciones usan https y están en un dominio comprobado.{isActive ? "" : " Reactívala antes de pasarla a producción."}</p>}
      {canManage && domainMissing ? (
        <div className="form-footer">
          <AppearanceLink application={application} addresses={problems.map(({ address }) => address)} />
          <Link className="button button--secondary" to={`/${organization.id}/dominios`}>Ir a Dominios</Link>
        </div>
      ) : null}
      {canManage && isActive && !problems.length ? (
        <div className="form-footer panel-beside">
          {unsaved ? <p className="panel-text" id="production-unsaved">Guarda antes las direcciones.</p> : null}
          <button className="button" type="button" disabled={unsaved} aria-describedby={unsaved ? "production-unsaved" : undefined} onClick={() => setAsked(application)}>Pasar a producción</button>
        </div>
      ) : null}
      {asked !== null ? (
        <IdentityDialog
          purpose="organization.application.promote" title={`Pasar ${asked.name} a producción`} confirmLabel="Pasar a producción"
          detail="Cualquiera que pueda entrar entrará sin límite de personas. No se puede volver a pruebas; para trabajar en tu equipo, crea otra aplicación."
          initialFocus={summary} onCancel={cancel} onProof={(proofToken) => promote(asked, proofToken)}
        ><ProductionSummary application={asked} focusRef={summary} sending={sending} /></IdentityDialog>
      ) : null}
    </section>
  );
}

/** Which address it is, of one that is not in «Direcciones». */
function Place({ application, address }: { application: OrganizationApplication; address: string }) {
  const { page, field } = addressPlace(application, address);
  return field ? ` (${field}, en «${page}»)` : null;
}

/** To where they are changed, when some of them is there. */
function AppearanceLink({ application, addresses }: { application: OrganizationApplication; addresses: string[] }) {
  const { organization } = useOrganization();
  return addresses.some((address) => addressPlace(application, address).field)
    ? <Link className="button button--small button--secondary" to={`/${organization.id}/aplicaciones/${application.id}/apariencia`}>Ir a Apariencia</Link>
    : null;
}

const names = new Intl.ListFormat("es", { type: "conjunction" });

/** Above an application in production that has addresses out of the proven domains. */
export function UnprovenNotice({ application }: { application: OrganizationApplication }) {
  const { organization, canManage } = useOrganization();
  const list = useDomainList();
  // Without the list, nobody can say that a domain was lost.
  if (list.isPending) return null;
  const { lost, uncovered } = unproven(application.productionProblems, list.data?.domains ?? []);
  const [several, them] = lost.length > 1 ? [`Los dominios ${names.format(lost)} dejaron de estar comprobados.`, "esos dominios"] : [`El dominio ${lost[0]} dejó de estar comprobado.`, "ese dominio"];
  return (
    <div className="alert alert--warning save-error panel-closed">
      <div className="panel-unproven">
        {lost.length ? <p><strong>{several}</strong> La aplicación sigue igual que antes, pero no puedes añadirle direcciones de {them}.</p> : null}
        {uncovered.length ? (
          <div>
            <p>{uncovered.length > 1 ? "Estas direcciones no están en un dominio comprobado: quítalas o comprueba sus dominios." : "Esta dirección no está en un dominio comprobado: quítala o comprueba su dominio."}</p>
            <ul className="panel-missing">{uncovered.map((address) => <li key={address}><code>{address}</code><Place application={application} address={address} /></li>)}</ul>
          </div>
        ) : null}
      </div>
      {canManage ? <AppearanceLink application={application} addresses={uncovered} /> : null}
      {canManage ? <Link className="button button--small button--secondary" to={`/${organization.id}/dominios`}>Ir a Dominios</Link> : null}
    </div>
  );
}
