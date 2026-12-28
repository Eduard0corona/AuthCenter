import { type ReactNode, useRef, useState } from "react";
import type { OrganizationApplication } from "../../api/types";
import { type Copied, type CopyableProps, CopyButton, Value } from "../Copyable";
import { browserCode, DOTNET_PROGRAM, dotnetSettings } from "./connection";

/** How to connect the application, with its own values. */
export function Instructions({ application }: { application: OrganizationApplication }) {
  const [copied, setCopied] = useState<Copied>(null);
  // Without a configured address, it is the one this panel was opened at.
  const authority = application.authority ?? window.location.origin;
  const web = application.type === "Web";
  const copyable = { copied, onCopied: setCopied };
  return (
    <section className="settings-panel" aria-labelledby="instructions-title">
      <div>
        <h2 className="panel-form-title" id="instructions-title">Conecta tu aplicación</h2>
        <p className="panel-text">Estos son los datos que tu código necesita{web ? ", además del secreto" : ""}.</p>
      </div>
      <dl className="panel-values">
        <Value label="Identificador" technicalName="Client ID" text={application.clientId} {...copyable} />
        <Value label="Dirección de AuthCenter" technicalName="Authority" text={authority} {...copyable} />
        <Value label="Datos que pide" technicalName="Scopes" text={application.scopes.join(" ")} {...copyable} />
      </dl>
      {web ? (
        <ol className="panel-steps">
          <Step title="Instala el paquete">Es para ASP.NET Core. Sigue los dos primeros pasos de <Developers part="dotnet" />.</Step>
          <Step title="Configúralo"><Code label="appsettings.json" text={dotnetSettings(application, authority)} {...copyable} /></Step>
          <Step title="Guarda el secreto aparte">
            {application.inTesting ? (
              <>
                <p>Nunca en el código. En tu equipo, con estos comandos y tu secreto en lugar de <code>&lt;tu-secreto&gt;</code>; en producción, en el almacén de secretos de tu servidor.</p>
                <Code label="Comandos del secreto" text={'dotnet user-secrets init\ndotnet user-secrets set "AuthCenter:ClientSecret" "<tu-secreto>"'} {...copyable} />
              </>
            ) : <p>Nunca en el código, sino en el almacén de secretos de tu servidor, con el nombre <code>AuthCenter:ClientSecret</code>, o <code>AuthCenter__ClientSecret</code> si es una variable de entorno.</p>}
          </Step>
          <Step title="Conéctalo">
            <Code label="Program.cs" text={DOTNET_PROGRAM} {...copyable} />
            <p>Si tu proyecto ya tiene un <code>Program.cs</code>, añádele sólo el <code>using</code>, <code>AddAuthCenterBff</code> antes de <code>Build()</code> y, después, las tres líneas de <code>UseAuthentication</code>, <code>UseAuthorization</code> y <code>MapAuthCenterBff</code>.</p>
            <p>Para entrar, lleva a la gente a <code>/auth/login</code>. Para salir, llévala al <code>logoutUrl</code> que entrega <code>/auth/session</code>.</p>
          </Step>
          <Step title="Arráncalo con HTTPS">
            {application.inTesting
              ? <>En tu equipo, con <code>dotnet run --launch-profile https</code>: con <code>http://</code> no se puede entrar. Si arranca en otra dirección que la registrada, añade las suyas en «Direcciones»: cambia sólo el principio de las que ya están.</>
              : <>Con <code>http://</code> no se puede entrar. Para trabajar en tu equipo, crea otra aplicación: en producción no valen las direcciones de localhost.</>}
          </Step>
        </ol>
      ) : (
        <ol className="panel-steps">
          <Step title="Instala el paquete">Sigue los dos primeros pasos de <Developers part="typescript" />.</Step>
          <Step title="Entra y sal"><Code label="Código de tu página" text={browserCode(application, authority)} {...copyable} /></Step>
        </ol>
      )}
      {web ? (
        <div>
          <h3 className="panel-form-title">¿Usas otro lenguaje, como PHP o Node.js?</h3>
          <p className="panel-text">Su biblioteca de OpenID Connect necesita los tres datos de arriba, el secreto, tu dirección de regreso, que tiene que estar en «Direcciones», y esta dirección, de la que lee todo lo demás:</p>
          <dl className="panel-values"><Value label="Dirección de descubrimiento" technicalName="Discovery" text={`${authority}/.well-known/openid-configuration`} {...copyable} /></dl>
        </div>
      ) : <p className="muted panel-text">¿Usas otra biblioteca de OpenID Connect? Configúrala con los datos de arriba.</p>}
    </section>
  );
}

function Developers({ part }: { part: string }) {
  return <a href={`/desarrolladores#${part}`} target="_blank" rel="noopener noreferrer">Desarrolladores<span className="sr-only"> (se abre en otra pestaña)</span></a>;
}

function Step({ title, children }: { title: string; children: ReactNode }) {
  return <li><h3>{title}</h3>{children}</li>;
}

function Code({ label, text, ...copyable }: CopyableProps) {
  const value = useRef<HTMLPreElement>(null);
  return (
    <div className="panel-code">
      <div className="panel-copyable"><code>{label}</code><CopyButton label={label} value={value} {...copyable} /></div>
      <pre className="mono code-block" tabIndex={0} aria-label={label} ref={value}>{text}</pre>
    </div>
  );
}
