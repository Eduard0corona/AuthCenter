# Inicio de sesión de la empresa (SSO por empresa) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Una empresa conecta su proveedor OIDC o SAML desde su panel y sus empleados entran con él a sus aplicaciones, sin que esa entrada valga fuera de ellas.

**Architecture:** El protocolo sale de `FederationService` a dos clases que no saben de quién es el proveedor (`OidcUpstream`, `SamlUpstream`); las usan la federación interna y la nueva. La configuración es de la empresa (`OrganizationSignOn`), con una conexión activa y otra en preparación. La sesión guarda la empresa que la abrió (`RefreshToken.OrganizationId`): `SsoAccessGate` decide a qué aplicaciones sirve y `FirstPartySessionCheck` la rechaza en toda ruta que no la admita expresamente.

**Tech Stack:** .NET 10, EF Core (SQL Server), xUnit; JavaScript sin dependencias en el login hospedado; React 19, TypeScript, Vite y Playwright. Sin dependencias nuevas.

**Spec:** `docs/superpowers/specs/2027-01-02-organization-sign-on-design.md`

## Global Constraints

- «Las pruebas actuales de federación y de aplicaciones internas pasan sin modificarse.» Si una falla, se corrige el código. Excepción: listas que enumeran todo.
- «Sólo abre las aplicaciones de esa empresa.» «No deja nada en la cuenta.»
- «Una ruta nueva queda fuera mientras nadie la ponga.»
- «Se decide por el correo que afirma el proveedor en cada entrada», en un dominio verificado en ese momento o por debajo de él.
- «AuthCenter sólo visita direcciones públicas al hablar con esos proveedores, en todos los entornos.»
- «La sesión dura 24 horas como máximo», igual que los tokens que salen de ella.
- `Organizations:SignOnEnabled`, `false` por defecto. Apagado, todo funciona como si ninguna empresa tuviera SSO.
- Toda ruta de empresa lleva `OrganizationAccessAttribute`. Todo cambio pasa por `OrganizationChanges.RunAsync` y deja su `db.AddAudit(...)` en la misma transacción. Ninguna petición de red ocurre dentro de ella.
- Interfaz en español y con palabras corrientes; errores de la API, código, comentarios y commits en inglés. CSP `default-src 'self'`.
- Panel de empresas: 110 KB de entrada, 45 KB por trozo y 155 KB en total, comprimidos. No se suben.
- Una sola migración, aditiva: `AddOrganizationSignOn`.
- CI tarda unos 43 de sus 60 minutos: las entradas completas se prueban en integración, no con navegador.

## Review Focus

1. El proveedor manda el correo con mayúsculas, o de un subdominio (`Ana@MX.Acme.com` con `acme.com` verificado): entra. Con `ana@falsoacme.com`, no (Task 4).
2. El proveedor no manda `email`, sólo `preferred_username` con forma de correo, como Entra con cuentas sin buzón: entra con ése (Task 4).
3. La persona cambia el correo de su cuenta a uno personal después de irse de la empresa: la exigencia de entrar por SSO la sigue alcanzando (Task 5).
4. Una aplicación pide `acr_values` de passkey a alguien obligado a entrar por SSO: recibe un rechazo, no un bucle entre el login y el proveedor (Task 5).
5. El certificado del proveedor caduca: el panel lo avisa antes, y se sustituye sin cortar las entradas (Tasks 3 y 7).

## Preparación

Las pruebas `[RelationalFact]` y las del login hospedado necesitan SQL Server y `AUTHCENTER_RELATIONAL_TEST_CONNECTION`, como en `.github/workflows/ci.yml`. Salvo que se diga otra cosa, «ejecutar X» es:

```bash
dotnet test tests/AuthCenter.IntegrationTests --filter "FullyQualifiedName~X"
```

## Archivos

| Archivo | Responsabilidad |
|---|---|
| `src/AuthCenter.Infrastructure/Services/Federation/UpstreamProvider.cs` | Lo que el protocolo necesita de un proveedor, y la identidad que devuelve |
| `src/AuthCenter.Infrastructure/Services/Federation/{OidcUpstream,SamlUpstream}.cs` | Construir la petición y validar la respuesta |
| `src/AuthCenter.Domain/Entities/{OrganizationSignOn,OrganizationSignOnConnection}.cs` | La configuración de una empresa |
| `src/AuthCenter.Api/Authorization/AllowsOrganizationSessionAttribute.cs` | Marca las rutas que admiten una sesión de empresa |
| `src/AuthCenter.Infrastructure/Services/Organizations/OrganizationSignOnService.cs` | Preparar, probar, activar y desactivar |
| `src/AuthCenter.Infrastructure/Services/Organizations/OrganizationSignOnRules.cs` | Qué correos valen, a quién se le exige y si está activo: el único sitio que lo decide |
| `src/AuthCenter.Infrastructure/Services/Organizations/OrganizationSignOnIdentities.cs` | De la identidad del proveedor a la cuenta |
| `src/AuthCenter.Admin/src/organizations/sign-on/` | Página «Inicio de sesión», cargada bajo demanda |

---

### Task 1: El protocolo, separado de quién es dueño del proveedor

Refactor puro: nada cambia por fuera.

**Files:**
- Create: los tres primeros archivos de la tabla
- Modify: `FederationService.{cs,Oidc.cs,Saml.cs,Hosted.cs,Diagnostics.cs}`, `FederationMetadataCache.cs`, `InfrastructureServiceExtensions.cs`
- Test: los existentes `FederationTests`, `FederationHostedLoginTests`, `SamlIdentityProviderTests`

**Interfaces**
- Produces:

```csharp
internal sealed record UpstreamProvider(
    Guid Id, FederationProtocol Protocol, string Issuer, string? DiscoveryEndpoint, string? ClientId, string? CallbackUrl,
    string? ProtectedClientSecret, string? SamlSingleSignOnUrl, string? SamlSigningCertificatePem, string? GroupsClaim, string HttpClientName);

/// Email is null if the provider sent none: each caller decides what it accepts instead.
internal sealed record UpstreamIdentity(
    string Subject, string? Email, string? PreferredUserName, string? Name, bool EmailVerified, string? HostedDomain,
    bool MultiFactor, IReadOnlyCollection<string>? Groups);

internal sealed class OidcUpstream
{
    public Task<OperationResult<string>> BuildChallengeAsync(UpstreamProvider provider, string state, string nonce, string verifier, string? loginHint, bool forceAuthentication, CancellationToken ct);
    public Task<OperationResult<UpstreamIdentity>> ReadIdentityAsync(UpstreamProvider provider, string code, string verifier, string nonce, CancellationToken ct);
}
internal sealed class SamlUpstream
{
    public bool IsConfigured { get; }   // AuthCenter has its own certificate
    public OperationResult<string> BuildChallenge(UpstreamProvider provider, string requestId, string relayState, bool forceAuthentication);
    public Task<OperationResult<UpstreamIdentity>> ReadIdentityAsync(UpstreamProvider provider, string requestId, string samlResponse, CancellationToken ct);
}
// FederationMetadataCache.GetAsync/FetchAsync gain the HTTP client name.
// FederationMetadataCache.OrganizationHttpClientName = "OrganizationFederation", registered with CreatePublicOnlyHandler, 15 s.
```

- `FederationService` conserva el estado (`FederationTransaction`), la auditoría, los grupos y los códigos de error de hoy, incluido `OIDC_CLAIMS_INCOMPLETE` sin `email`.

- [ ] **Step 1:** Ejecutar `Federation` y `Saml` y anotar cuántas pasan.
- [ ] **Step 2:** Mover el código a las clases nuevas y que `FederationService` las use.
- [ ] **Step 3:** Ejecutar lo mismo. Expected: el mismo número, ninguna modificada (`git diff --stat tests` vacío).
- [ ] **Step 4:** Commit: `refactor: separate the federation protocols from who owns the provider`

---

### Task 2: Una sesión que sólo vale en una empresa

**Files:**
- Create: `OrganizationSignOn.cs`, `OrganizationSignOnConnection.cs`, sus configuraciones de EF, migración `AddOrganizationSignOn`, `AllowsOrganizationSessionAttribute.cs`
- Modify: `RefreshToken.cs`, `ApplicationRegistrationSettings.cs`, `AuthenticationContext.cs`, `ISsoAccessGate.cs`, `SsoAccessGate.cs`, `RefreshTokenService.cs`, `AuthenticationSessionIssuer.cs`, `TokenService.cs`, `MfaPendingTokenValidationResult.cs`, `AuthService.cs`, `OAuthAuthorizationService.cs`, `FirstPartySessionCheck.cs`, `LastingCredentials.cs` (`OpenSession`), `UiSessionController.cs`, `OAuthController.cs`, `InvitationAcceptance.cs`
- Test: `tests/AuthCenter.IntegrationTests/OrganizationSessionTests.cs`

**Interfaces**
- Produces:

```csharp
public class OrganizationSignOn : IVersionedEntity        // key OrganizationId, cascade
{
    public Guid OrganizationId; public long Version;
    public bool IsActive; public bool IsRequired; public bool CountsAsSecondFactor;
    public DateTime CreatedAt; public DateTime? UpdatedAt; public DateTime? ActivatedAt;
}
public class OrganizationSignOnConnection                 // unique (OrganizationId, IsLive)
{
    public Guid Id; public Guid OrganizationId; public bool IsLive;
    public FederationProtocol Protocol; public string Issuer;                    // 500
    public string? ClientId; public string? ProtectedClientSecret;               // 300, 4000
    public string? SamlSingleSignOnUrl; public string? SamlSigningCertificatePem; // 1000, 10000
    public DateTime CreatedAt; public DateTime? TestedAt; public string? TestedEmail; // 256
}
// RefreshToken.OrganizationId (Guid?, no foreign key): who opened the session; null for a normal one.
// ApplicationRegistrationSettings.AdmitsOrganizationPeople (bool, default true)

public sealed record AuthenticationContext(IReadOnlyList<string> Methods, AuthenticationAssuranceLevel Assurance, Guid? OrganizationId = null);
// SsoSessionInfo gains Guid? OrganizationId = null; OpenSession gains Guid? OrganizationId.
// GenerateMfaPendingToken(..., Guid? organizationId = null); MfaPendingTokenValidationResult gains Guid? OrganizationId = null.
// ISsoAccessGate.RefusesPasswordAsync is renamed RequiresSignInAsync: also true for a session of another organization.

/// Endpoints that a session opened by an organization's provider may call. Without it they see nobody signed in.
[AttributeUsage(AttributeTargets.Method)] public sealed class AllowsOrganizationSessionAttribute : Attribute;
```

Reglas:
- **Puerta:** si `session.OrganizationId` no es nulo y no es el de la aplicación, `SignInAgain` con motivo `OrganizationSession`, antes de mirar políticas.
- **Rutas:** `FirstPartySessionCheck` responde falso a una sesión de empresa si `http.GetEndpoint()` no lleva la marca. La llevan, y nada más: en `UiSessionController`, `Current`, `Login`, `Register`, `MagicLink`, `VerifyMfa`, `PasskeyOptions`, `PasskeyComplete`, `DiscoverFederation`, `StartFederation`, `CompleteFederation`, `ForcedChange`, `Join`, `Logout`, `DescribeInvitation` y `AcceptInvitation`; en `OAuthController`, `Authorize`, `AuthorizePost`, `GetInteractionContext`, `GetInteraction`, `CompleteAuthorization`, `BeginStepUp`, `GetPendingDestination`, `AuthorizationResponsePage` y las cinco de cierre de sesión.
- `StartFederation` con `link: true` e invitaciones que no sean a una aplicación de esa empresa tratan la sesión como ninguna.
- **Segundo factor:** el testigo pendiente lleva la empresa y la sesión que sale de él también. Una entrada de empresa nunca crea inscripciones: donde hoy saldría `MFA_SETUP_REQUIRED` o `PASSKEY_ENROLLMENT_REQUIRED`, sale `ORGANIZATION_SECOND_FACTOR_REQUIRED`.
- **Misma cuenta, mismo navegador:** `ContinueBrowserSessionAsync` copia `OrganizationId` de la entrada nueva, también cuando es nulo.
- **Duración:** `RefreshTokenService.OrganizationSessionLifetime = TimeSpan.FromHours(24)`. Con empresa, `ExpiresAt` de la sesión no pasa de `AuthenticatedAt` más eso, tampoco al continuar una anterior, y `AbsoluteExpiresAt` de los tokens OAuth que salen de ella tampoco.

- [ ] **Step 1: Pruebas que fallan.** La sesión se abre de la forma normal y se marca en la base (`ConfineAsync(person, organizationId)` en el archivo de pruebas), para no depender de la Task 4.

```csharp
EveryEndpoint_RefusesAnOrganizationSession_UnlessItIsListed()
// Recorre EndpointDataSource. El conjunto de rutas con la marca es exactamente la lista de arriba, escrita en la prueba.
// Cada ruta con [Authorize] y sin la marca, salvo las de OAuthBearer, responde 401 a esa sesión; una sesión normal no recibe 401.
OrganizationSession_OpensItsApplication()                 // authorize con prompt=none devuelve code
OrganizationSession_AsksAgainElsewhere(target)            // otra empresa, interna y panel: prompt=none → login_required; interacción → requiresReauthentication true y LOGIN_REQUIRED
OrganizationSession_AsksAgainElsewhere_BySaml()           // NoPassive
OrganizationSession_StaysConfined_AfterTotp()             // step-up con TOTP propio: la fila sigue con OrganizationId
OrganizationSession_WithoutSecondFactor_EnrollsNothing()  // la aplicación lo exige: ORGANIZATION_SECOND_FACTOR_REQUIRED y ninguna UserMfaCredential nueva
NormalSignIn_LiftsIt_AndOrganizationSignInPutsIt()        // mismo sid, OrganizationId null y de vuelta
OrganizationSession_CannotLink_NorAcceptForOthers()       // start con link:true → FEDERATION_LINK_REQUIRES_SESSION; invitación de otra empresa y de equipo → sin sesión; de la suya → aceptada
OrganizationSession_LastsADay()                           // ExpiresAt y AbsoluteExpiresAt == AuthenticatedAt + 24 h; refrescar a las 25 h → invalid_grant
```

- [ ] **Step 2:** Ejecutar `OrganizationSessionTests`. Expected: no compila, faltan los miembros.
- [ ] **Step 3:** Entidades, configuración y migración. `dotnet ef migrations add AddOrganizationSignOn --project src/AuthCenter.Infrastructure --startup-project src/AuthCenter.Api`. Revisar que sólo crea dos tablas y añade dos columnas, una con valor por defecto `1`.
- [ ] **Step 4:** Las reglas.
- [ ] **Step 5:** Ejecutar `OrganizationSessionTests`, `OutsidePasswordSession`, `SingleSignOn`, `OAuthFlow`, `SecondFactor`, `Invitation`, `ExternalApplication` y `SqlServerHardening`. Expected: PASS.
- [ ] **Step 6:** Commit: `feat: keep a session opened by an organization inside its applications`

---

### Task 3: Configurar, probar y activar

**Files:**
- Create: `OrganizationSignOnService.cs`, `OrganizationSignOnRules.cs`, `src/AuthCenter.Application/Interfaces/IOrganizationSignOnService.cs`, `src/AuthCenter.Contracts/{Requests,Responses}/Organizations/OrganizationSignOn*.cs`, `src/AuthCenter.Api/Controllers/OrganizationSignOnController.cs`
- Modify: `FederationService.Hosted.cs`, `FederationController.cs`, `OrganizationSettings.cs`, `OrganizationRequestValidators.cs`, `OrganizationResponses.cs`, `RateLimitingExtensions.cs`, `EventTypes.cs`, `AdminApiMetadataController.cs`, `OrganizationActivity.cs`, `OrganizationDomainService.cs`, `InfrastructureServiceExtensions.cs`, `appsettings.json`
- Test: `OrganizationSignOnTests.cs`, `OrganizationIsolationTests.cs` (añadir la configuración a `CreateOrganizationWithEverythingAsync`), `FederationTestDoubles.cs` (registrar también `OrganizationHttpClientName`; `FakeUpstreamUser` gana `PreferredUserName` y `HostedDomain`)

**Interfaces**
- Consumes: `OidcUpstream`, `SamlUpstream`, `OrganizationDomains.VerifiedAsync`, `DomainNames.Covers`, `FederationDomains.OfEmail`, `BrowserBinding`.
- Produces:

```csharp
public interface IOrganizationSignOnService
{
    Task<OrganizationSignOnDto> GetAsync(OrganizationAccess access, CancellationToken ct = default);
    Task<OperationResult<OrganizationSignOnDto>> SaveConnectionAsync(OrganizationAccess access, SaveSignOnConnectionRequest request, CancellationToken ct = default);
    Task<OperationResult<StartFederationResponse>> StartTestAsync(OrganizationAccess access, string browserBinding, CancellationToken ct = default);
    Task<OperationResult<SignOnTestDto>> CompleteTestAsync(OrganizationAccess access, string handle, string? browserBinding, CancellationToken ct = default);
    Task<OperationResult<OrganizationSignOnDto>> ActivateAsync(OrganizationAccess access, SignOnOptionsRequest request, CancellationToken ct = default);
    Task<OperationResult<OrganizationSignOnDto>> ChangeOptionsAsync(OrganizationAccess access, SignOnOptionsRequest request, CancellationToken ct = default);
    Task<OperationResult<OrganizationSignOnDto>> DeactivateAsync(OrganizationAccess access, CancellationToken ct = default);
}
// SaveSignOnConnectionRequest { Protocol, Issuer, ClientId, ClientSecret, SamlSingleSignOnUrl, SamlSigningCertificatePem, Version }
// SignOnOptionsRequest { IsRequired, CountsAsSecondFactor, AdmittingApplicationIds[], Version }
// OrganizationSignOnDto { IsAvailable, SamlAvailable, IsActive, IsRequired, CountsAsSecondFactor, Version, VerifiedDomains[], Live, Draft,
//   CallbackUrl, SamlEntityId, SamlAcsUrl, Applications[{ Id, Name, AdmitsOrganizationPeople }] }
// Live/Draft { Protocol, Issuer, ClientId, HasClientSecret, SamlSingleSignOnUrl, CertificateExpiresAt, TestedAt, TestedEmail }
// SignOnTestDto { Succeeded, Email, Name, ErrorCode }

internal static class OrganizationSignOnRules
{
    /// The live connection that lets people in now: switched on, active, and of an active organization.
    public static Task<OrganizationSignOnConnection?> LiveAsync(AuthCenterDbContext db, OrganizationSettings settings, Guid organizationId, CancellationToken ct);
    /// The address that an identity counts with, or the code of why it does not count.
    public static (string? Email, string? ErrorCode) Accept(OrganizationSignOnConnection connection, UpstreamIdentity identity, IReadOnlyCollection<string> verifiedDomains);
}
```

- Rutas bajo `api/organizations/{organizationId:guid}/sign-on`: `GET` (miembro); `PUT connection`, `POST test`, `POST test/complete`, `POST activate`, `PUT options`, `POST deactivate` (administrador). Las cuatro que no son de prueba piden la prueba de identidad `organization.sign-on.change`. Límite `organization-sign-on-change`: 30 por hora y persona.
- Regreso OIDC: `GET /api/federation/oidc/callback/{organizationId:guid}`. Una transacción de otra empresa, o interna, en esa ruta da `FEDERATION_STATE_INVALID`, y al revés. SAML usa el ACS de hoy.
- `FederationTransaction` gana `OrganizationId`, `ConnectionId` y `TestedByUserId`. Una prueba vuelve a `/empresas/{organizationId}/inicio-de-sesion?prueba=<handle>`.
- Errores 409: `SIGN_ON_NOT_AVAILABLE` (apagado), `SIGN_ON_NEEDS_DOMAIN`, `SIGN_ON_NOT_TESTED`, `SIGN_ON_NOT_CONFIGURED`, `SIGN_ON_IN_USE` (quitar el último dominio verificado). 400: `INVALID_SIGN_ON_CONNECTION`.
- `Accept`: `ORGANIZATION_EMAIL_MISSING`, `ORGANIZATION_EMAIL_NOT_ALLOWED`, `ORGANIZATION_GOOGLE_ACCOUNT_REQUIRED`. El correo es `Email` o, si falta, `PreferredUserName` cuando `OfEmail` lo reconoce. `EmailVerified` no se mira: manda el dominio. Con emisor `https://accounts.google.com`, `HostedDomain` tiene que estar cubierto por un dominio verificado.
- Auditoría: `ORGANIZATION_SIGN_ON_{SAVED,TESTED,ACTIVATED,CHANGED,DEACTIVATED}`, visibles en «Actividad». Los cuatro cambios se avisan por correo a los administradores, encolados tras confirmar la transacción.

- [ ] **Step 1: Pruebas que fallan.**

```csharp
Save_KeepsTheSecret_AndNeverShowsIt()           // GET: HasClientSecret true; el valor no está en ninguna respuesta ni en AuditLogs; guardar con secreto vacío lo conserva
Save_Refuses(connection)                        // http; sin secreto OIDC; certificado que no lo es; emisor = Jwt:Issuer; emisor https://login.microsoftonline.com/9188040d-6c67-4c5b-b112-36a304b66dad/v2.0
Activate_NeedsADomain_AndATest()                // SIGN_ON_NEEDS_DOMAIN; SIGN_ON_NOT_TESTED; tras guardar otra vez, SIGN_ON_NOT_TESTED de nuevo
Test_ShowsWhoCame_AndSignsNobodyIn(protocol)    // OIDC y SAML: correo y nombre; ninguna cuenta, sesión ni vinculación nueva
Test_FromAnotherBrowser_OrAdministrator_IsRefused()
Test_SaysWhy(identity, code)                    // los tres códigos de Accept
Draft_LeavesTheLiveOneAlone()                   // con SSO activo, guardar otra conexión no cambia LiveAsync; al activar la sustituye y no queda borrador
Activate_OpensOnlyTheChosenApplications()       // AdmitsOrganizationPeople según AdmittingApplicationIds; un id de otra empresa → APPLICATION_NOT_FOUND y nada cambia
LastVerifiedDomain_StaysWhileActive()           // SIGN_ON_IN_USE; con otro verificado, se quita
Callback_OfAnotherOrganization_IsRefused()      // FEDERATION_STATE_INVALID en los dos sentidos, sin llamar al token endpoint (TokenRequests == 0)
PrivateAddress_IsNeverVisited()                 // OrganizationHttpClientName contra https://10.0.0.1 falla aunque se permitan redes privadas
SwitchedOff_SavesNothing()                      // SIGN_ON_NOT_AVAILABLE, GET con IsAvailable false
CertificateExpiry_IsShown()                     // CertificateExpiresAt == NotAfter del PEM
```

- [ ] **Step 2:** Ejecutar `OrganizationSignOnTests`. Expected: FAIL, 404 en las rutas.
- [ ] **Step 3:** Implementar. El secreto usa el mismo protector que `FederationService._secrets`.
- [ ] **Step 4:** Ejecutar `OrganizationSignOn`, `OrganizationIsolation`, `OrganizationDomain`, `OrganizationActivity`, `Federation` y `AdminConsoleContract`. Expected: PASS.
- [ ] **Step 5:** Commit: `feat: let organizations set up and test their own identity provider`

---

### Task 4: Entrar con el proveedor de la empresa

**Files:**
- Create: `OrganizationSignOnIdentities.cs`
- Modify: `FederationService.{cs,Hosted.cs}`, `ExternalApplicationEntry.cs`, `AuthenticationSessionIssuer.cs`, `ApplicationJoinService.cs`, `SsoAccessGate.cs`, `OAuthAuthorizationService.cs`, `ApplicationService.cs`, `AccountManagementService.cs`
- Test: `OrganizationSignInTests.cs`

**Interfaces**
- Consumes: `OrganizationSignOnRules.{LiveAsync,Accept}`, `AuthenticationContext.OrganizationId`, `IAuthService.CompleteFederatedSignInAsync`.
- Produces:

```csharp
internal sealed class OrganizationSignOnIdentities
{
    public static string ProviderKey(Guid organizationId) => $"Organization:{organizationId:N}";
    /// SHA-256 in hexadecimal of issuer, line feed and subject: another provider of the same organization never matches, and any length fits.
    public static string SubjectKey(string issuer, string subject);
    public Task<OperationResult<ApplicationUser>> ResolveAsync(Organization organization, OrganizationSignOnConnection connection, UpstreamIdentity identity, CancellationToken ct);
}
// ExternalApplicationEntry.CheckSignInAsync, CheckAsync and EnterAsync gain `Guid? provedByOrganizationId = null`.
```

- **Descubrir y empezar:** si la aplicación es de una empresa, `DiscoverAsync` mira `LiveAsync` y si `OfEmail` está cubierto por un dominio verificado; `Provider` es `{ Id = connection.Id, Name = nombre de la empresa }`. `StartAsync` exige ese mismo `Id`. `FederationAvailable` y `domain_hint` siguen la misma regla; `idp` también.
- **Cuenta:** igual que `ResolveFederatedUserAsync` (vinculada, con correo confirmado o nueva con `EmailConfirmed`), sin grupos y sin dar acceso. `ResolveFederatedUserAsync` conserva su rechazo a aplicaciones de empresas.
- **Entrar sin invitación:** `CheckAsync` admite a quien trae `provedByOrganizationId` igual a la empresa de la aplicación si `AdmitsOrganizationPeople`, aunque sea sólo con invitación. No cuenta como invitado: un acceso retirado lo sigue impidiendo. `AllowedEmailDomains` y el límite de pruebas se aplican como hoy.
- **Autenticación:** `fed`; con `CountsAsSecondFactor`, `fed mfa` y nivel `Mfa`. Siempre con `OrganizationId`.
- El portal muestra la vinculación con el nombre de la empresa.

- [ ] **Step 1: Pruebas que fallan**, con entradas completas por `/oauth/authorize`, el proveedor simulado y el consentimiento.

```csharp
NewPerson_EntersAfterAccepting(protocol)        // OIDC y SAML: cuenta confirmada, sin contraseña; sin acceso hasta aceptar; la sesión lleva OrganizationId; amr "fed"
ExistingPerson_IsLinked_AndTold()               // misma cuenta, un correo de aviso; la segunda entrada no manda otro
UnconfirmedAccount_IsNotLinked()                // ACCOUNT_LINKING_REQUIRED
Email_Counts(email, entersOrNot)                // "Ana@MX.Acme.com" sí; "ana@falsoacme.com" no; sólo PreferredUserName "ana@acme.com" sí; "ana" no
LinkedPerson_WithAnEmailThatNoLongerCounts_IsRefused()
WithdrawnPerson_DoesNotComeBack()               // ACCESS_DENIED
InviteOnly_FollowsItsSwitch()                   // AdmitsOrganizationPeople true entra; false → ACCESS_DENIED; false e invitada, entra
TestingLimit_StillCounts()                      // APPLICATION_TEST_LIMIT_REACHED
SecondFactor_IsWhatTheOrganizationSays()        // con la opción: acr mfa y no se pide TOTP; sin ella y con TOTP propio: se pide y la sesión sigue limitada
SameSubject_OfAnotherIssuer_IsAnotherPerson()   // cambiar de proveedor no reutiliza la vinculación
ProviderOfA_NeverOpensB()                       // la persona tiene acceso a B: tras entrar por A, B responde login_required
LostDomain_SuspendedOrganization_AndSwitchOff_StopIt()   // discover → federated false; un regreso ya empezado tampoco entra
```

- [ ] **Step 2:** Ejecutar `OrganizationSignInTests`. Expected: FAIL, `federated` es falso.
- [ ] **Step 3:** Implementar.
- [ ] **Step 4:** Ejecutar `OrganizationSignIn`, `OrganizationSession`, `Federation`, `ExternalApplication`, `Invitation`, `ApplicationJoin` y `DeletedAccount`. Expected: PASS.
- [ ] **Step 5:** Commit: `feat: sign people in with the identity provider of their organization`

---

### Task 5: Sólo se entra así

**Files:**
- Modify: `OrganizationSignOnRules.cs`, `SsoAccessGate.cs`, `AuthService.cs` (`RequireAccessAsync`, `RegisterAsync`), `PasskeyService.cs`, `InvitationAcceptance.cs`, `OrganizationDomainReview.cs`
- Test: `OrganizationSignOnRequiredTests.cs`

**Interfaces**
- Produces:

```csharp
// In OrganizationSignOnRules:
/// Whether this person may enter the applications of the organization only with its provider.
public static Task<bool> IsRequiredAsync(AuthCenterDbContext db, OrganizationSettings settings, Guid organizationId, Guid userId, CancellationToken ct);
```

- Es obligatorio si hay conexión activa, `IsRequired`, y el correo de la cuenta **o** el de cualquiera de sus vinculaciones `ProviderKey(organizationId)`, también las desvinculadas, está en un dominio verificado.
- **La puerta es la que decide:** en una aplicación de esa empresa, una sesión sin su `OrganizationId` da `SignInAgain` con motivo `OrganizationSignInRequired`. Si se pide nivel de passkey, `Denied`: esa sesión no lo alcanza nunca.
- **El aviso temprano:** contraseña, enlace, passkey y registro responden `ORGANIZATION_PROVIDER_REQUIRED` en vez de abrir una sesión que no sirve. Sólo después de demostrar la contraseña, el enlace o la passkey, para no revelar quién tiene cuenta; por eso pedir un enlace contesta como hoy. En el registro basta el dominio del correo.

- [ ] **Step 1: Pruebas que fallan.**

```csharp
OtherWaysIn_AreRefused(method)                  // contraseña, enlace, passkey y registro → ORGANIZATION_PROVIDER_REQUIRED; con contraseña errónea, INVALID_CREDENTIALS como siempre
OpenSession_AsksForTheProvider()                // sesión normal previa: prompt=none → login_required
ChangedEmail_IsStillRequired()                  // entró por SSO, cambió su correo a gmail.com y desvinculó: sigue obligada
OutsideGuest_EntersNormally()                   // invitada con otro dominio
OtherApplications_DoNotMind()                   // la misma persona entra con contraseña en otra empresa y en una interna
PasskeyLevel_IsDenied_NotLooped()               // acr_values=urn:authcenter:acr:phr → access_denied
Refresh_OfAnEarlierGrant_GoesOn()               // activar la exigencia no corta los tokens ya dados
LostDomain_LiftsIt_AndTheNoticeSaysSo()         // entra con contraseña; el correo de dominio perdido menciona el inicio de sesión de la empresa
Invitation_ToAnEmployee_GoesThroughTheProvider()
AdministratorOfTheOrganization_StillOpensThePanel()   // con contraseña y segundo factor, y puede desactivarlo
```

- [ ] **Step 2:** Ejecutar `OrganizationSignOnRequired`. Expected: FAIL.
- [ ] **Step 3:** Implementar.
- [ ] **Step 4:** Ejecutar la suite de integración completa: `dotnet test tests/AuthCenter.IntegrationTests`. Expected: PASS.
- [ ] **Step 5:** Commit: `feat: let organizations require their identity provider`

---

### Task 6: El login hospedado

**Files:**
- Modify: `src/AuthCenter.Api/wwwroot/login.html`, `wwwroot/assets/{login,invitation,portal}.js`
- Test: `tests/AuthCenter.HostedUi.Tests/e2e/login.spec.mjs`, `accessibility.spec.mjs`

- Textos por código (`federationMessages` y el error de contraseña, enlace y passkey):

| Código | Texto |
|---|---|
| `ORGANIZATION_PROVIDER_REQUIRED` | Tu empresa pide entrar con su propio acceso. |
| `ORGANIZATION_EMAIL_NOT_ALLOWED` | La cuenta que elegiste no es de tu empresa. Prueba con la del trabajo. |
| `ORGANIZATION_EMAIL_MISSING` | El acceso de tu empresa no nos dio tu correo. Avisa a quien lo administra. |
| `ORGANIZATION_GOOGLE_ACCOUNT_REQUIRED` | Entra con la cuenta de Google de tu empresa, no con una personal. |
| `ORGANIZATION_SECOND_FACTOR_REQUIRED` | Esta aplicación pide un segundo factor y el acceso de tu empresa no lo incluye. Avisa a quien lo administra. |

- `ORGANIZATION_PROVIDER_REQUIRED` enseña además el botón «Entrar con el acceso de {empresa}», que usa `federate({ email })`.
- El botón de passkey sigue a la vista: no se sabe a quién se le exige hasta que se identifica.

- [ ] **Step 1: Pruebas que fallan**, con las respuestas de `discover`, `start` y `login` simuladas con `page.route`, como hace `confirmation.spec.mjs`: el correo de la empresa lleva a la dirección del proveedor; cada código enseña su texto; el botón aparece y funciona con teclado; una sesión de empresa que abre `/portal` ve el inicio de sesión una vez, sin bucle; axe sin fallos.
- [ ] **Step 2:** `npx playwright test login accessibility --trace off` en `tests/AuthCenter.HostedUi.Tests`. Expected: FAIL.
- [ ] **Step 3:** Implementar. Mirar las pantallas a 320 px y en escritorio.
- [ ] **Step 4:** Repetir. Expected: PASS.
- [ ] **Step 5:** Commit: `feat: explain the sign-in of organizations in the hosted login`

---

### Task 7: La página del panel

**Files:**
- Create: `src/AuthCenter.Admin/src/organizations/sign-on/{SignOnPage.tsx,ConnectionForm.tsx,signOn.ts,useSignOn.ts,signOn.test.ts}`, `src/AuthCenter.Admin/e2e/organization-sign-on.spec.ts`
- Modify: `OrganizationsRouter.tsx`, `OrganizationShell.tsx`, `applications/AccessPage.tsx`, `domains/DomainsPage.tsx`, `activity/activity.ts`, `features/organizations/OrganizationDetailPage.tsx`, `e2e/accessibility.spec.ts`; en la API, `UpdateApplicationAccessRequest` y su respuesta ganan `AdmitsOrganizationPeople`, y el detalle de empresa de la consola, `SignOn: "Off" | "Optional" | "Required"`

- Ruta `inicio-de-sesion`, con `lazy`. Sección «Inicio de sesión» junto a «Dominios»; no aparece si `isAvailable` es falso.
- Los cuatro pasos del diseño. Cada uno dice qué falta para el siguiente.
- `signOn.ts` contiene lo que se prueba sin navegador: `presets: Record<"entra" | "okta" | "google" | "other", Preset>` (protocolo sugerido, ejemplo de emisor, dónde está cada dato en ese proveedor), `nextStep(signOn)` y `certificateWarning(expiresAt, now)`, que avisa desde 30 días antes.
- «Sólo se entra así» explica a quién alcanza antes de guardar, y «Nuestro proveedor ya pide segundo factor», que AuthCenter no lo comprueba.
- El resultado de la prueba se lee de `?prueba=`, se canjea una vez y se quita de la dirección.

- [ ] **Step 1: Pruebas que fallan.** `signOn.test.ts`: `nextStep` en los cuatro estados; aviso a 30 días sí, a 31 no, caducado con otro texto. `organization-sign-on.spec.ts`: recorrido completo con la API simulada, como `organization-domains.spec.ts`; lector sin botones; borrador junto a uno activo; prueba fallida con su motivo; recargar tras la prueba no la repite; sin desplazamiento horizontal a 320 px; axe.
- [ ] **Step 2:** En `src/AuthCenter.Admin`: `npm run test -- signOn` y `npx playwright test organization-sign-on --trace off`. Expected: FAIL.
- [ ] **Step 3:** Implementar.
- [ ] **Step 4:** `npm run lint && npm run typecheck && npm run test:coverage && npm run build && npm run budget`, y las pruebas de navegador. Expected: PASS, dentro de 110/45/155 KB.
- [ ] **Step 5:** Commit: `feat: add the sign-in page to the organizations panel`

---

### Task 8: Guías y puesta en marcha

**Files:**
- Modify: `wwwroot/guia-empresas.html`, `wwwroot/tratamiento-de-datos.html`, `README.md`, `docs/architecture.md`, `docs/authentication-flow.md`, `docs/operations/{RUNBOOKS,OWNER-ACTIONS}.md`, `OKTA-LEVEL-ROADMAP.md`, `docs/superpowers/specs/2026-12-27-organization-self-service-design.md` (restricción 5 apunta al diseño nuevo)
- Test: `PublicSiteTests.cs`

- **Guía de empresas:** conectar Entra, Okta y Google; qué cambia para los empleados; que una baja tarda hasta 24 horas; qué hacer si el proveedor falla. La sección sólo sale con `SignOnEnabled`, con el mismo mecanismo de bloques de `SitePages`.
- **Tratamiento de datos:** qué se recibe del proveedor de la empresa. Cambia su versión y su fecha, como pide OPS-19. Lo revisa el dueño.
- **OPS-22, para el dueño:** (1) aplicar `AddOrganizationSignOn` antes de desplegar; (2) desplegar apagado; (3) comprobar que `Saml__*` está configurado en producción, o sólo habrá OIDC; (4) `Organizations__SignOnEnabled=true`; (5) ensayar con una empresa propia y un proveedor real de cada tipo: Entra, Okta y Google; (6) exigirlo, comprobar que la contraseña ya no sirve y apagarlo desde el panel.
- **Runbook:** «Una empresa no puede entrar con su proveedor»: qué mirar y cómo desactivarlo desde el panel; el interruptor general, que también levanta la exigencia a todas.
- Corregir de paso lo que ya es falso: OPS-19 y el roadmap dicen que el autoservicio está apagado, y el 2027-01-02 está encendido en producción.

- [ ] **Step 1: Prueba que falla** en `PublicSiteTests`: la guía trae la sección con `SignOnEnabled` y no la trae sin él.
- [ ] **Step 2:** Ejecutar `PublicSite`. Expected: FAIL.
- [ ] **Step 3:** Escribir los textos.
- [ ] **Step 4:** Ejecutar `PublicSite` y después todo lo que corre CI. Expected: PASS.
- [ ] **Step 5:** Commit: `docs: explain how organizations sign in with their own provider`
