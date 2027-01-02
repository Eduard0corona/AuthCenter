# Acciones del propietario

Procedimientos para los puntos de `REMEDIACION-INTEGRACION-FEDERACION.md` marcados `[P]`: dependen
de cuentas, permisos o decisiones que el código no puede tomar (GitHub, Azure, datos reales,
licencia). Cada uno dice qué hacer, dónde y cómo comprobar que quedó hecho. Registra en el ticket
de cambio quién lo hizo y cuándo (UTC); nunca pegues secretos, cadenas de conexión ni tokens.

| Punto | Acción | Requiere |
|---|---|---|
| OPS-01 | Reactivar la ejecución de GitHub Actions (hecho el 2026-09-26) | Administrador de la organización / facturación |
| OPS-02 | Proteger `main` | Administrador del repositorio |
| OPS-03 | Aplicar las migraciones pendientes en Azure SQL (hecho el 2026-09-26: 35 migraciones) | Administrador Microsoft Entra de la base |
| OPS-04 | Carga inicial productiva (primer administrador) | Operador con acceso a App Service y Key Vault |
| OPS-05 | Primera rotación de la llave de firma | Operador con acceso a Key Vault |
| OPS-06 | Purgar del historial la llave RSA retirada | Autorización expresa: reescribe el historial |
| OPS-07 | Origen real del frontend en CORS y ActionLinks | Operador de App Service |
| OPS-10 | Borrar ramas remotas ya integradas | Autorización expresa: borra ramas |
| OPS-14 | Publicar los SDK en nuget.org y npm (pospuesto: por ahora los aloja AuthCenter) | Cuentas NuGet/npm, entorno protegido |
| OPS-15 | Dominio propio de AuthCenter (hecho el 2026-09-27: `authcenter.info`) | Operador de App Service |
| OPS-16 | Alta de Paquetenvia (aplicación, cliente OAuth y secreto) | Administrador de AuthCenter con MFA; Azure CLI con acceso al Key Vault de Paquetenvia |
| OPS-17 | Correo saliente de AuthCenter (hecho el 2026-12-23: Azure Communication Services) | Cuenta del proveedor de correo, DNS de `authcenter.info`, operador de App Service |
| OPS-18 | Activar la revisión automática con Claude (hecho el 2026-12-22) | Administrador del repositorio con suscripción de Claude |
| OPS-19 | Autoservicio para empresas: sus migraciones están aplicadas y falta encenderlo, con los términos ya publicados | Conformidad del dueño con los términos, operador de App Service |
| OPS-20 | Comprobar que el registro llega a Azure Monitor (hecho el 2026-12-29) | Operador con acceso a App Service y Application Insights |
| OPS-21 | Limpiar las cuentas enlazadas de quienes borraron su cuenta antes del arreglo | Administrador Microsoft Entra de la base; no se puede deshacer |
| UI-07 | Revisión manual con lectores de pantalla | Persona con NVDA/JAWS/VoiceOver |

## OPS-01 · GitHub Actions no ejecuta

**Hecho:** el 2026-09-26 el PR #23 pasó el workflow `CI/CD` completo. Si vuelve a ocurrir: el run 69
de `main` quedó sin runner ni logs, síntoma de minutos agotados, límite de gasto en cero o Actions
deshabilitado.

1. *Settings → Billing and plans → Plans and usage* de la cuenta u organización dueña: revisa los
   minutos de Actions consumidos y el *spending limit* (un límite de 0 USD detiene los jobs de
   repositorios privados al agotar los minutos incluidos).
2. *Repositorio → Settings → Actions → General*: "Allow all actions" o la lista permitida debe
   incluir `actions/*`, `azure/*` y los pines SHA del workflow.
3. Vuelve a ejecutar `CI/CD` desde *Actions → CI/CD → Run workflow* sobre `main`.
4. **Comprobación:** el job `build-and-test` muestra logs y termina en verde; el despliegue corre
   sólo en `main`.

## OPS-02 · Protección de `main`

*Settings → Rules → Rulesets → New branch ruleset* (o *Branches → Add rule* en planes sin rulesets):

- Objetivo: `main`. Bloquear *force pushes* y borrado.
- *Require a pull request before merging*: 1 aprobación, descartar aprobaciones al hacer push,
  resolver conversaciones.
- *Require status checks to pass*: `build-and-test` (del workflow `CI/CD`) y `claude-review` (de
  `Claude Code Review`), con la rama al día.
- Opcional: *Require signed commits* y un `CODEOWNERS` para `src/AuthCenter.Infrastructure/Persistence/Migrations/`.
- **Comprobación:** un push directo a `main` es rechazado; un PR sin CI verde no puede fusionarse.

## OPS-03 · Migraciones en Azure SQL

La identidad de la aplicación sólo tiene `db_datareader`, `db_datawriter` y `EXECUTE`: las
migraciones se aplican fuera de banda, **antes** de desplegar el código que las necesita. Desde esta
remediación, `/health/ready` responde 503 mientras falte alguna (`database-schema`), así que App
Service no enruta tráfico a una instancia con el esquema atrasado.

1. Descarga el artefacto `database-migrations` del run de `CI/CD` del commit a desplegar, o genera
   el mismo script idempotente (aplica sólo las migraciones que falten; la última del repositorio
   al cerrar la remediación es `20260926170104_AddAccessGovernance`):
   ```bash
   dotnet tool restore
   dotnet ef migrations script --idempotent --project src/AuthCenter.Infrastructure \
     --startup-project src/AuthCenter.Api --output migrations.sql
   ```
2. Revisa el script (sólo crea/alter/inserta lo de las migraciones nuevas) y ejecútalo con el
   administrador Entra de la base (Azure Data Studio, SSMS o `sqlcmd -G -I`) dentro de una ventana
   de cambio. `sqlcmd` sin `-I` empieza con `QUOTED_IDENTIFIER OFF` y SQL Server rechaza los
   cambios en tablas con índices filtrados: el script del artefacto ya lo fija, uno generado a mano
   no. Si se interrumpe, vuelve a ejecutarlo: sólo aplica lo que falte.
3. Despliega el código.
4. **Comprobación:** `SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId` termina en la
   última migración del repositorio y `GET /health/ready` (host configurado en
   `HealthChecks:ReadinessHost`) responde 200 con `database-schema: Healthy`.

## OPS-04 · Carga inicial productiva

1. En App Service agrega `Database__SeedOnStartup=true` y, como referencias de Key Vault de un solo
   uso, `Seed__AdminEmail`, `Seed__AdminPassword` (generada, 24+ caracteres) y `Seed__AdminFullName`.
2. Con la aplicación escalada temporalmente a una instancia, reiníciala e **inicia sesión en `/login` con ese
   correo y esa contraseña antes de seguir**: es lo único que confirma que el administrador se creó. Si no
   entras, busca `Failed to create admin user` o `skipping admin user creation` en el
   [registro](RUNBOOKS.md#registro-de-la-aplicación). Si no hay nada, o el seed no corrió (revisa
   `Database__SeedOnStartup`) o ya existía una cuenta con ese correo, que el seed no toca.
3. **Quita** las cuatro variables, reinicia, restablece el número de instancias y borra los secretos
   de Key Vault.
4. Cambia la contraseña, activa MFA (app de autenticación y códigos de
   respaldo) y registra una passkey. Crea un segundo SuperAdmin nominal para no depender de una sola cuenta.
5. **Comprobación:** System Log registra el primer `LOGIN_SUCCESS` del administrador (la creación no
   queda ahí) y ningún `Seed__*` queda en la configuración.

## OPS-05 · Primera rotación de la llave de firma

Sigue *Rotating the signing key* del README: tres despliegues (publicar, promover, retirar).

1. Genera la llave nueva (RSA 3072) y guárdala como secreto PEM en Key Vault; agrega su PEM
   **público** a `Jwt__AdditionalValidationKeysPem__0`. Despliega. Comprueba que
   `/.well-known/jwks.json` publica dos `kid`.
2. Promueve: la llave nueva en `Jwt__RsaPrivateKeyPem` y la pública anterior en
   `Jwt__AdditionalValidationKeysPem__0`. Despliega. Comprueba con un login que el `kid` del token es el nuevo.
3. Al menos 24 horas después del paso 2, retira la anterior de
   `Jwt__AdditionalValidationKeysPem__0`. Despliega. Deshabilita la versión anterior del secreto.
   El plazo lo fijan los ID tokens: un BFF manda el de su sesión como `id_token_hint` al cerrar
   sesión mientras la sesión dure (hasta 24 h con `AuthCenter.Client`; 8 h en Paquetenvia), y
   AuthCenter lo acepta vencido, pero no si su llave ya no está. Si retiras antes, esos cierres de
   sesión fallan con un error y la sesión de AuthCenter sigue abierta. Si una SPA guarda ID tokens
   más tiempo, espera ese tiempo. El access token (60 min como máximo) y los tokens de un solo uso
   del login vencen antes. Si la llave anterior se filtró, retírala de inmediato y acepta esos
   fallos.
- **Comprobación:** los tokens emitidos antes del paso 2 siguen validando hasta que expiran; el SDK
  (`AuthCenter.Client`) no registra errores `IDX10503`.

## OPS-06 · Purgar la llave RSA retirada del historial (autorización expresa)

La llave está retirada, no se usa en ningún entorno y no está en el árbol actual: la frontera de
seguridad ya es la rotación. Purgarla del historial **reescribe todos los commits** posteriores y
obliga a cada colaborador a volver a clonar; GitHub puede conservar copias en caché y en forks.

1. Coordina una ventana sin PR abiertos (o rebásalos después) y avisa a los colaboradores.
2. En un clon espejo (`git clone --mirror`), arma `expresiones.txt` con las líneas base64 de la
   llave retirada tal como aparecen en los commits antiguos de
   `src/AuthCenter.Api/appsettings.Development.json` (una por línea, terminadas en
   `==>***REMOVED***`) y ejecuta `git filter-repo --replace-text expresiones.txt`. No borres el
   archivo: sigue existiendo en el árbol actual sin la llave. Guarda `expresiones.txt` fuera del
   repositorio y destrúyelo al terminar.
3. Verifica con `gitleaks git` sobre el espejo que no queda rastro.
4. `git push --force --mirror` (requiere desactivar temporalmente la protección de `main`, OPS-02).
5. Pide a GitHub Support la purga de vistas en caché y de *pull request refs*.
- **Comprobación:** `gitleaks git` limpio en un clon nuevo; todos los clones locales recreados.

## OPS-07 · Origen real del frontend

Cuando exista el dominio del frontend (por ejemplo `https://app.example.com`):

1. Si es un frontend de primera parte que llama a `/api/*` con credenciales:
   `Cors__AllowedOrigins__1=https://app.example.com` (sin barra final). El índice 0 es el host de
   Azure configurado en el despliegue inicial: no lo reemplaces.
2. Si el frontend hospeda sus propias páginas de enlaces: `ActionLinks__ApplicationBaseUrls__<CODIGO>`
   con su origen; si no, deja `ActionLinks__DefaultBaseUrl` en el origen público de AuthCenter. Sus páginas para
   confirmar el correo y su cambio tienen que pedir la contraseña y enviarla con el token.
3. En su cliente OAuth: redirect URIs exactas, `PostLogoutRedirectUris` y, si es una SPA,
   `AllowedCorsOrigins` con el mismo origen.
4. **Comprobación:** una petición `OPTIONS` desde el origen nuevo a `/api/auth/me` recibe
   `Access-Control-Allow-Origin` con ese origen; un correo de restablecimiento apunta al dominio correcto.

## OPS-10 · Ramas remotas ya integradas (autorización expresa)

1. Lista las ramas fusionadas en `main`: `git fetch --prune && git branch -r --merged origin/main`.
2. Excluye `main`, las ramas de PR abiertos y las de despliegue.
3. Bórralas una por una: `git push origin --delete <rama>` (o desde *Branches* en GitHub, que permite
   restaurarlas durante un tiempo).
- **Comprobación:** `git branch -r --merged origin/main` sólo muestra `origin/main`.

## OPS-14 · Publicación de los SDK

**Por ahora los paquetes los aloja AuthCenter** en `https://authcenter.info/desarrolladores`; no hace
falta ninguna cuenta. Para publicar una versión nueva, siempre `X.Y.Z` sin sufijos como `-beta`:

1. Sube la misma versión en `sdk/dotnet/AuthCenter.Client/AuthCenter.Client.csproj`, en
   `sdk/typescript/package.json` (y su `package-lock.json`) y en el comando de instalación de
   `sdk/dotnet/AuthCenter.Client/README.md`, que viaja dentro del paquete. Confirma los cambios en git.
2. Ejecuta `./scripts/release-sdk.sh`. Necesita el SDK de .NET que fija `sdk/dotnet/global.json`,
   [descargado de Microsoft](https://dotnet.microsoft.com/download/dotnet/10.0), porque el de algunas
   distribuciones de Linux compila distinto. Comprueba el paso 1, prueba los dos SDK, los empaqueta, los
   copia a `src/AuthCenter.Api/wwwroot/sdk` y anota en `scripts/release-sdk.tree` de qué código salen. Si
   después cambias algo en `sdk/`, confírmalo y repite este paso. CI lo exige, y vuelve a construir los
   paquetes para comprobar que salen de ese código. Cuando la versión ya está en `main`, el script se
   niega a sobrescribirla: las aplicaciones guardan su huella y dejarían de poder instalarla.
3. Actualiza en `wwwroot/desarrolladores.html` la versión, la fecha, el tamaño y las huellas que imprime
   el script, y la versión en `docs/integration-quickstarts.md`. Una prueba falla si no describen la
   última versión alojada.
4. Al fusionar en `main`, el despliegue comprueba que cada paquete se descarga idéntico. Yarn 4 no
   instala una versión hasta un día después de construirla: así se protege de paquetes recién publicados.

**Pospuesto: nuget.org y npm.** No hacen falta para instalar los paquetes, pero los nombres
`AuthCenter.Client` y `@authcenter` siguen libres. Quien instala con la configuración de la página está a
salvo, porque los pide sólo a AuthCenter; quien no la use recibiría el paquete de quien los registre
antes. Conviene reservarlos aunque sigas distribuyendo desde AuthCenter:

1. **Hecho:** los dos SDK usan la licencia MIT, declarada en cada paquete y en el archivo `LICENSE`
   de `sdk/dotnet/AuthCenter.Client` y de `sdk/typescript`. Los ejemplos de `samples/` usan la misma. No
   cubre el servidor ni el resto del repositorio, que siguen sin licencia.
2. Crea la organización npm `authcenter`: con eso nadie más puede publicar `@authcenter/…`. Crea la
   cuenta de nuget.org; ahí un nombre es de quien publica primero, así que `AuthCenter.Client` queda tuyo
   con el paso 4.
3. *Settings → Environments → New environment* `sdk-release` con revisores requeridos; agrega los
   secretos `NUGET_API_KEY` (clave con alcance sólo a `AuthCenter.Client`) y `NPM_TOKEN` (o
   configura *trusted publishing* de npm para el workflow `sdk-release.yml`).
4. Crea la etiqueta `sdk-vX.Y.Z` de la última versión alojada sobre el commit que la aloja y aprueba el
   entorno. El workflow comprueba entonces que todo coincide, prueba los SDK, los reconstruye para
   compararlos y publica **los mismos archivos que aloja AuthCenter**, para que los archivos de bloqueo
   de las aplicaciones valgan con los dos orígenes. nuget.org añade su firma a la copia que entrega: su
   SHA-256 no es el de la página.
- **Comprobación:** `dotnet add package AuthCenter.Client --version X.Y.Z` (sin el origen de
  AuthCenter) y `npm view @authcenter/client@X.Y.Z` resuelven; los paquetes muestran la licencia.

## OPS-15 · Dominio propio de AuthCenter

Hecho el 2026-09-27: AuthCenter responde en `https://authcenter.info`. Para otro dominio, repite los
pasos con su nombre.

1. Vincula el dominio y su certificado al App Service (*Custom domains*).
2. En *Environment variables* del App Service, guarda:

   | Variable | Valor |
   |---|---|
   | `AllowedHosts` | `authcenter.info;<app>.azurewebsites.net` |
   | `Jwt__Issuer` | `https://authcenter.info` |
   | `Oidc__PublicOrigin` | `https://authcenter.info` |
   | `ActionLinks__DefaultBaseUrl` | `https://authcenter.info` |
   | `Passkeys__RelyingPartyId` | `authcenter.info` |
   | `Passkeys__AllowedOrigins__0` | `https://authcenter.info` |

   En `AllowedHosts` va el hostname real del App Service (el de `AZURE_WEBAPP_NAME`), porque la
   verificación del despliegue entra por él. Un host que no esté en la lista recibe
   `HTTP Error 400. The request hostname is invalid.` antes de llegar a AuthCenter.
3. Espera a que la app se reinicie con los valores nuevos.
4. Escribe el dominio en las páginas públicas, las guías de los SDK y sus pruebas:
   `git grep -l authcenter.info` dice en qué archivos.
- **Comprobación:** `https://authcenter.info/.well-known/openid-configuration` responde 200 con
  `"issuer": "https://authcenter.info"` y todos los endpoints en ese dominio, y
  `https://<app>.azurewebsites.net/health/live` sigue en 200. El job `deploy` repite esta
  comprobación en cada despliegue.
- **Efectos:** los usuarios inician sesión de nuevo en el dominio nuevo y las passkeys registradas
  para el host anterior dejan de servir. También cambian el entity ID SAML por defecto
  (`{Jwt:Issuer}/saml/idp/metadata`) y el callback de federación
  (`{Oidc:PublicOrigin}/api/federation/oidc/callback`), que deben actualizar las aplicaciones SAML y
  los proveedores ya registrados. Las aplicaciones que instalan los SDK cambian la dirección en su
  `nuget.config` o su `.npmrc`.

## OPS-16 · Alta de Paquetenvia

`scripts/ops/Register-Paquetenvia.ps1` hace el alta que pide Paquetenvia en
`docs/development/auth-001-authcenter-bff.md` (§10 y §10.1):

- **Aplicación `PAQUETENVIA`:** registro abierto, contraseña y enlace mágico. Exige confirmar el
  correo y no exige MFA a todos: los roles privilegiados de Paquetenvia suben de nivel con
  `acr_values`.
- **Cliente confidencial `paquetenvia-web-prod`:**
  - `authorization_code` y `refresh_token`, con PKCE;
  - scopes `openid profile email offline_access`;
  - redirect URI `https://paquetenvia.com/signin-authcenter`;
  - post-logout `https://paquetenvia.com/login`;
  - back-channel logout `https://paquetenvia.com/auth/backchannel-logout`, con `sid`;
  - `LoginUrl` `https://authcenter.info/login` y consentimiento automático.
- **Secreto del cliente:** va directo al secreto `authcenter-paquetenvia-client-secret` del Key Vault
  del piloto, sin mostrarse ni escribirse en otro lado.

La confirmación de correo es obligatoria para Paquetenvia. Paquetenvia rechaza un ID token sin
`email_verified=true` porque vincula por ese correo las membresías pendientes. AuthCenter sólo
afirma `email_verified` después de que el dueño confirma la dirección. Sin la confirmación
obligatoria, una cuenta nueva entraría sin confirmar y Paquetenvia la rechazaría sin decirle por
qué. Con ella, el login de AuthCenter le pide confirmar el correo antes de entrar.

Requisitos: OPS-04 hecho (administrador con app de autenticación), PowerShell 7.2 o posterior y la
CLI de Azure con `az login` en la suscripción de Paquetenvia. En el Key Vault del piloto necesitas el
rol `Key Vault Secrets Officer` y permiso para cambiar sus reglas de red. El vault niega el tráfico
público: el script agrega una regla temporal para tu IP y la quita al terminar, igual que
`deploy/azure/pilot/kv-firewall.sh`.

1. En PowerShell 7, desde la raíz del repositorio:
   ```powershell
   ./scripts/ops/Register-Paquetenvia.ps1 -AdminEmail <tu-correo> -GrantAdminAccess
   ```
   Pide tu contraseña y el código de la app de autenticación, muestra el plan y pide confirmación.
   - `-WhatIf` sólo muestra el plan.
   - `-GrantAdminAccess` da acceso a Paquetenvia a tu cuenta: el registro abierto sólo da acceso a
     las cuentas nuevas.
   - Busca el vault en `rg-pv-pilot`. Con `-KeyVaultName` usas otro; con `-Subscription`, otra
     suscripción.
2. Reinicia la API de Paquetenvia (la revisión activa de su Container App) para que lea el secreto.

Puedes volver a ejecutarlo: sólo corrige lo que difiera del alta. Rota el secreto si falta en Key
Vault, si ya no autentica al cliente o si pasas `-RotateSecret`. Una aplicación o un cliente
desactivados se reactivan a mano, en la consola. Para el ambiente dev, cuando exista:
`-Environment Dev -KeyVaultName <vault de dev>` registra `paquetenvia-web-dev` con
`https://dev.paquetenvia.com`.

- **Comprobación:** el script termina con `Done: the secret in <vault>/authcenter-paquetenvia-client-secret authenticates paquetenvia-web-prod`.
  Esa línea sale después de probar el secreto guardado contra `/oauth/introspect`. Después de
  reiniciar la API, "Iniciar sesión" en `https://paquetenvia.com/login` lleva al login de
  AuthCenter y regresa con sesión.
- **Cuentas nuevas:** las personas sin cuenta usan "Crear cuenta" en ese mismo login, confirman su
  correo y regresan a Paquetenvia.
- **Depende de OPS-17** (hecho): sin correo saliente, las cuentas nuevas no reciben la confirmación ni
  el enlace mágico, y no pueden entrar.

## OPS-17 · Correo saliente de AuthCenter

**Hecho:** el 2026-12-23 producción envía con Azure Communication Services Email, y el propietario
recibió el correo de "¿Olvidaste tu contraseña?". Quedan dos fechas por vigilar:

- **Caducidad del secreto.** La contraseña SMTP es un secreto de cliente de la aplicación de Microsoft
  Entra asociada al *SMTP Username*. Cuando caduca, dejan de salir correos. Antes de esa fecha, crea
  otro secreto en la aplicación, guárdalo como versión nueva de `authcenter-smtp-password` en el Key
  Vault, pulsa *Pull reference values* en el App Service, repite la comprobación y borra el anterior.
- **Retirada del servicio.** Microsoft retira Azure Communication Services Email el 2028-09-30
  ([guía](https://learn.microsoft.com/en-us/azure/communication-services/acs-retirement-and-breaking-changes-guide)).
  Para cambiar de proveedor bastan las variables de abajo y los registros SPF, DKIM y DMARC.

Sin SMTP, AuthCenter encola los correos pero no puede enviarlos: se agotan los reintentos y quedan
como dead letters. Eso afecta confirmaciones de correo, enlaces mágicos, restablecimientos de
contraseña, invitaciones, códigos por correo y avisos de seguridad. La configuración de ejemplo no
trae servidor. Para configurar otro proveedor:

1. Contrata un proveedor SMTP, por ejemplo SendGrid o Mailgun.
   Verifica en él el dominio `authcenter.info` y publica en su DNS los registros SPF, DKIM y DMARC
   que indique. Sin ellos, los correos llegan a spam o se rechazan.
2. Guarda la contraseña o clave SMTP en el Key Vault de AuthCenter y da a la identidad del App
   Service `Key Vault Secrets User` sobre ese secreto, como con las demás referencias.
3. En *Environment variables* del App Service:

   | Variable | Valor |
   |---|---|
   | `Email__Host` | servidor SMTP del proveedor |
   | `Email__Port` | `587` |
   | `Email__EnableSsl` | `true` |
   | `Email__UserName` | usuario SMTP del proveedor |
   | `Email__Password` | `@Microsoft.KeyVault(SecretUri=https://<vault>.vault.azure.net/secrets/<secreto>)` |
   | `Email__FromAddress` | una dirección del dominio verificado, por ejemplo `no-reply@authcenter.info` |
   | `Email__FromName` | `AuthCenter` |

   Usa el puerto 587 (STARTTLS). El cliente SMTP de .NET no habla TLS implícito, así que el puerto
   465 no funciona.
   Con Azure Communication Services: servidor `smtp.azurecomm.net`, usuario el *SMTP Username* del
   recurso y remitente uno de los *MailFrom addresses* del dominio. La aplicación de Entra necesita el
   rol `Communication and Email Service Owner` sobre el recurso.
4. Espera a que la app se reinicie y a que la referencia de Key Vault indique `Resolved`.
- **Comprobación:** en `https://authcenter.info/login`, "¿Olvidaste tu contraseña?" con tu cuenta
  entrega el correo, y su enlace abre `https://authcenter.info`. En el
  [registro](RUNBOOKS.md#registro-de-la-aplicación) no aparece `Failed to send`, ni dead letters nuevos en el
  outbox.

## OPS-18 · Revisión automática con Claude

**Hecho:** el 2026-12-22 la app quedó con acceso y el secreto guardado. Si la revisión deja de correr o
el token vence, repite estos pasos. Qué revisa y cómo leer su resultado: [CODE-REVIEW.md](CODE-REVIEW.md).
El workflow funciona cuando está en `main` y el repositorio tiene:

1. La app de GitHub de Claude (<https://github.com/apps/claude>) con acceso a `AuthCenter`: publica los
   comentarios en línea.
2. El secreto de Actions `CLAUDE_CODE_OAUTH_TOKEN`. `claude setup-token` genera el valor y
   `gh secret set CLAUDE_CODE_OAUTH_TOKEN --repo Eduard0corona/AuthCenter` lo pide sin dejarlo en el
   historial de la terminal. Cada ejecución usa hasta seis sesiones de Opus del límite de esa cuenta.
- **Comprobación:** en el primer pull request listo después de fusionar el workflow, los jobs
  `review (<área>)` terminan y `claude-review` publica su comentario con los conteos.

## OPS-19 · Autoservicio para empresas externas

El panel `/empresas/` deja que una empresa se registre, administre a su equipo y conecte sus propias
aplicaciones. Viene **apagado**: nadie nuevo puede registrarse ni crear empresas, y las que ya existan
siguen funcionando.

**Hecho:** el 2026-12-28 se aplicó `AddOrganizations` en producción y se desplegó el PR #91, con el
autoservicio apagado. En otra base, aplícala en una ventana con poco uso si `AuditLogs` es grande (`EXEC
sp_spaceused 'AuditLogs';`): mientras crea un índice en ella los inicios de sesión esperan. Despliega
**enseguida**, porque la versión anterior deja que cualquiera se registre en el panel. También está aplicada
`AddOrganizationDomains`, y desplegado el PR #98. El 2026-12-30 se desplegó el PR #100, y `/health/ready` contestó
200, que sin `AddOrganizationInvitations` habría sido 503. La entrega 5 (PR #110) no cambia la base.

**En otra base, para las invitaciones, los roles y el acceso:** aplica `AddOrganizationInvitations` **antes de
desplegar una versión con el PR #100**, y si fusionar despliega, como aquí, antes de fusionarlo. La versión que
está en marcha funciona igual con la base ya cambiada (`/health/ready` dirá `database-schema: Degraded`, que es lo esperado), así que entre un paso y otro
puede pasar el tiempo que quieras. Sigue el orden:

1. Mira cuántas filas tiene `AuditLogs`, con el administrador Entra de la base:

   ```sql
   EXEC sp_spaceused 'AuditLogs';
   ```

   Lo primero que hace la migración es crear un índice en esa tabla. Mientras tanto espera todo lo que escribe
   en ella, también los inicios de sesión, y **lo que espera más de 30 segundos falla**. En nuestras pruebas, con
   un disco rápido, fueron 6 segundos por cada millón de filas (`rows`), pero una base pequeña de Azure SQL puede
   tardar muchas veces más. Por eso el paso 3 empieza en 100.000 filas. Elige un momento con poco uso.
2. Descarga el script: en GitHub, *Actions → CI/CD*, el último run en verde del PR #100, artefacto
   `database-migrations`. Dentro del zip está `migrations.sql`.
3. **Si hay 100.000 filas o más**, haz que el índice se cree sin que nadie espere. Abre `migrations.sql`,
   busca `IX_AuditLogs_OrganizationId_ApplicationCode_CreatedAt`, que sale una sola vez, y cambia el final de esa
   línea:

   ```text
   antes:    ... WHERE [OrganizationId] IS NOT NULL');
   después:  ... WHERE [OrganizationId] IS NOT NULL WITH (ONLINE = ON)');
   ```

   Así tarda más: en nuestras pruebas, entre 11 y 16 veces más (de 65 a 99 segundos con millón y medio de filas), y
   en una base pequeña pueden ser **muchos minutos**. Mientras tanto la gente sigue entrando con normalidad, así
   que déjalo terminar aunque parezca parado. Si se corta, no deja nada a medias: vuelve a ejecutarlo.
4. Ejecútalo. `-I` es necesario (OPS-03) y `-b` lo detiene en el primer error:

   ```bash
   sqlcmd -S <servidor>.database.windows.net -d <base> -G -I -b -i migrations.sql
   ```

   Si se corta a la mitad, no queda nada a medias: vuelve a ejecutarlo y aplica lo que falte.
5. Comprueba que quedó entera. Las cinco columnas tienen que decir `1`:

   ```sql
   SELECT
     (SELECT COUNT(*) FROM __EFMigrationsHistory WHERE MigrationId = '20261229092441_AddOrganizationInvitations') AS Migracion,
     (SELECT COUNT(*) FROM sys.indexes WHERE name = 'IX_AuditLogs_OrganizationId_ApplicationCode_CreatedAt') AS Indice,
     (SELECT COUNT(*) FROM sys.tables WHERE name = 'OrganizationInvitations') AS Tabla,
     (SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('UserApplicationAccesses') AND name = 'LastEntryAt') AS Columna,
     (SELECT COUNT(*) FROM ApplicationRegistrationSettings s JOIN ApplicationSystems a ON a.Id = s.ApplicationSystemId
      WHERE a.Code = 'AUTHCENTER_ORGANIZATIONS' AND s.AllowMagicLink = 1) AS Panel;
   ```

   Si alguna dice `0`, no fusiones el PR: guarda lo que escribió `sqlcmd` y pide ayuda con ello.
6. Mira en *Environment variables* del App Service si `ActionLinks__DefaultBaseUrl` o alguna
   `ActionLinks__ApplicationBaseUrls__<CODIGO>` apunta a otro sitio que `https://authcenter.info`. Si no, sigue. Si
   alguna lo hace, esa aplicación tiene sus propias páginas de enlaces: antes de fusionar, tiene que pedir la contraseña
   al confirmar un correo o su cambio y enviarla con el token. Si no, nadie podrá confirmar su correo ahí.
7. Si alguna aplicación tiene un proveedor de identidad que vincula por correo verificado, mira si unió a alguien con
   una cuenta que nadie había confirmado:

   ```sql
   SELECT u.Email, p.Provider, p.LinkedAt
   FROM AspNetUsers u JOIN ExternalIdentityProviders p ON p.UserId = u.Id
   WHERE u.EmailConfirmed = 0 AND u.IsActive = 1 AND p.IsActive = 1 AND p.Provider LIKE 'Federation:%';
   ```

   Lo normal es que no salga ninguna fila. Si sale alguna, esa cuenta pudo crearla otra persona con su correo: después
   de fusionar, pide a cada una que use «¿Olvidaste tu contraseña?» y elija una nueva. Quien la hubiera creado se queda
   fuera, y su organización se vincula sola la próxima vez que entre con ella.
8. Fusiona el PR #100 y espera a que el run de `CI/CD` de `main` termine en verde. No cambies ninguna variable:
   `Organizations__Enabled` sigue sin estar, o en `false`.
- **Comprobación:** `/health/ready` responde 200 con `database-schema: Healthy`,
  `https://authcenter.info/empresas/` lleva a un inicio de sesión de «AuthCenter para empresas» que no
  ofrece crear cuenta, `https://authcenter.info/invitacion` dice «Enlace incompleto», y la consola muestra
  «Empresas» a un SuperAdmin.
- **Si lo fusionaste sin aplicar la migración**, el despliegue falla en su verificación y `/health/ready`
  responde 503. Haz los pasos 1 a 5 y después, en ese run, *Re-run failed jobs*.

Antes de volver a una versión anterior del código, mira qué hay que apagar en
[«Volver a una versión anterior»](RUNBOOKS.md#volver-a-una-versión-anterior).

**Límites de cada empresa.** Se cambian en *Environment variables*:

- `Organizations__MaxPerPerson`: 3 empresas por persona. Quien ya administra tres, sin contar las
  cerradas, no puede crear otra.
- `Organizations__MaxApplications`: 10 aplicaciones encendidas por empresa. Las que apaga no cuentan.
- `Organizations__MaxApplicationsIncludingInactive`: 50 aplicaciones por empresa, contando las apagadas.
  No puede ser menor que el anterior, o AuthCenter no arranca: si subes uno por encima de 50, sube los dos.
- `Organizations__MaxPeopleInTesting`: 25 personas en cada aplicación mientras esté en pruebas. El
  límite desaparece cuando la empresa demuestra que el dominio es suyo y la pasa a producción. Una persona
  entra, y ocupa plaza, cuando acepta qué datos recibe la empresa. Hasta entonces la empresa no la ve.
- `Organizations__MaxMembers`: 20 personas en el equipo de cada empresa, contando las que tienen una
  invitación pendiente.
- `Organizations__MaxInvitationsPerDay`: 50 invitaciones por empresa cada 24 horas, contando las que reenvía. A
  una misma dirección le llegan como mucho 3, y eso no se puede cambiar.
- `Organizations__MaxDomains`: 20 dominios por empresa, comprobados o no.

**Para encenderlo:**

1. Lee los [términos del servicio](https://authcenter.info/terminos) y las
   [condiciones de tratamiento de datos](https://authcenter.info/tratamiento-de-datos), que se publican con el
   sitio. Son textos de partida, sin revisión de un abogado: AuthCenter guardaría datos de usuarios de terceros.
2. Las condiciones dicen que todo está en la región South Central US de Azure, que las copias de Azure SQL se guardan
   7 días y que el registro de Azure Monitor se guarda 90. Comprueba que sigue siendo así. Cada vez que cambies uno de los
   dos textos ya publicados, cambia la versión y la fecha en las dos páginas y en `Organizations__TermsVersion`, y avisa
   como dicen los propios textos.
3. En la consola, **Aplicaciones** → «AuthCenter para empresas» → **Dominios permitidos**: escribe sólo el dominio de
   tus propios correos. Así, al encenderlo, sólo tu gente puede registrarse mientras ensayas.
4. En *Environment variables* del App Service, y guarda, que lo reinicia:

   | Variable | Valor |
   |---|---|
   | `Organizations__TermsUrl` | `https://authcenter.info/terminos` |
   | `Organizations__DataProcessingUrl` | `https://authcenter.info/tratamiento-de-datos` |
   | `Organizations__TermsVersion` | la versión que muestran las dos páginas, ahora `2027-02` (hasta 50 caracteres) |
   | `Organizations__AdministratorEmail` | un correo que alguien lea: avisa de cada aplicación que pasa a producción y de cada empresa que pierde un dominio |
   | `Organizations__Enabled` | `true` |

   Si falta alguna de las cuatro primeras, AuthCenter no arranca. Un `Organizations__AdministratorEmail` mal
   escrito, con un nombre delante o con varios correos, tampoco lo deja arrancar, **ni con el autoservicio
   apagado**. Cuando cambies los textos, cambia también la versión: se guarda cuál aceptó cada empresa.
   Desde ese momento la portada ofrece «Crear cuenta de empresa» y `/guia-empresas` existe. Quien no tenga un correo de
   tu dominio todavía no puede registrarse, así que **haz seguidos los pasos 5 a 7**.
5. Ensaya con una empresa tuya: créala desde la portada, comprueba un dominio (así ves que el App Service llega al DNS),
   conecta una aplicación, invita a alguien, entra y pásala a producción. Tiene que llegar un correo a
   `Organizations__AdministratorEmail`.
6. Con esa misma empresa, ensaya [«Suspender a una empresa»](RUNBOOKS.md#suspender-a-una-empresa): suspéndela, comprueba
   que en su aplicación ya no se entra, reactívala, comprueba que se entra otra vez y ciérrala desde su panel.
7. Vacía **Dominios permitidos**. Ya puede registrarse cualquiera.
- **Comprobación:** en una ventana privada, `https://authcenter.info` ofrece «Crear cuenta de empresa», lleva a una
  entrada con «Crear cuenta», y el formulario de empresa enlaza los dos documentos.
- **Para volver atrás:** `Organizations__Enabled` en `false`. Nadie nuevo se registra ni crea empresas, el sitio deja de
  anunciarlo y las empresas que haya siguen funcionando. Para cortar a una sola, suspéndela.

**Comprueba que este servidor puede preguntar al DNS.** Lo necesita para saber si un dominio es de una
empresa, y nadie se lo pide hasta que hay una. Hazlo nada más encenderlo:

1. En `/empresas/`, crea una empresa de prueba, añade un dominio que exista, como `authcenter.info`, y pulsa
   «Comprobar» sin poner el registro.
2. «Todavía no vemos el registro» es lo correcto: el DNS contestó. Quita el dominio y cierra la empresa.
3. «No pudimos buscar el registro: el DNS del dominio no contestó», también al repetirlo, es que el servidor
   no llega al DNS. Pon `Organizations__DnsServers__0` en `168.63.129.16`, que es el de Azure, y repite. Sólo
   vale una dirección IP: con otra cosa AuthCenter no arranca, ni con el autoservicio apagado.

La causa exacta sale en el [registro de la aplicación](RUNBOOKS.md#registro-de-la-aplicación), en un aviso que
empieza por `The DNS server` o por `There is no DNS server to ask`.

## OPS-20 · El registro de la aplicación en Azure Monitor

**Hecho:** el 2026-12-29 un aviso de producción llegó a Application Insights con su `operation_Id`. Antes
hubo que poner en `AzureMonitor__ConnectionString` la cadena de ese recurso: con la anterior no le llegaba
nada, tampoco trazas ni métricas. AuthCenter no lo nota: sin cadena no arranca, pero con la de otro sí.
**Repite esta comprobación** cuando cambies la cadena o el recurso:

1. En Application Insights → *Overview*, copia la *Connection String*. Tiene que ser la de
   `AzureMonitor__ConnectionString`, en App Service → *Environment variables* o en el secreto de Key Vault al
   que apunte. AuthCenter no lee `APPLICATIONINSIGHTS_CONNECTION_STRING`, que suele añadir Azure.
2. En App Service → *Environment variables*, busca `Serilog__`. No debería haber ninguna. Un
   `Serilog__MinimumLevel__...` por encima de `Warning` callaría avisos, y un `Serilog__WriteTo__...` sería
   otro destino que el repositorio no conoce: anótalo y decide si sigue haciendo falta.
3. Provoca un aviso inofensivo, desde PowerShell. Que responda con un error 4xx es lo correcto:

   ```powershell
   Invoke-WebRequest -Method Post -Uri https://authcenter.info/api/auth/google -ContentType application/json -Body '{"idToken":"prueba","applicationCode":"AUTHCENTER"}'
   ```

4. A los diez minutos, en Application Insights → *Logs* («Registros»):

   ```kusto
   traces
   | where timestamp > ago(1h) and message == "Invalid Google ID token"
   | project timestamp, cloud_RoleName, operation_Id, error = tostring(customDimensions["exception.message"])
   ```

- **Comprobación:** sale una fila por intento, con `AuthCenter.Api` y su `operation_Id`. Si no sale
  ninguna, mira si `requests` tiene datos recientes. Si los tiene, espera un poco más y revisa el paso 2; si
  tampoco, revisa el paso 1.
- **Coste:** se paga por volumen. En marcha normal son pocos avisos, de 1 a 8 KB cada uno. Lo caro es una
  avería larga: con la base caída, cada instancia puede escribir unos 0.4 GB al día. A la semana, míralo en el
  área de trabajo de Log Analytics:

  ```kusto
  AppTraces
  | where TimeGenerated > ago(7d)
  | summarize MB = sum(_BilledSize) / 1e6, avisos = count() by bin(TimeGenerated, 1d), tostring(Properties.CategoryName)
  | order by MB desc
  ```

  Si quieres un tope, *Usage and estimated costs → Daily cap* lo pone, pero al alcanzarlo se pierden también
  las trazas y métricas hasta el día siguiente.

## OPS-21 · Cuentas enlazadas de las cuentas ya borradas

Al borrar una cuenta, AuthCenter quita ahora el correo, el nombre y la foto de las cuentas de Google, Microsoft,
GitHub, Apple o de una empresa que la persona enlazó. Las que se borraron antes de ese arreglo pueden conservarlos, y las
[condiciones de tratamiento de datos](https://authcenter.info/tratamiento-de-datos) dicen que se borran. Se
limpian una sola vez, **después de desplegar el arreglo**, con el administrador Entra de la base.

1. Cuenta las que quedan. Con `0` no hay nada que hacer:

   ```sql
   SELECT COUNT(*) AS Pendientes
   FROM ExternalIdentityProviders e JOIN AspNetUsers u ON u.Id = e.UserId
   WHERE u.DeletedAt IS NOT NULL
     AND (e.Email <> u.Email OR e.DisplayName IS NOT NULL OR e.PictureUrl IS NOT NULL);
   ```

2. Límpialas. **No se puede deshacer**, y sólo toca cuentas ya borradas. Tiene que cambiar tantas filas como contaste:

   ```sql
   UPDATE e SET Email = u.Email, DisplayName = NULL, PictureUrl = NULL
   FROM ExternalIdentityProviders e JOIN AspNetUsers u ON u.Id = e.UserId
   WHERE u.DeletedAt IS NOT NULL
     AND (e.Email <> u.Email OR e.DisplayName IS NOT NULL OR e.PictureUrl IS NOT NULL);
   ```

- **Comprobación:** la consulta del paso 1 dice `0`. Las copias de seguridad los conservan hasta 7 días más.

## UI-07 · Revisión manual con lectores de pantalla

Las pruebas automáticas (axe, con la regla WCAG 2.2 AA `target-size`, en las 39 rutas de la consola,
cada paso del login hospedado, los paneles del portal y las páginas de enlaces de correo; reflow a
320 px; teclado y diálogos) no sustituyen una revisión humana. Con NVDA + Firefox o Chrome, y VoiceOver + Safari:

1. Login hospedado completo (contraseña, segundo factor, error de credenciales, enlace por correo).
2. Portal: seguridad, sesiones, solicitar acceso y aprobaciones.
3. Consola: navegación, un listado con filtros, un editor con errores de validación, un diálogo de
   confirmación y el System Log.
- Registra hallazgos como defectos con la ruta y el lector usado.
