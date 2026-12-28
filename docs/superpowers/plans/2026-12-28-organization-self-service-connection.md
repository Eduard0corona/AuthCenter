# Autoservicio, entrega 2 («Conexión») Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Una empresa da de alta su aplicación en `/empresas`, la conecta con el SDK y hasta 25 personas entran en ella tras aceptar qué datos entrega AuthCenter. Salir de ella no cierra todo lo demás.

**Architecture:** Una aplicación externa es un `ApplicationSystem` con empresa dueña y un único `OAuthClient`, que crea y cambia `OrganizationApplicationService` bajo `/api/organizations/{organizationId}/applications`. Iniciar sesión hacia una aplicación externa sólo demuestra la identidad; el acceso nace en el consentimiento, el único punto por el que pasan todos los métodos de entrada y también quien llega con la sesión abierta. La salida de una aplicación externa termina sus tokens y pregunta por el resto.

**Tech Stack:** .NET 10, EF Core (SQL Server), xUnit; JavaScript sin dependencias en el login hospedado; React 19, TypeScript, Vite y Playwright.

**Spec:** `docs/superpowers/specs/2026-12-27-organization-self-service-design.md`

## Global Constraints

- «Las pruebas actuales de aplicaciones internas pasan sin modificarse.» Si una falla, se corrige el código. Excepción: listas que enumeran todo.
- «Las aplicaciones internas conservan su comportamiento actual en todos estos puntos.»
- «La empresa no ve a la persona hasta que acepta.» «Ninguna empresa puede saltarse ese paso.»
- «Quien fue retirado por la empresa no vuelve a entrar solo, aunque la aplicación sea abierta.»
- Límites por defecto, configurables: 25 personas en pruebas y 10 aplicaciones por empresa.
- Clientes externos: sólo `authorization_code` y, si son web con servidor, `refresh_token`; sólo los scopes `openid profile email` y, en ese caso, `offline_access`. PKCE obligatorio, token de 900 segundos y sin `AutoConsent`: la empresa no los elige.
- Un recurso de otra empresa responde 404, igual que uno inexistente. Toda ruta de empresa lleva `OrganizationAccessAttribute`.
- Toda operación de empresa queda en `AuditLogs` con empresa y actor, en la misma transacción que el cambio. Ningún secreto llega a la auditoría ni a los registros.
- CSP `default-src 'self'`: sin scripts ni estilos en línea.
- Interfaz en español y con palabras corrientes; errores de la API, código, comentarios y commits en inglés.
- Entrada del panel: 110 KB comprimidos como máximo (hoy 100,6). No se sube el presupuesto.

## Decisiones de este plan

El diseño no las fija, o las deja a quien construya:

1. **Una sola pregunta.** Aceptar los datos y unirse a la aplicación es el mismo paso: la pantalla de consentimiento. «Es tu primera vez aquí» queda sólo para el panel.
2. **Correo confirmado obligatorio** en toda aplicación externa. Sin esto, alguien podría crear una cuenta con el correo de otra persona y la empresa lo daría por bueno.
3. **La pregunta al salir entra en esta entrega.** El diseño no la asigna a ninguna, y sin ella la primera aplicación externa sacaría a la gente de las internas.
4. **Nombre y «quién entra» se editan ya:** la aplicación nace sólo con invitación y las invitaciones llegan en la entrega 4, así que hoy hay que poder abrirla para probarla. El resto de «Acceso», personas, roles y apariencia siguen en la 4.
5. **El límite de 10 cuenta las aplicaciones activas**, y reactivar también lo comprueba. No se borran, y contar las apagadas dejaría a una empresa bloqueada para siempre.
6. **Sin migración:** toda aplicación externa está en pruebas hasta que la entrega 3 añada la etapa. La regla vive en un solo sitio, `ExternalApplications.IsInTesting`.

## Review Focus

1. Dos pestañas aceptan a la vez, o doble clic en «Aceptar y entrar»: un solo acceso y ningún error 500 (Task 3).
2. Alguien ve el consentimiento y cierra la página: la empresa no lo ve, no ocupa plaza y al volver se le pregunta otra vez (Task 3).
3. La dirección llega como `https://Tienda.Acme.com/` o `http://localhost:5000`: las URLs propuestas no llevan doble barra, y para `localhost` no se propone aviso de cierre, que AuthCenter no podría entregar (Task 1).
4. La respuesta con el secreto se pierde: repetir la creación con la misma clave devuelve la misma aplicación y el mismo secreto (Task 1), y el panel no deja crear otra sin saberlo (Task 6).
5. Una persona usa dos aplicaciones externas y sale de una sin cerrar AuthCenter: la otra sigue dentro, y volver a la primera no exige la contraseña (Task 5).

## Preparación

Empieza desde `main` con la entrega 1 ya fusionada ([PR 91](https://github.com/Eduard0corona/AuthCenter/pull/91)), en una rama y un PR nuevos. Las pruebas `[RelationalFact]` y las del login hospedado necesitan SQL Server y `AUTHCENTER_RELATIONAL_TEST_CONNECTION`, como en `.github/workflows/ci.yml`.

## Archivos

| Archivo | Responsabilidad |
|---|---|
| `src/AuthCenter.Infrastructure/Services/Organizations/OrganizationApplicationService.cs` | Alta, conexión, secreto y encendido de las aplicaciones de una empresa |
| `src/AuthCenter.Infrastructure/Services/Organizations/ExternalApplications.cs` | Reglas comunes: en pruebas, URLs propuestas, scopes y grants por tipo |
| `src/AuthCenter.Infrastructure/Services/Organizations/ExternalApplicationEntry.cs` | Quién puede entrar, entrar y salirse, con el límite de personas |
| `src/AuthCenter.Infrastructure/Services/SignInChannel.cs` | Si la petición viene del login hospedado |
| `src/AuthCenter.Admin/src/organizations/applications/` | Páginas del panel, cargadas bajo demanda |

---

### Task 1: Aplicaciones de la empresa

**Files:**
- Create: `OrganizationApplicationService.cs`, `ExternalApplications.cs`; `src/AuthCenter.Application/Interfaces/IOrganizationApplicationService.cs`; `src/AuthCenter.Contracts/{Requests,Responses}/Organizations/OrganizationApplication*.cs`; `src/AuthCenter.Api/Controllers/OrganizationApplicationsController.cs`
- Modify: `OrganizationSettings.cs` y su validador, `OrganizationRequestValidators.cs`, `OrganizationResponses.cs`, `OAuthClientService.cs` (extraer la creación del secreto, para usar la misma), `ReauthenticationService.AllowedPurposes`, `RateLimitingExtensions.cs`, `EventTypes.cs`, `AdminApiMetadataController.cs`, `InfrastructureServiceExtensions.cs`
- Test: `tests/AuthCenter.IntegrationTests/OrganizationApplicationTests.cs`, `OrganizationIsolationTests.cs`, `tests/AuthCenter.UnitTests/Validators/ExternalApplicationsTests.cs`

**Interfaces**
- Consumes: `OrganizationAccess`, `OrganizationLock.AcquireAsync`, `IOrganizationAccessService.CheckAsync`, `db.AddAudit(...)`, `OrganizationNameRules.IsAllowed`, `IRefreshTokenService.RevokeApplicationGrantsAsync`, `[Idempotent]`.
- Produces:

```csharp
public interface IOrganizationApplicationService
{
    Task<OrganizationApplicationListDto> GetAsync(OrganizationAccess access, CancellationToken ct = default);
    Task<OrganizationApplicationDto?> GetByIdAsync(OrganizationAccess access, Guid applicationId, CancellationToken ct = default);
    Task<OperationResult<CreatedOrganizationApplicationDto>> CreateAsync(OrganizationAccess access, CreateOrganizationApplicationRequest request, CancellationToken ct = default);
    Task<OperationResult<OrganizationApplicationDto>> UpdateAsync(OrganizationAccess access, Guid applicationId, UpdateOrganizationApplicationRequest request, CancellationToken ct = default);
    Task<OperationResult<OrganizationApplicationDto>> UpdateConnectionAsync(OrganizationAccess access, Guid applicationId, UpdateApplicationConnectionRequest request, CancellationToken ct = default);
    Task<OperationResult<RotateClientSecretResponse>> RotateSecretAsync(OrganizationAccess access, Guid applicationId, CancellationToken ct = default);
    Task<OperationResult<OrganizationApplicationDto>> SetActiveAsync(OrganizationAccess access, Guid applicationId, bool active, CancellationToken ct = default);
}
// CreateOrganizationApplicationRequest { Name, Type: "Web"|"Browser", Url }
// UpdateOrganizationApplicationRequest { Name, Entry: "Open"|"InviteOnly", Version }
// UpdateApplicationConnectionRequest { RedirectUris[], PostLogoutRedirectUris[], AllowedOrigins[], BackchannelLogoutUri?, Version }
// OrganizationApplicationListDto { Applications: Summary[] { Id, Name, Type, IsActive, InTesting, People }, MaxPeopleInTesting, CanCreate }
// OrganizationApplicationDto = Summary + { ClientId, Authority, Scopes[], Entry, RedirectUris[], PostLogoutRedirectUris[], AllowedOrigins[],
//                                          BackchannelLogoutUri?, MaxPeopleInTesting, CreatedAt, Version, ConnectionVersion }
// CreatedOrganizationApplicationDto { Application, ClientSecret? }       People = accesos activos
// UpdateConnectionAsync compara Version con ConnectionVersion (la del cliente); UpdateAsync, con Version (la de la aplicación)

public static class ExternalApplications
{
    public static bool IsInTesting(ApplicationSystem application);        // OrganizationId != null, hasta la entrega 3
    public static ProposedConnection Propose(OAuthClientType type, Uri url);
}
public sealed record ProposedConnection(string[] RedirectUris, string[] PostLogoutRedirectUris, string[] Origins, string? BackchannelLogoutUri);
OrganizationSettings.MaxApplications = 10; OrganizationSettings.MaxPeopleInTesting = 25;   // validados entre 1 y 1000
```

| Ruta bajo `/api/organizations/{organizationId:guid}/applications` | Nivel | Prueba de identidad |
|---|---|---|
| `GET /` · `GET /{applicationId:guid}` | `Member` | — |
| `POST /` (`[Idempotent]`, límite nuevo de 20 por hora y dirección) | `Administrator` | — |
| `PUT /{applicationId:guid}` · `PUT /{applicationId:guid}/connection` · `POST /{applicationId:guid}/activate` | `Administrator` | — |
| `POST /{applicationId:guid}/rotate-secret` | `Administrator` | `organization.application.rotate-secret` |
| `POST /{applicationId:guid}/deactivate` | `Administrator` | `organization.application.deactivate` |

| Tipo | Regreso | Salida | Orígenes | Aviso de cierre |
|---|---|---|---|---|
| Web | `{url}/signin-authcenter` | `{url}/signout-callback-authcenter` | — | `{url}/auth/backchannel-logout`, salvo `localhost` |
| Navegador | `{url}/callback` | `{url}/` | origen de `{url}` | — |

- [ ] **Step 1: Pruebas unitarias que fallan** de `Propose`: `https://Tienda.Acme.com/` da `https://tienda.acme.com/signin-authcenter`; `https://acme.com/tienda/` conserva `/tienda`; `http://localhost:5000` no propone aviso de cierre; la de navegador da como origen `https://acme.com` aunque la dirección tenga ruta.

- [ ] **Step 2: Pruebas de integración que fallan** en `OrganizationApplicationTests`:

```csharp
Create_Web_GivesAConfidentialClient_WithItsSecretOnce        // scopes, grants, PKCE, 900 s, sin AutoConsent, LoginUrl = "/login"; GET no devuelve el secreto ni su hash
Create_Browser_GivesAPublicClient_WithoutSecretNorRefresh    // y su origen queda admitido por CORS en /oauth/token
Create_GeneratesCodeAndClientId                              // no contienen el nombre; un nombre igual al de otra empresa se admite
Create_StartsInviteOnly_WithConfirmedEmailAndPassword        // InviteOnly, RequireEmailConfirmation y AllowPasswordLogin = true; proveedores externos, enlace y MFA = false
Create_Twice_WithTheSameKey_ReturnsTheSameSecret             // Review Focus 4
Create_WithAForbiddenNameOrAddress                           // 400: «AuthCenter», "acme.com" como nombre; http:// que no sea localhost, ftp:, con usuario o fragmento
Create_BeyondTheLimit                                        // 409 APPLICATION_LIMIT_REACHED; una desactivada no cuenta; reactivar por encima, tampoco se admite
Connection_OnlyTakesSafeAddresses                            // máximo 20 por lista, sin repetidas, al menos una de regreso; aviso de cierre https y no localhost
Connection_ChangedByTwo_Conflicts                            // 409 CONCURRENCY_CONFLICT
RotateSecret_NeedsTheProof_AndTheOldOneStopsWorking          // en una de navegador → 409 APPLICATION_WITHOUT_SECRET
Deactivate_EndsItsTokens_AndNotTheAuthCenterSession          // también la de quien inició sesión desde esa aplicación
EachChange_IsAudited_WithoutSecrets                          // empresa, actor y EntityId de la aplicación
Reader_SeesTheConnection_ButNoSecret
[RelationalFact] SimultaneousCreations_RespectTheLimit       // 14 a la vez → 10
```

- [ ] **Step 3: Extender el aislamiento.** `CreateOrganizationWithEverythingAsync` crea una aplicación activa y otra desactivada, y `Identifiers` gana de cada una el id, el nombre, el `client_id` y una dirección de regreso. `NestedResources` gana las seis rutas con `{applicationId}`; `activate` usa la desactivada y `rotate-secret` describe el hash. Ejecutar `dotnet test --filter "FullyQualifiedName~OrganizationApplication|FullyQualifiedName~ExternalApplications|FullyQualifiedName~OrganizationIsolation"` → FAIL.

- [ ] **Step 4: Implementar.** Cada escritura: `RunRetriableAsync`, transacción, `OrganizationLock` y volver a comprobar el papel del actor, como `OrganizationService.ChangeMemberAsync`. Toda consulta filtra por `access.OrganizationId`; lo que no aparece es `APPLICATION_NOT_FOUND` (404). El código es `X` más 20 caracteres aleatorios de `A-Z2-7`; el `client_id`, `app-` más 24 en minúsculas. `LoginUrl` es la ruta relativa `/login`, que vale en cualquier dominio de AuthCenter. `Authority` sale de `Oidc:PublicOrigin`. Tras confirmar, borrar de la caché `app_settings:{code}` y `OAuthClientService.CorsOriginsCacheKey`. Desactivar usa `RevokeApplicationGrantsAsync`, **no** `ApplicationService.DeactivateAsync`, que cierra sesiones de AuthCenter. Eventos: `ORGANIZATION_APPLICATION_{CREATED,UPDATED,CONNECTION_CHANGED,SECRET_ROTATED,ACTIVATED,DEACTIVATED}`.

- [ ] **Step 5: Ejecutar** el filtro del Step 3 más `ExternalApplicationGuard` y `EventTypeCatalog` → PASS.

- [ ] **Step 6: Commit** `Let organizations register and connect their applications`

---

### Task 2: Iniciar sesión hacia una aplicación externa

Demuestra quién es la persona, pero no le da acceso. Sin aceptación no hay nada que la empresa pueda ver.

**Files:**
- Create: `src/AuthCenter.Infrastructure/Services/SignInChannel.cs`, `ExternalApplicationEntry.cs`
- Modify: `IApplicationJoinService.cs`, `ApplicationJoinService.cs`, `AuthenticationSessionIssuer.cs`, `AuthService.cs` (`RegisterAsync`, `SendMagicLinkAsync`), `UiSessionController.cs`, `InfrastructureServiceExtensions.cs`
- Test: `tests/AuthCenter.IntegrationTests/ExternalApplicationSignInTests.cs`; `ExternalApplicationScenario.cs` (clientes de prueba)

**Interfaces**
- Consumes: Task 1 (`OrganizationSettings.MaxPeopleInTesting`, aplicaciones creadas por su API).
- Produces:

```csharp
public sealed class SignInChannel { public bool IsHostedLogin { get; set; } }   // scoped; false por defecto. Sólo UiSessionController lo enciende

public enum EntryEligibility { Open, NotOpen, EmailNotConfirmed, Full }
public sealed class ExternalApplicationEntry   // scoped, sobre el DbContext de la petición
{
    /// Whether somebody without access could enter by accepting. NotOpen for internal applications.
    public Task<EntryEligibility> CheckAsync(Guid userId, Guid applicationSystemId, CancellationToken ct);
}
```

- [ ] **Step 1: Pruebas que fallan**, contra `/ui-api/session/*`:

```csharp
ExistingAccount_SignsInWithoutGettingAccess        // Open → sesión, sin requiresJoin, sin UserApplicationAccess ni APPLICATION_JOINED
NewAccount_IsCreatedWithoutAccessNorRole           // register → confirmationRequired; confirmar e iniciar → sesión; sigue sin acceso
EverySignInMethod_FollowsTheSameRule               // contraseña, passkey, segundo factor, cambio de contraseña obligado
InviteOnly_WithoutAccess_IsDenied                  // ACCESS_DENIED; register → REGISTRATION_CLOSED
WithdrawnPerson_IsDenied                           // fila de acceso inactiva, con la aplicación abierta
UnconfirmedEmail_IsAskedToConfirm                  // EMAIL_NOT_CONFIRMED
JsonApi_NeverSignsInToAnExternalApplication        // /api/auth/{login,register,google,magic-link/verify,mfa/verify,forced-change-password} y /api/passkeys/login/complete, también con acceso → rechazo, sin sesión creada
EmailLinks_StillWorkFromTheHostedLogin             // forgot-password, resend-email-confirmation y magic-link/request con el código externo no fallan
SwitchedOff_ExternalApplicationsKeepWorking        // Organizations:Enabled = false
OtherInternalApplications_KeepTheirBehaviour       // Open e interna: register da acceso, login sin acceso → ACCESS_DENIED
```

- [ ] **Step 2: Ejecutar** `dotnet test --filter FullyQualifiedName~ExternalApplicationSignIn` → FAIL.

- [ ] **Step 3: Implementar.**
  - `ExternalApplicationEntry.CheckAsync`: aplicación con empresa, activa y en modo `Open`; persona activa y sin **ninguna** fila de acceso; correo dentro de `AllowedEmailDomains` si los hay (extraer `AuthService.IsEmailDomainAllowed` para usar la misma regla); y accesos activos por debajo de `MaxPeopleInTesting`.
  - `ApplicationJoinService.CheckAsync`: si la aplicación tiene empresa, primero `IsHostedLogin`; después admite a quien tiene acceso y a quien está `Open` o `Full`, para que vea el aviso en el consentimiento. No crea oferta.
  - `AuthenticationSessionIssuer.IssueAsync` aplica la misma condición cuando no hay acceso: es el respaldo de cualquier entrada futura.
  - `RegisterAsync`: fuera del login hospedado, `REGISTRATION_CLOSED` para una externa; dentro, crea la cuenta sin acceso ni rol.
  - `SendMagicLinkAsync` no exige `IsHostedLogin`: el login hospedado lo llama por `/api/auth`, y pedir el enlace no es entrar.

- [ ] **Step 4: Ejecutar** el filtro y `dotnet test --filter "FullyQualifiedName~ApplicationJoin|FullyQualifiedName~AuthFlow|FullyQualifiedName~HostedAccount|FullyQualifiedName~Passkey|FullyQualifiedName~ForcedPassword|FullyQualifiedName~OrganizationAdministration"` → PASS. `OrganizationAdministrationTests` abre sesiones de aplicaciones externas directamente: su preparación enciende `IsHostedLogin`.

- [ ] **Step 5: Commit** `Sign people in to external applications without granting them access`

---

### Task 3: La primera entrada: consentimiento y límite de 25

**Files:**
- Modify: `ISsoAccessGate.cs`, `SsoAccessGate.cs`, `OAuthAuthorizationService.cs`, `ExternalApplicationEntry.cs`, `OAuthInteractionResponse.cs`, `OAuthInteractionContextResponse.cs`, `LoginOptionsResponse.cs`, `ApplicationService.GetLoginOptionsAsync`, `wwwroot/login.html`, `wwwroot/assets/login.js`
- Test: `tests/AuthCenter.IntegrationTests/ExternalApplicationConsentTests.cs`, `tests/AuthCenter.HostedUi.Tests/e2e/external-applications.spec.mjs`

**Interfaces**
- Consumes: `ExternalApplicationEntry.CheckAsync`, `ExternalApplications.IsInTesting`.
- Produces:

```csharp
Task<SsoAccessDecision> ISsoAccessGate.EvaluateAsync(..., bool offersEntry = false, CancellationToken ct = default);
SsoAccessDecision.Entry : EntryEligibility?      // no nulo: la persona todavía no tiene acceso y puede pedirlo. SAML no pasa offersEntry y sigue denegando; sus llamadas pasan ct por nombre

/// Grants the access and its default role, and records the consent, or tells why not. Does nothing to somebody who already has access.
Task<OperationResult> ExternalApplicationEntry.EnterAsync(Guid userId, OAuthClient client, IReadOnlyCollection<string> scopes, CancellationToken ct);
//  errores: APPLICATION_TEST_LIMIT_REACHED, EMAIL_NOT_CONFIRMED, ACCESS_DENIED

OAuthInteractionResponse.External : { OrganizationName, InTesting, IsFirstEntry, BlockedCode? }?     // null en las internas
OAuthInteractionContextResponse.InTesting, LoginOptionsResponse.InTesting : bool
```

- [ ] **Step 1: Pruebas que fallan** en `ExternalApplicationConsentTests`, con el flujo completo de `/oauth/authorize`:

```csharp
FirstEntry_AsksEvenWithAnOpenSession                 // SSO de otra aplicación → interacción con RequiresConsent, IsFirstEntry y la empresa; sin acceso todavía
Accepting_GrantsAccessRoleAndConsentTogether         // rol predeterminado si hay; APPLICATION_JOINED con OrganizationId; el código se canjea
Denying_LeavesNothing                                // access_denied al cliente; sin acceso, sin plaza
LeavingThePageOpen_LeavesNothing_AndAsksAgain        // Review Focus 2
AcceptingTwice_GivesOneAccess                        // Review Focus 1: el segundo → código o INVALID_INTERACTION, nunca 500
AutoConsent_IsIgnoredForExternalApplications         // aunque la fila lo tenga encendido
SilentRequest_BeforeAccepting_NeedsConsent           // prompt=none → consent_required; ya aceptado → código
Person26_IsToldTheLimit                              // BlockedCode = APPLICATION_TEST_LIMIT_REACHED; aceptar → el mismo código, y la interacción sigue viva; volver → access_denied
ALeftSeat_CanBeTaken                                 // una persona retirada deja plaza
UnconfirmedEmail_WithAnOpenSession_IsToldToConfirm   // BlockedCode = EMAIL_NOT_CONFIRMED
WithdrawnPerson_IsDeniedWithoutAsking
StepUp_StillRunsBeforeTheAccess                      // acr_values de MFA: el acceso nace después del segundo factor
SamlGate_StillDeniesWithoutAccess
InternalApplication_KeepsItsConsent                  // External = null y el mismo texto
[RelationalFact] SimultaneousEntries_RespectTheLimit // 40 a la vez sobre 0 → 25 accesos, 15 rechazos y ningún 500
```

- [ ] **Step 2: Ejecutar** `dotnet test --filter FullyQualifiedName~ExternalApplicationConsent` → FAIL.

- [ ] **Step 3: Implementar.** `EnterAsync` va en su propia transacción: `sp_getapplock` sobre `AuthCenter.ApplicationPeople.{id}` (en `OrganizationLock`, con el mismo mecanismo), volver a comprobar `CheckAsync` y guardar acceso, rol, consentimiento y auditoría. En `CompleteAuthorizationAsync` se llama **antes** de consumir la interacción, para que un rechazo por límite la conserve; repetirlo es inocuo. `RequiresConsentAsync` es `true` cuando `decision.Entry` no es nulo, e ignora `AutoConsent` en las externas. En `InitiateAuthorizationAsync`, `Entry` no nulo nunca responde directo: lleva a la interacción o, con `prompt=none`, a `consent_required`.

- [ ] **Step 4: Pruebas de navegador que fallan** en `external-applications.spec.mjs`, con `axe` en cada pantalla y a 390 y 1440 px:

```js
"a person with an account accepts and enters"            // la segunda vez entra sin preguntar
"a new person signs up from the application and enters"  // registro, correo, aceptar
"somebody declines and goes back to the application"
"a full application explains it and offers the way back"
"the console and an internal application keep their sign-in"
```

- [ ] **Step 5: La pantalla.** Una vista `#entry-view` para las externas; `#consent` queda igual para las internas:
  - Título «Entrar a {aplicación}». Texto «{empresa} recibirá:» y la lista: «Tu nombre» (`profile`), «Tu correo, {correo}» (`email`). Debajo: «No recibe tu contraseña ni sabe qué otras aplicaciones usas.»
  - Botones «Aceptar y entrar» y «No entrar».
  - Aviso, también en el inicio de sesión: «Aplicación en pruebas. AuthCenter todavía no ha comprobado de quién es.»
  - Límite: «Esta aplicación está en pruebas y ya llegó a su límite de personas. Díselo a quien te la compartió.» Correo: «Confirma tu correo para entrar: abre el enlace del mensaje que te enviamos.» Los dos con un solo botón, «Volver a la aplicación».
  - Los nombres se escriben con `textContent`, nunca como HTML.

- [ ] **Step 6: Ejecutar** el filtro, `OAuthFlow`, `SingleSignOn` y `SamlIdentityProvider`, y las pruebas de navegador nuevas y las de `login`, `signup` y `saml` → PASS.

- [ ] **Step 7: Commit** `Ask people before an organization's application gets their data`

---

### Task 4: Irse de una aplicación desde el portal

**Files:**
- Modify: `OAuthAuthorizationService.cs` (`RevokeConsentGrantAsync`, `GetConsentGrantsAsync`), `ExternalApplicationEntry.cs`, `OAuthConsentGrantDto`, `EventTypes.cs`, `wwwroot/assets/portal.js`
- Test: `ExternalApplicationConsentTests.cs`, `external-applications.spec.mjs`

**Interfaces — Produces:** `Task ExternalApplicationEntry.LeaveAsync(Guid userId, OAuthClient client, CancellationToken ct)`; `OAuthConsentGrantDto.OrganizationName : string?`.

- [ ] **Step 1: Pruebas que fallan**

```csharp
Leaving_RemovesAccessRolesConsentAndTokens         // sólo de esa aplicación; el cliente recibe su aviso; audita APPLICATION_LEFT con OrganizationId
Leaving_KeepsTheAuthCenterSessionAndTheOthers
AfterLeaving_AnOpenApplicationAsksAgain            // y la persona ocupa plaza de nuevo al aceptar
WithdrawnPerson_CannotUndoItByLeaving              // la fila inactiva se conserva y sigue sin poder entrar
RevokingAnInternalConsent_KeepsTheAccess           // como hoy
```

- [ ] **Step 2: Ejecutar** el filtro `ExternalApplicationConsent` → FAIL.
- [ ] **Step 3: Implementar.** Todo en una transacción. Sólo se borra la fila de acceso **activa**. En el portal, para las externas: botón «Salir de la aplicación», confirmación «¿Salir de {aplicación}? {empresa} dejará de verte en su lista. Conserva los datos que ya recibió.» y resultado «Saliste de {aplicación}.»
- [ ] **Step 4: Ejecutar** el filtro y el recorrido de navegador «somebody leaves from the portal and is asked again» → PASS.
- [ ] **Step 5: Commit** `Let people leave an organization's application from their portal`

---

### Task 5: Cerrar sesión desde una aplicación externa

**Files:**
- Modify: `IEndSessionService.cs`, `EndSessionService.cs`, `ISingleSignOnSessionService.cs`, `SingleSignOnSessionService.cs`, `OAuthController.cs`, `wwwroot/logout.html`, `wwwroot/assets/logout.js`, `docs/integration-quickstarts.md` (apartado Logout)
- Test: `tests/AuthCenter.IntegrationTests/ExternalApplicationLogoutTests.cs`, `external-applications.spec.mjs`

**Interfaces — Produces:**

```csharp
/// Ends what one client holds from the session: its refresh tokens and unredeemed codes, telling only that client. The session goes on.
Task ISingleSignOnSessionService.EndClientAsync(Guid userId, Guid sessionId, Guid oauthClientId, CancellationToken ct = default);
Task<OperationResult<EndSessionResult>> IEndSessionService.KeepAsync(string logoutId, EndSessionCaller caller, CancellationToken ct = default);
//  POST /oauth/logout/{logoutId}/keep → { redirectUrl }
EndSessionContext.OrganizationName : string?     // no nulo: aplicación externa
```

- [ ] **Step 1: Pruebas que fallan**

```csharp
ExternalLogout_WithItsIdToken_EndsItsTokens_AndAsksAboutTheRest   // redirige a /logout?logout_id=…; sesión viva; refresh del cliente → invalid_grant
KeepingTheSession_GoesBackToTheApplication                        // dirección de salida con su state; sin ella, /portal
EndingTheSession_GoesBackToo_AndEndsEverything                    // las internas y las demás externas reciben su aviso
ExternalLogout_WithoutIdToken_ChangesNothingUntilAnswered         // con cualquiera de las dos respuestas, el cliente pierde sus tokens
OtherExternalApplication_StaysSignedIn                            // Review Focus 5
ClosedPage_LeavesTheApplicationSignedOut_AndAuthCenterOpen
InternalLogout_StillEndsEverythingAtOnce                          // incluidas las externas
AnswerFromAnotherBrowser_OrTwice_IsRejected                       // INVALID_LOGOUT_REQUEST
SuspendedOrganizationsApplication_CanStillSignOut
```

- [ ] **Step 2: Ejecutar** `dotnet test --filter FullyQualifiedName~ExternalApplicationLogout` → FAIL.
- [ ] **Step 3: Implementar.** `EndClientAsync` revoca los refresh tokens con ese `SessionId` y cliente, marca usados sus códigos sin canjear, encola el aviso con `BackchannelLogoutQueue.EnqueueAsync(userId, [sessionId], applicationSystemId, ct)` y borra la fila de `SingleSignOnSessionClients`, para que cerrar todo después no avise dos veces. `BeginAsync`: si el cliente es externo y el `id_token_hint` corresponde a la sesión, llama a `EndClientAsync` y crea la solicitud pendiente en vez de cerrar. La auditoría lleva la empresa.
- [ ] **Step 4: La página.** Título «Saliste de {aplicación}» (o «Salir de {aplicación}» si todavía no salió). Texto: «¿Quieres cerrar también tu sesión de AuthCenter? Saldrás de las demás aplicaciones en las que entraste con ella.» Botones «Cerrar también AuthCenter» y «Seguir conectado». Para una interna, la página de hoy.
- [ ] **Step 5: Ejecutar** el filtro, `LogoutTests` y `BackchannelLogout`, y los recorridos de navegador de las dos respuestas → PASS.
- [ ] **Step 6: Commit** `Ask before signing out of AuthCenter from an organization's application`

---

### Task 6: Aplicaciones en el panel

**Files:**
- Create: `src/AuthCenter.Admin/src/organizations/applications/{ApplicationList,NewApplicationPage,ApplicationPage,ConnectionForm,Instructions}.tsx`, `applications.ts` y su prueba; `src/AuthCenter.Admin/e2e/organization-applications.spec.ts`
- Modify: `OrganizationsRouter.tsx`, `OrganizationShell.tsx`, `OverviewPage.tsx`, `organizations.ts`, `organizations.css`, `api/types.ts`; `SecretRevealDialog.tsx` pasa de `features/oauth-clients/` a `components/` (lo usan tres editores de la consola), con «consola» como texto por defecto

**Interfaces — Consumes:** las rutas y DTO de la Task 1; `IdentityDialog`, `useOrganizationChanges`, `creationAttempt` y `mayHaveBeenCreated` de la entrega 1.

- [ ] **Step 1: Pruebas de navegador que fallan**, con la API simulada y `axe` en cada pantalla, en escritorio, tableta y móvil:

```ts
"the applications are the first thing of an organization"      // «Aplicaciones» sustituye a «Resumen»; estado y cierre de la empresa, debajo
"registers a web application and shows its secret once"        // al recargar ya no está; instrucciones con sus valores
"registers a browser application without secret"
"asks before leaving the secret unsaved"
"a creation without an answer does not make a second one"      // Review Focus 4: misma clave, y relee la lista
"opens the application to anyone and explains the limit"       // «Abierta»: hasta 25 personas en pruebas
"edits the addresses and explains which one is wrong"
"rotates the secret and deactivates after confirming the identity"
"a reader sees the connection without controls"
"a suspended organization cannot change its applications"
"explains why another application cannot be created"           // límite de 10
```

- [ ] **Step 2: Implementar.** Rutas `/:organizationId/aplicaciones/nueva` y `/:organizationId/aplicaciones/:applicationId` con `React.lazy`; la lista queda en la portada de la empresa. Cada fila: «{nombre} · En pruebas · 3 de 25 personas», o «Desactivada». Tipos: «Web con servidor» y «En el navegador», con una frase de cuándo elegir cada uno. Quién entra: «Sólo con invitación» y «Cualquiera con cuenta»; con el primero: «Las invitaciones todavía no están disponibles. Para probarla, ábrela.» `Instructions` muestra el código del SDK de `docs/integration-quickstarts.md` con los valores de la aplicación y enlaza a `/desarrolladores`; el secreto va como marcador, no dentro del código copiable.
- [ ] **Step 3: Ejecutar**

```bash
cd src/AuthCenter.Admin && npm run lint && npm run typecheck && npm run test:coverage && npm run build && npm run budget && npm run test:e2e -- --trace off
```

  → PASS, con la entrada del panel por debajo de 110 KB.
- [ ] **Step 4: Mirar** las páginas a 390, 768 y 1440 px antes de darlas por buenas.
- [ ] **Step 5: Commit** `Add the applications of an organization to its panel`

---

### Task 7: Recorrido con el SDK y documentación

**Files:**
- Create: `tests/AuthCenter.HostedUi.Tests/playwright.sdk.config.mjs`, `tests/AuthCenter.HostedUi.Tests/sdk/dotnet-web.spec.mjs`
- Modify: `tests/AuthCenter.HostedUi.Tests/package.json` (`test:sdk`), `.github/workflows/ci.yml`, `README.md`, `docs/architecture.md`, `docs/authentication-flow.md`, `docs/integration-quickstarts.md`, `docs/operations/OWNER-ACTIONS.md` (OPS-19: los dos límites nuevos)

- [ ] **Step 1: Recorrido real que falla.** El SDK exige HTTPS, así que esta configuración arranca AuthCenter en `https://localhost:5073` con un certificado de prueba hecho con OpenSSL y lo hace de confianza para la aplicación de ejemplo con `SSL_CERT_FILE`. La prueba compila y arranca `samples/dotnet-web` con el `ClientId` y el secreto que acaba de mostrar el panel; por entorno, vacía `Resource` y quita `orders.read`, que son de una API propia:
  - Alta desde cero: cuenta, segundo factor, empresa, aplicación web en `https://localhost:5074` y abrirla a cualquiera.
  - Otra persona, con cuenta de una segunda empresa, entra en el ejemplo, acepta y `/auth/session` la reconoce.
  - Sale con `/auth/logout`, elige «Seguir conectado», vuelve al ejemplo y entra otra vez sin contraseña ni pregunta.
  - El administrador suspende la empresa: el ejemplo ya no puede renovar ni entrar.
- [ ] **Step 2: Ejecutar** `npm run test:sdk` → PASS, y añadirlo al trabajo `build-and-test` después de las pruebas hospedadas.
- [ ] **Step 3: Documentar** las rutas, los errores nuevos, la regla «el acceso nace en el consentimiento» y la salida con pregunta. En OPS-19, seguir desaconsejando encender el autoservicio antes de la entrega 5.
- [ ] **Step 4: Comprobar todo**

```bash
dotnet test
cd src/AuthCenter.Admin && npm run lint && npm run typecheck && npm run test:coverage && npm run build && npm run budget && npm run test:e2e -- --trace off
cd tests/AuthCenter.HostedUi.Tests && npm test && npm run test:e2e -- --trace off && npm run test:sdk -- --trace off
dotnet ef migrations has-pending-model-changes --project src/AuthCenter.Infrastructure --startup-project src/AuthCenter.Api
```

  → PASS, sin pruebas de aplicaciones internas modificadas y sin cambios de modelo.
- [ ] **Step 5: Commit** `Check the whole journey with the .NET SDK and document it`

---

## Para las entregas siguientes

- **3:** `ExternalApplications.IsInTesting` pasa a leer la etapa; el límite, el aviso y las direcciones admitidas dependen de ella.
- **4:** iniciar sesión hacia una aplicación externa registra `LOGIN_SUCCESS` con su código **antes** de que la persona acepte: la actividad que ve la empresa debe empezar en `APPLICATION_JOINED`. Quitar un acceso retira también los roles y usa la revocación de un solo cliente de la Task 5. Las listas paginadas necesitan su propia comprobación en la prueba de aislamiento. También llevan el código de la aplicación antes de que la persona acepte `USER_REGISTERED`, `LOGIN_FAILED`, `OAUTH_ACCESS_DENIED`, `OAUTH_CONSENT_DENIED`, `REGISTRATION_ATTEMPT_EXISTING_ACCOUNT` y `MAGIC_LINK_NOOP`: la actividad necesita una lista cerrada de eventos por persona. `prompt=none` responde `access_denied` o `consent_required` según si la persona puede entrar: cuando la empresa elija los dominios de correo admitidos, los dos casos deben responder lo mismo. Retirar a una persona toma el bloqueo de personas (`OrganizationLock`). Al salirse de una aplicación sólo con invitación hay que avisar de que hará falta otra invitación para volver.
- **5, antes de encender el autoservicio:**
  - `/oauth/logout` y los errores de `/oauth/authorize` envían el navegador, sin ninguna página, a cualquier dirección que registre una empresa: hace falta una página que nombre el destino, para las aplicaciones en pruebas sin un ID token válido.
  - Un máximo de aplicaciones por empresa que cuente también las apagadas.
  - Los rangos de direcciones que `IsPublic` todavía acepta: `::ffff:0:0:0/96`, `100::/64`, `2001:20::/28` y `5f00::/16`.
  - Los nombres con letras que se parecen a otras.
  - Qué hacer cuando una sesión abierta con contraseña entra en aplicaciones internas que no permiten contraseñas.
