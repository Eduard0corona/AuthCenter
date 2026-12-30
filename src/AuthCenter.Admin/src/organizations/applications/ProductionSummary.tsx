import { type ReactNode, type RefObject, useEffect, useId, useRef } from "react";
import { Link } from "react-router-dom";
import type { OrganizationApplication } from "../../api/types";
import { useOrganization } from "../useOrganization";
import { entryText, waysIn } from "./access";

interface ProductionSummaryProps {
  application: OrganizationApplication;
  /** In a dialog, which shows this first. */
  focusRef?: RefObject<HTMLDivElement | null>;
  /** While it is going, nobody leaves without knowing how it went. */
  sending?: boolean;
}

/** What goes to production besides the addresses, which is chosen in other pages: there is no way back from it. */
export function ProductionSummary({ application, focusRef, sending = false }: ProductionSummaryProps) {
  const { organization } = useOrganization();
  const title = useId();
  const { access, appearance: { name, primaryColor, backgroundColor, logoUrl, supportUrl, privacyUrl, termsUrl } } = application;
  const base = `/${organization.id}/aplicaciones/${application.id}`;
  return (
    <div className="panel-going panel-focus" role="group" aria-labelledby={title} ref={focusRef} tabIndex={-1}>
      <p id={title}>Así pasará a producción</p>
      <dl className="panel-values">
        <Row label="Quién entra">{entryText(access)}</Row>
        <Row label="Con qué entran">{waysIn(access)}{access.requireMfa ? ", y un segundo factor" : ""}</Row>
        <Row label="Nombre"><bdi>{name}</bdi></Row>
        <Row label="Colores"><Swatch color={primaryColor} /> en los botones y <Swatch color={backgroundColor} /> en el fondo</Row>
        <Row label="Logo">{logoUrl ?? "Ninguno"}</Row>
        <Row label="Página de ayuda">{supportUrl ?? "Ninguna"}</Row>
        <Row label="Página de privacidad">{privacyUrl ?? "Ninguna"}</Row>
        <Row label="Página de términos">{termsUrl ?? "Ninguna"}</Row>
      </dl>
      <div className="button-group">
        {[["acceso", "Cambiar el acceso"], ["apariencia", "Cambiar la apariencia"]].map(([page, label]) => (
          <Link key={page} to={`${base}/${page}`} aria-disabled={sending} onClick={(event) => { if (sending) event.preventDefault(); }}>{label}</Link>
        ))}
      </div>
    </div>
  );
}

function Row({ label, children }: { label: string; children: ReactNode }) {
  return <div><dt>{label}</dt><dd>{children}</dd></div>;
}

/** The colour and its code. The policy of the page admits no styles written in the document. */
function Swatch({ color }: { color: string }) {
  const square = useRef<HTMLSpanElement>(null);
  useEffect(() => square.current?.style.setProperty("background-color", color), [color]);
  return <><span className="panel-swatch" ref={square} aria-hidden="true" />{color}</>;
}
