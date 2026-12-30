# Integración de proyectos con AuthCenter

Guía para conectar una aplicación a AuthCenter: elegir el flujo, registrar el cliente, usar los
SDK y habilitar SSO, logout global, APIs protegidas y federación empresarial. El procedimiento de
alta en producción (aprobaciones, despliegue y rollback) está en
[production-idp-integration.md](production-idp-integration.md). Los proyectos de `samples/` usan
hosts ilustrativos y no contienen credenciales.

## Elección del flujo

- Web con frontend propio: BFF confidencial con Authorization Code + PKCE (`AuthCenter.Client`
  para ASP.NET Core). Es el patrón recomendado: los tokens nunca llegan al navegador.
- API: bearer token RS256 (`typ: at+jwt`) validado mediante discovery/JWKS y la audiencia de la
  API registrada en el catálogo.
- Servicio a servicio: Client Credentials con `resource` y scopes mínimos; una API que llama a otra
  en nombre del usuario usa token exchange (RFC 8693).
- SPA pública sin backend: Authorization Code + PKCE sin secreto (`@authcenter/client`); úsala
  sólo cuando no sea viable un BFF y conserva los tokens únicamente en memoria.

## Paquetes

| Paquete | Plataforma | Instalación |
|---|---|---|
| `AuthCenter.Client` | ASP.NET Core .NET 8 LTS y .NET 10 | Con el [`nuget.config` de AuthCenter](https://authcenter.info/desarrolladores#dotnet): `dotnet add package AuthCenter.Client --version 1.1.1` |
| `@authcenter/client` | Navegador y Node.js ≥ 20, sin dependencias | Con el [`.npmrc` de AuthCenter](https://authcenter.info/desarrolladores#typescript): `npm install @authcenter/client` |

AuthCenter aloja los dos paquetes, que todavía no están en nuget.org ni en npm. **Copia antes el
`nuget.config` o el `.npmrc`** de la página [Desarrolladores](https://authcenter.info/desarrolladores):
hacen que esos nombres se pidan sólo a AuthCenter. Sin ellos la instalación falla o, si alguien
registrara esos nombres en nuget.org o en npm, instalaría un paquete ajeno. La página da también la
huella SHA-256 de cada archivo.

En .NET indica siempre la versión: sin ella, `dotnet add package` busca la última también en nuget.org.
La versión de los dos paquetes siempre coincide; para publicar una nueva, consulta
[OPS-14](operations/OWNER-ACTIONS.md#ops-14--publicación-de-los-sdk). Referencia:
[SDK .NET](../sdk/dotnet/AuthCenter.Client/README.md) y [SDK TypeScript](../sdk/typescript/README.md).

## Registro del cliente

En la consola (`/admin-v2/oauth-clients`) o con `POST /api/oauth/clients`:

| Campo | BFF / web | SPA | Máquina |
|---|---|---|---|
| Tipo | Confidencial | Público | Confidencial |
| Grants | `authorization_code`, `refresh_token` | `authorization_code` (y `refresh_token` si lo necesita) | `client_credentials` |
| Redirect URIs | `https://app/signin-authcenter` | `https://spa/callback` | — |
| `LoginUrl` | `https://<host-de-AuthCenter>/login` (login hospedado) | igual | — |
| Post-logout redirect URIs | `https://app/signout-callback-authcenter` | `https://spa/` | — |
| Back-channel logout URI | `https://app/auth/backchannel-logout` | — | — |
| Orígenes CORS | — | `https://spa` | — |
| Scopes | `openid profile email offline_access` + scopes de API | `openid profile email` + scopes de API | scopes de API |

El `LoginUrl` debe ser el login hospedado de AuthCenter: `/oauth/authorize` lo usa cuando no hay
una sesión SSO válida y el login aplica la marca, las políticas y el MFA de la aplicación del
cliente. El login hospedado ofrece contraseña, passkeys, enlace de acceso por correo, recuperación
de contraseña, federación y segundo factor; si la aplicación exige un factor que el usuario no
tiene, lo inscribe en el mismo flujo (app de autenticación con QR y códigos de respaldo, o passkey)
y la solicitud continúa. Para que los correos de AuthCenter (restablecer contraseña, invitación,
confirmación y cambio de correo, enlace de acceso) abran las páginas hospedadas, configura
`ActionLinks:DefaultBaseUrl` (o `ActionLinks:ApplicationBaseUrls:<código>`) con el origen público
de AuthCenter. Si tu aplicación tiene sus propias páginas para confirmar el correo o su cambio, tienen que
pedir la contraseña de la cuenta y enviarla con el token (`password`): el enlace solo recibe
`409 ACCOUNT_PROOF_REQUIRED`. El portal de cuenta (`/portal`) permite al usuario gestionar contraseña, MFA,
passkeys, sesiones, aplicaciones y proveedores vinculados.

La aplicación de una empresa no se registra aquí: su equipo la da de alta en `/empresas/` (los pasos están en
la [guía para empresas](https://authcenter.info/guia-empresas), que se publica con el autoservicio encendido), que propone
esas direcciones, muestra los datos para conectarla y, si es web con servidor, su secreto una sola vez.
Nace «Sólo con invitación»: para probarla, invítate en «Personas» o elige «Cualquiera con cuenta» en «Acceso».
Los roles que la empresa crea en «Personas» llegan en el claim `role` del access token, y sólo ahí: no están en el
ID token ni en `/oauth/userinfo`. En ASP.NET Core, con `AuthCenter.Client`, los leen `User.IsInRole("Ventas")` y
`[Authorize(Roles = "Ventas")]`. La gente entra tras aceptar qué datos recibe la empresa, y mientras esté en
pruebas caben 25 personas. Para quitar ese límite, la empresa demuestra en «Dominios» que el dominio de la aplicación es suyo, con un registro TXT en su DNS, y la pasa a producción, donde todas sus
direcciones tienen que usar `https` y estar en un dominio comprobado. Para una dirección de `localhost` no se
propone la de aviso de cierre: AuthCenter no puede llegar a ella.

## BFF .NET

```json
{ "AuthCenter": { "Authority": "https://identity.example.com", "ClientId": "shop-web", "Scopes": [ "openid", "profile", "email", "offline_access" ] } }
```

```csharp
using AuthCenter.Client;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAuthCenterBff(builder.Configuration.GetRequiredSection("AuthCenter")); // ClientSecret desde el secret store

var app = builder.Build();
app.UseHttpsRedirection();
app.UseAuthentication();
app.UseAuthorization();

app.MapAuthCenterBff(); // /auth/login, /auth/session, /auth/refresh, /auth/logout, /auth/backchannel-logout
app.MapGet("/", (HttpContext context) => $"Hola, {context.User.FindFirst("name")?.Value ?? "visitante"}");

app.Run();
```

El navegador sólo recibe una cookie opaca `__Host-`; el access token se agrega a las llamadas
server-to-server con `AuthCenterBffAccessTokenHandler`. Ejemplo completo: `samples/dotnet-web`.

## API protegida

1. Registra la API en el catálogo (`/api/api-resources`): identificador URI absoluto (por
   ejemplo `https://orders.example.com/api`), sus scopes (`orders.read`) y la aplicación dueña de
   los permisos (`ORDERS_READ`).
2. Permite los scopes de la API en los clientes que la llaman; el access token tendrá como
   audiencia la API y los roles/permisos de su aplicación.
3. Valida los tokens:

```csharp
// "AuthCenter": { "Authority": "https://identity.example.com", "Audience": "https://orders.example.com/api" }
builder.Services.AddAuthentication().AddAuthCenterJwtBearer(builder.Configuration.GetRequiredSection("AuthCenter"));
builder.Services.AddAuthorization(options => options.AddPolicy("Orders.Read", policy => policy
    .RequireAuthCenterScope("orders.read").RequireAuthCenterPermission("ORDERS_READ")));
```

Ejemplo completo: `samples/dotnet-api`.

## SPA

```ts
const client = new AuthCenterClient({ authority, clientId: "shop-spa", redirectUri: `${location.origin}/callback`, postLogoutRedirectUri: `${location.origin}/` });
await client.signInRedirect();                   // en el botón de login
const { tokens, claims, returnTo } = await client.handleCallback(); // en /callback: valida state, PKCE e ID token
history.replaceState(null, "", returnTo ?? "/"); // quita de la dirección el código, que sirve una sola vez
await client.signOutRedirect({ idTokenHint: tokens.id_token });
```

Ejemplo completo con SSO silencioso, UserInfo y llamada a una API: `samples/spa`.

## SSO y parámetros de inicio de sesión

Mientras la sesión SSO de AuthCenter es válida, `/oauth/authorize` responde a cualquier cliente sin
mostrar el login (si la política y el MFA de su aplicación lo permiten). Parámetros soportados por
el BFF (`/auth/login?…`), el SDK TypeScript (`createSignInUrl`) y `/oauth/authorize`:

| Parámetro | Uso |
|---|---|
| `prompt=none` | SSO silencioso; sin sesión la aplicación recibe `login_required`. |
| `prompt=login`, `max_age=N` | Exige reautenticación o una autenticación reciente. |
| `login_hint` | Prellena el correo. |
| `acr_values=urn:authcenter:acr:mfa` | Pide MFA (el ID token y el access token informan `acr` y `amr`, p. ej. `["pwd","otp","mfa"]`). |
| `idp=<id del proveedor>` | Envía al usuario directamente al IdP de su organización. |
| `domain_hint=empresa.com` | Descubre el IdP por dominio. |

La aplicación de una empresa no sabe cómo ni cuándo entró la persona a AuthCenter: sus tokens nunca traen
`amr`. Traen `acr` sólo si pidió `acr_values`, con la clase pedida que se cumplió, y `auth_time` sólo si
pidió `max_age`.

## Logout

- Logout de la aplicación: el BFF revoca su sesión (`POST /auth/logout`).
- Logout global: `GET /auth/logout?sid=…` (BFF) o `signOutRedirect` (SPA) llaman al
  `end_session_endpoint` con `id_token_hint`; AuthCenter cierra la sesión SSO y vuelve al
  post-logout redirect URI registrado.
- Aplicación de una empresa: el mismo logout termina sólo lo de esa aplicación en esa sesión (sus refresh
  tokens y sus códigos sin canjear) y AuthCenter pregunta a la persona si quiere cerrar también su
  sesión. Con cualquiera de las dos respuestas vuelve al post-logout redirect URI, con su `state`. Sin el
  `id_token_hint` de la sesión del navegador no cambia nada hasta que responde. Si el navegador ya no
  tiene sesión en AuthCenter, vuelve directamente y termina lo de la sesión que nombra el
  `id_token_hint`. El access token ya emitido vale hasta que caduca.
- Back-channel: cuando el usuario sale desde otra aplicación, AuthCenter envía un `logout_token` a
  la back-channel logout URI y el BFF invalida las sesiones de ese `sid` en todas sus instancias.
- En una aplicación de una empresa, el `logout_token` puede llegar sin `sid`: la persona salió sólo de
  esa aplicación y su sesión de AuthCenter sigue. Termina todas las sesiones que esa persona (`sub`)
  tenga abiertas en la aplicación hasta ese momento, no las que abra después; el BFF ya lo hace así. La
  aplicación que pide el logout con su `id_token_hint` no recibe aviso.

## Federación empresarial

Los IdP OIDC o SAML se configuran por aplicación en `/admin-v2/federation`. Registra en el IdP los
valores de `GET /api/federation/service-provider` (callback OIDC
`https://<host>/api/federation/oidc/callback`, entity ID y ACS SAML) y comprueba la configuración
con "Probar conexión". Los usuarios llegan al IdP por su dominio de correo, por `domain_hint` o por
`idp`; al volver, AuthCenter aplica el acceso, la política y el MFA de la aplicación (o confía en
el MFA del IdP si así se configuró) y puede sincronizar grupos desde un claim. Detalle en el
[README](../README.md#enterprise-federation) y en
[authentication-flow.md](authentication-flow.md#enterprise-federation-from-the-hosted-login).

## Varias instancias

- `IDistributedCache` compartido (Redis o SQL) para los tickets del BFF.
- Key ring de Data Protection común, protegido con Key Vault.
- `UseDistributedRefreshCoordination: true`: AuthCenter revoca la sesión si un refresh token rotado
  se reutiliza, y el coordinador evita que dos instancias renueven la misma sesión a la vez.

## Comprobación rápida

```powershell
dotnet build samples/dotnet-web/AuthCenter.SampleWeb.csproj -c Release
dotnet build samples/dotnet-api/AuthCenter.SampleApi.csproj -c Release
./scripts/Invoke-Conformance.ps1
```

El perfil de conformidad cubre discovery/JWKS, Authorization Code, PKCE, nonce/state,
refresh/revocación, SCIM Users/Groups, filtros, paginación, scopes y aislamiento por aplicación;
también compila y prueba el SDK TypeScript.
