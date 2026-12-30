import { useEffect, useRef } from "react";
import { Icon } from "../../components/Icon";
import type { ApplicationAccess } from "../../api/types";
import type { AppearanceValues } from "./appearance";

export type LogoState = "loading" | "shown" | "failed" | "huge";

/** The page shows it in a square of 44 pixels: more than this only makes people wait. */
const HUGE = 2000;

interface SignInPreviewProps {
  /** Colours that are whole: the page has them as they are. */
  primary: string;
  background: string;
  values: AppearanceValues;
  /** The address to load, once it stopped being written; empty when there is none. */
  logo: string;
  logoState: LogoState;
  onLogo: (state: LogoState) => void;
  access: ApplicationAccess;
  /** What people see now is not this yet. */
  inTesting: boolean;
}

/** How the hosted page looks with what is written (login.html and app.css): only to look at, everything in it is in the form. */
export function SignInPreview({ primary, background, values, logo, logoState, onLogo, access: { entry, allowPassword, allowEmailLink }, inTesting }: SignInPreviewProps) {
  const page = useRef<HTMLDivElement>(null);
  // The policy of the panel's page admits no styles written in the document.
  useEffect(() => {
    page.current?.style.setProperty("--preview-primary", primary);
    page.current?.style.setProperty("--preview-background", background);
  }, [primary, background]);
  const links = [[values.privacyUrl, "Privacidad"], [values.termsUrl, "Términos"], [values.supportUrl, "Soporte"]].filter(([address]) => address?.trim()).map(([, label]) => label!);
  const isShown = logoState === "shown" || logoState === "huge";
  return (
    <figure className="panel-preview">
      <figcaption>
        {inTesting ? <>Así se verá en producción <small>Mientras esté en pruebas, sale el escudo en lugar del logo y un aviso de que es una prueba.</small></> : "Así se verá al entrar"}
      </figcaption>
      <div className="panel-preview__page" ref={page} aria-hidden="true">
        <div className="panel-preview__brand">
          {logo ? (
            <img
              key={logo} src={logo} alt="" referrerPolicy="no-referrer" hidden={!isShown} onError={() => onLogo("failed")}
              onLoad={({ currentTarget: { naturalWidth, naturalHeight } }) => onLogo(Math.max(naturalWidth, naturalHeight) > HUGE ? "huge" : "shown")}
            />
          ) : null}
          {logo && isShown ? null : <span className="panel-preview__mark"><Icon name="shield" /></span>}
          <span><strong>{values.name.trim() || "Tu aplicación"}</strong><small>Identidad segura para tus aplicaciones</small></span>
        </div>
        <p className="panel-preview__title">Inicia sesión</p>
        <p className="panel-preview__note">Usa tu cuenta de AuthCenter.</p>
        <span className="panel-preview__label">Correo electrónico</span>
        <span className="panel-preview__input" />
        {allowPassword ? <><span className="panel-preview__label">Contraseña</span><span className="panel-preview__input" /></> : null}
        <span className="panel-preview__button">Continuar</span>
        <p className="panel-preview__row">
          {allowPassword ? <span className="panel-preview__link">¿Olvidaste tu contraseña?</span> : null}
          {allowEmailLink ? <span className="panel-preview__link">Envíame un enlace de acceso</span> : null}
        </p>
        <span className="panel-preview__passkey">Usar una passkey</span>
        {entry === "Open" && allowPassword ? <p className="panel-preview__note panel-preview__register">¿No tienes cuenta? <span className="panel-preview__link">Crear cuenta</span></p> : null}
        {links.length ? <p className="panel-preview__links">{links.map((label) => <span key={label}>{label}</span>)}</p> : null}
      </div>
    </figure>
  );
}
