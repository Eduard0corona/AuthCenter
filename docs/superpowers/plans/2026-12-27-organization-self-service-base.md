# Autoservicio, entrega 1 («Base») Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Una persona crea su empresa en `/empresas` y administra a sus miembros; el administrador de AuthCenter ve, suspende y recupera empresas; ninguna empresa alcanza a otra. Todo desplegable con el autoservicio apagado.

**Architecture:** Una empresa (`Organization`) es dueña opcional de un `ApplicationSystem`; sin dueña, la aplicación es interna y no cambia. Las rutas de empresa cuelgan de `/api/organizations/{organizationId}` y las autoriza un único atributo que lee la pertenencia de la base. Las aplicaciones externas quedan de sólo lectura para la consola con una protección en `AuthCenterDbContext`, no controlador por controlador. El panel es una segunda compilación de `src/AuthCenter.Admin`, con sus mismos componentes.

**Tech Stack:** .NET 10, EF Core (SQL Server), ASP.NET Identity, FluentValidation, xUnit; React 19, TypeScript, Vite, TanStack Query, vitest, Playwright.

**Spec:** `docs/superpowers/specs/2026-12-27-organization-self-service-design.md`

## Global Constraints

- El autoservicio viene **apagado**. Apagado, no se crean empresas; las existentes siguen funcionando.
- «Las pruebas actuales de aplicaciones internas pasan sin modificarse.» Si una falla, se corrige el código. Excepción: listas de permisos o de metadatos que enumeran todo.
- Los permisos `AUTHCENTER_*` siguen siendo globales; ningún miembro los recibe por serlo.
- Un recurso de otra empresa responde 404, igual que uno inexistente.
- Límite de esta entrega: 3 empresas por persona, configurable. Los de aplicaciones, miembros e invitaciones llegan con lo que limitan (entregas 2 y 4).
- El nombre de una empresa no puede contener enlaces ni la palabra AuthCenter.
- Base de datos: sólo cambios aditivos. Producción no ejecuta el seeder, así que la migración crea también los datos.
- CSP `default-src 'self'`: sin scripts ni estilos en línea.
- Interfaz y correos nuevos en español; mensajes de error de la API en inglés, como los actuales.
- Código, comentarios y commits en inglés. Toda operación de empresa queda en `AuditLogs` con empresa y actor, en la misma transacción que el cambio.
- Sin MediatR ni minimal APIs para datos: controladores, servicios y `OperationResult<T>`.

## Alcance de esta entrega

- **Equipo:** ver miembros, cambiar su papel y quitarlos. **Añadir** compañeros es la invitación, que el diseño pone en la entrega 4; hasta entonces sólo entra quien crea la empresa y quien nombre el administrador de AuthCenter.
- **No aparecen** en el panel aplicaciones, dominios ni actividad, ni dominios en la consola: llegan con sus entregas y no se muestran secciones vacías.
- **Correo del operador:** su ajuste llega en la entrega 3, con el primer aviso que lo usa.

## Review Focus

1. Alguien acepta entrar al panel y abandona al configurar el segundo factor: no debe quedar con acceso, y al volver se le pregunta otra vez (Task 2).
2. Nombres legítimos con puntos o acentos («Peñafiel S.A. de C.V.») se admiten; `acme.com` y `Auth-Center` no (Task 1).
3. Doble clic en «Crear empresa»: una sola empresa (Task 3).
4. El administrador guarda los accesos de alguien que ya tiene una aplicación externa sin tocarla: debe poder guardar (Task 5).
5. A alguien lo retiran con el panel abierto: ve que ya no pertenece a la empresa, sin error genérico ni bucle de login (Task 7).

## Preparación

El contenedor de trabajo no trae .NET. Antes de la Task 1:

```bash
apt-get update && apt-get install -y dotnet-sdk-10.0 && dotnet tool restore && dotnet build
```

Las pruebas `[RelationalFact]` necesitan SQL Server y `AUTHCENTER_RELATIONAL_TEST_CONNECTION` (imagen y contraseña como en `.github/workflows/ci.yml`). Si aquí no arranca, aparecen como omitidas: decirlo y exigirlas en verde en CI antes de cerrar la tarea.

## Archivos

| Archivo | Responsabilidad |
|---|---|
| `src/AuthCenter.Domain/Entities/{Organization,OrganizationMember}.cs`, `Enums/{OrganizationStatus,OrganizationMemberRole}.cs`, `Common/OrganizationNameRules.cs` | Modelo y regla del nombre |
| `src/AuthCenter.Infrastructure/Services/Organizations/` | `OrganizationAccessService` (quién puede), `OrganizationService` (lo que hace un miembro), `OrganizationAdministrationService` (lo que hace el administrador), `OrganizationStatusChanges` (apagar y restaurar aplicaciones), `OrganizationLock` |
| `src/AuthCenter.Infrastructure/Services/ApplicationJoinService.cs` | Una cuenta existente entra a una aplicación abierta |
| `src/AuthCenter.Infrastructure/Persistence/ExternalApplicationWriteGuard.cs` | Aplicaciones externas de sólo lectura |
| `src/AuthCenter.Api/Authorization/OrganizationAccessAttribute.cs` | El único punto de autorización de las rutas de empresa |
| `src/AuthCenter.Api/Controllers/{Organizations,OrganizationAdministration}Controller.cs` | API del panel y de la consola |
| `src/AuthCenter.Admin/organizations.html`, `vite.organizations.config.ts`, `src/organizations/` | Panel `/empresas` |
| `src/AuthCenter.Admin/src/features/organizations/` | Sección «Empresas» de la consola |

---

### Task 1: Modelo, permisos y aplicación del panel

**Files:**
- Create: los de dominio de la tabla; `src/AuthCenter.Infrastructure/Persistence/Configurations/OrganizationConfiguration.cs`; migración `AddOrganizations`
- Modify: `ApplicationSystem.cs`, `AuditLog.cs` y sus configuraciones; `DomainConstants.cs`; `AuthCenterDbContext.cs` (`Organizations`, `OrganizationMembers`); `AuthCenterSeeder.cs`; `ApplicationService.cs`; `AdminApiMetadataController.cs`
- Test: `tests/AuthCenter.UnitTests/Validators/OrganizationNameRulesTests.cs`, `tests/AuthCenter.IntegrationTests/OrganizationModelTests.cs`

**Interfaces — Produces:**

```csharp
public enum OrganizationStatus { Active, Suspended, Closed }
public enum OrganizationMemberRole { Administrator, Reader }

public class Organization : IVersionedEntity   // Id, Version, Name (100), Status, StatusReason (500, null),
                                               // StatusChangedAt, CreatedAt, CreatedByUserId,
                                               // AcceptedTermsVersion (50), AcceptedTermsAt, Members
public class OrganizationMember : IVersionedEntity   // Id, Version, OrganizationId, UserId, Role, CreatedAt, Organization, User
ApplicationSystem.OrganizationId : Guid?             // null = interna
ApplicationSystem.DeactivatedWithOrganization : bool // la apagó la suspensión o el cierre
AuditLog.OrganizationId : Guid?

public static bool OrganizationNameRules.IsAllowed(string? name)
DomainConstants.SystemCodes.Organizations       = "AUTHCENTER_ORGANIZATIONS"
DomainConstants.Permissions.OrganizationsRead   = "AUTHCENTER_ORGANIZATIONS_READ"
DomainConstants.Permissions.OrganizationsWrite  = "AUTHCENTER_ORGANIZATIONS_WRITE"
```

- [ ] **Step 1: Prueba que falla del nombre**

```csharp
[Theory]
[InlineData("Acme", true)] [InlineData("Peñafiel S.A. de C.V.", true)] [InlineData("Muebles & Más 24/7", true)]
[InlineData("A", false)] [InlineData("   ", false)] [InlineData(null, false)]
[InlineData("acme.com", false)] [InlineData("Gana en https://x.io", false)] [InlineData("www.acme", false)]
[InlineData("hola@acme", false)] [InlineData("AuthCenter Soporte", false)] [InlineData("Auth-Center", false)]
[InlineData("Acme\u200B", false)] [InlineData("Acme\nPago", false)]
public void IsAllowed(string? name, bool expected) => Assert.Equal(expected, OrganizationNameRules.IsAllowed(name));
```

- [ ] **Step 2: Prueba que falla del modelo** en `OrganizationModelTests`:
  - `PanelApplication_IsSeededWithItsRequirements`: se llama «AuthCenter para empresas» (ordena después de «AuthCenter», que pruebas actuales toman como primera de la lista); activa, interna; `RegistrationMode.Open`, `RequireEmailConfirmation`, `RequireMfa` y `AllowPasswordLogin` en `true`; Google, Microsoft, GitHub y Apple en `false`.
  - `PanelApplication_CannotBeDeactivated_NorWeakened`: `PATCH …/deactivate`, y `PUT` con `RequireMfa = false`, `RequireEmailConfirmation = false` o modo distinto de `Open`, responden `SYSTEM_APPLICATION_REQUIRED`.
  - `OrganizationPermissions_BelongToSuperAdminOnly`: `SuperAdmin` tiene los dos; `Admin`, ninguno.
  - `Migration_CreatesWhatProductionDoesNotSeed` (`[RelationalFact]`): sobre una base migrada hasta `AddAccessGovernance`, con `AUTHCENTER` y `AUTHCENTER:SuperAdmin` insertados, migrar crea la aplicación del panel, sus ajustes, los dos permisos y la asignación al rol. En una base vacía migra sin error y sin crear nada.

- [ ] **Step 3: Ejecutar** `dotnet test --filter "FullyQualifiedName~OrganizationNameRules|FullyQualifiedName~OrganizationModel"` → FAIL de compilación.

- [ ] **Step 4: Implementar.** `IsAllowed`: 2 a 100 caracteres tras recortar; sin caracteres de control ni de formato Unicode; sin `://`, `@` ni `www.`; sin algo parecido a un dominio (etiqueta de 2 o más caracteres, punto y 2 o más letras); y sin «authcenter» al quitar lo que no sea letra o dígito, sin distinguir mayúsculas. Índices: `OrganizationMembers (OrganizationId, UserId)` único y `(UserId)`; `Organizations (Status)`; `ApplicationSystems (OrganizationId)`; `AuditLogs (OrganizationId, CreatedAt)`. La clave foránea de `ApplicationSystems` a `Organizations` usa `NoAction`; `AuditLogs.OrganizationId` no lleva clave foránea.

- [ ] **Step 5: Migración**

```bash
dotnet ef migrations add AddOrganizations --project src/AuthCenter.Infrastructure --startup-project src/AuthCenter.Api --output-dir Persistence/Migrations
```

Añadir a `Up` el SQL de datos con la forma de `20260926170104_AddAccessGovernance`, pero asignando los permisos sólo al rol `AUTHCENTER:SuperAdmin`. `Down` los retira. Añadir los permisos a `Permissions.All`, al seeder y a los metadatos.

- [ ] **Step 6: Ejecutar** el filtro del Step 3 y `dotnet ef migrations has-pending-model-changes --project src/AuthCenter.Infrastructure --startup-project src/AuthCenter.Api` → PASS y sin cambios pendientes.

- [ ] **Step 7: Commit** `Add organizations to the model, with their panel application and permissions`

---

### Task 2: Una cuenta existente entra al panel

Hoy quien tiene cuenta y no acceso recibe `ACCESS_DENIED`. La persona demuestra su identidad, acepta, completa el segundo factor y **sólo entonces** nace el acceso. La entrega 2 ampliará `CanJoin` a las aplicaciones externas abiertas.

**Files:**
- Create: `src/AuthCenter.Application/Interfaces/IApplicationJoinService.cs`, `src/AuthCenter.Infrastructure/Services/ApplicationJoinService.cs`, `src/AuthCenter.Infrastructure/Settings/OrganizationSettings.cs` y su `…Validator.cs`
- Modify: `AuthService.cs`, `IAuthService.cs`, `PasskeyService.cs`, `AuthenticationSessionIssuer.cs`, `ApplicationService.GetLoginOptionsAsync`, `UiSessionController.cs`, `AuthController.cs`, `InfrastructureServiceExtensions.cs`, `Program.cs`, `appsettings.json`, `EventTypes.cs`, `wwwroot/login.html`, `wwwroot/assets/login.js`
- Test: `tests/AuthCenter.IntegrationTests/ApplicationJoinTests.cs`

**Interfaces — Produces:**

```csharp
public interface IApplicationJoinService
{
    /// Admitted: has access, or already accepted. Otherwise a single-use token to offer joining, or null when it is not open to them.
    Task<JoinCheck> CheckAsync(ApplicationUser user, ApplicationSystem application, AuthenticationContext authentication, CancellationToken ct = default);
    Task<JoinOffer?> AcceptAsync(string joinToken, CancellationToken ct = default);
    /// Grants the access of an accepted offer. Does nothing without one.
    Task CompleteAsync(Guid userId, Guid applicationSystemId, CancellationToken ct = default);
}
public sealed record JoinCheck(bool IsAdmitted, string? JoinToken);
public sealed record JoinOffer(Guid UserId, string ApplicationCode, AuthenticationContext Authentication);

Task<OperationResult<AuthResponse>> IAuthService.CompleteJoinAsync(string joinToken, string? ipAddress, string? userAgent, CancellationToken ct = default);

public sealed class OrganizationSettings   // sección "Organizations"
{ bool Enabled; string? TermsVersion; string? TermsUrl; string? DataProcessingUrl; int MaxPerPerson = 3; }
```

`POST /ui-api/session/join { joinToken }`, con el límite `Login`. El login responde `{ requiresJoin: true, joinToken, applicationName, expiresIn }`.

- [ ] **Step 1: Pruebas que fallan**, contra `/ui-api/session/*` y con `TestTotp`:

```csharp
ExistingAccount_JoinsThePanel_OnlyAfterAcceptingAndProvingTheSecondFactor
//  login → requiresJoin; join → requiresMfaEnrollment; no hay UserApplicationAccess; completar TOTP → sesión; acceso activo; audita APPLICATION_JOINED
AbandoningTheSecondFactor_LeavesNoAccess_AndAsksAgain      // Review Focus 1: tras caducar la aceptación, el login vuelve a dar requiresJoin
PasskeySignIn_AlsoAsksBeforeJoining                        // passkey → requiresJoin → join → sesión con amr de passkey
TemporaryPassword_IsReplacedBeforeJoiningCompletes         // join → requiresPasswordChange → requiresMfaEnrollment → sesión
JoinToken_WorksOnce_AndNotForAnotherApplication
RevokedOrPendingAccess_IsNotOfferedToJoin                  // ACCESS_DENIED
UnconfirmedEmail_IsNotOfferedToJoin
SwitchedOff_NobodyNewRegistersNorJoins_ButMembersStillDo   // register → REGISTRATION_CLOSED; allowSelfRegistration=false; login sin empresa → ACCESS_DENIED; con empresa → requiresJoin
OtherInternalApplications_StillDenyAccess                  // Open e interna → ACCESS_DENIED, como hoy
ApiLogin_KeepsItsContract                                  // /api/auth/login con el código del panel → ACCESS_DENIED, sin token
```

  Unitarias del validador: `Enabled = true` sin `TermsVersion`, o con `TermsUrl` o `DataProcessingUrl` que no sean `https` absolutas, falla al arrancar; `MaxPerPerson` fuera de 1–100, también.

- [ ] **Step 2: Ejecutar** `dotnet test --filter FullyQualifiedName~ApplicationJoin` → FAIL.

- [ ] **Step 3: Implementar.**
  - `CanJoin` (privado): la aplicación es la del panel, está activa y en modo `Open`; la persona está activa, con correo confirmado y **sin ninguna** fila de acceso (retirada o pendiente cuentan como fila); y `Enabled`, o ya es miembro de una empresa. `CheckAsync` lee ella misma los ajustes de registro: `PasskeyService` carga la aplicación sin ellos.
  - Oferta y aceptación en `ITransientStateStore`, propósitos `application_join` y `application_join_accepted` (clave `{userId:N}|{appId:N}`), con vida `MfaTokenExpirySeconds * 2`.
  - En `AuthService`, cambiar por `CheckAsync` cada `HasActiveAccessAsync` de un inicio de sesión (contraseña, segundo factor, federado, cambio forzado, enlace por correo, inscripción TOTP) y el de `PasskeyService.LoginAsync`. **No** tocar el de renovación de tokens ni los de Google, Microsoft, GitHub y Apple. Con token, devolver `Failure("JOIN_REQUIRED", token)`.
  - `CompleteJoinAsync`: aceptar, exigir el cambio de contraseña si toca, pasar por `RequireMfaIfNeededAsync` con el método y la garantía de la oferta, y emitir la sesión.
  - `AuthenticationSessionIssuer.IssueAsync` llama a `CompleteAsync` antes de leer los roles: es el único lugar por donde pasan todas las sesiones nuevas.
  - `AuthController` traduce `JOIN_REQUIRED` a `ACCESS_DENIED`.

- [ ] **Step 4: Vista del login** `#join-view` (`data-view`), mostrada desde `continueSignIn`. Título «Es tu primera vez aquí». Texto: «Vas a entrar a {aplicación} con tu cuenta {correo}. Conocerá tu nombre y tu correo.» Botones «Continuar» y «Cancelar».

- [ ] **Step 5: Ejecutar** el filtro y después `dotnet test --filter "FullyQualifiedName~AuthFlow|FullyQualifiedName~HostedAccount|FullyQualifiedName~Passkey|FullyQualifiedName~SingleSignOn|FullyQualifiedName~ForcedPassword|FullyQualifiedName~EventTypeCatalog"` → PASS.

- [ ] **Step 6: Commit** `Let an existing account join the organizations panel after accepting`

---

### Task 3: Empresas, miembros y la prueba de aislamiento

**Files:**
- Create: `src/AuthCenter.Contracts/{Requests,Responses}/Organizations/*.cs`, `src/AuthCenter.Application/Interfaces/{IOrganizationAccessService,IOrganizationService}.cs`, `src/AuthCenter.Application/Validators/OrganizationRequestValidators.cs`, `OrganizationAccessAttribute.cs`, `OrganizationsController.cs`, `Services/Organizations/{OrganizationAccessService,OrganizationService,OrganizationLock}.cs`
- Modify: `ReauthenticationService.AllowedPurposes`, `RateLimitingExtensions.cs`, `EventTypes.cs`, `InfrastructureServiceExtensions.cs`
- Test: `tests/AuthCenter.IntegrationTests/{OrganizationTestClients,OrganizationIsolationTests,OrganizationTests}.cs`

**Interfaces**
- Consumes: Task 1 (modelo, `OrganizationNameRules`), Task 2 (`OrganizationSettings`).
- Produces:

```csharp
public sealed record OrganizationAccess(Guid OrganizationId, Guid UserId, OrganizationMemberRole Role);
public enum OrganizationAccessLevel { PanelSession, Member, Administrator }
[OrganizationAccess(OrganizationAccessLevel level)]        // IAsyncAuthorizationFilter; deja OrganizationAccess en HttpContext.Items
OrganizationAccess HttpContext.GetOrganizationAccess()
static Task OrganizationLock.AcquireAsync(AuthCenterDbContext db, Guid organizationId, CancellationToken ct)   // como SuperAdminInvariantLock
static Task OrganizationLock.AcquireForPersonAsync(AuthCenterDbContext db, Guid userId, CancellationToken ct)

public interface IOrganizationService
{
    Task<OrganizationHomeDto> GetHomeAsync(Guid userId, CancellationToken ct = default);
    Task<OperationResult<OrganizationDto>> CreateAsync(Guid userId, CreateOrganizationRequest request, CancellationToken ct = default);
    Task<OrganizationDto> GetAsync(OrganizationAccess access, CancellationToken ct = default);
    Task<IReadOnlyList<OrganizationMemberDto>> GetMembersAsync(OrganizationAccess access, CancellationToken ct = default);
    Task<OperationResult<OrganizationMemberDto>> ChangeMemberAsync(OrganizationAccess access, Guid memberUserId, ChangeOrganizationMemberRequest request, CancellationToken ct = default);
    Task<OperationResult> RemoveMemberAsync(OrganizationAccess access, Guid memberUserId, CancellationToken ct = default);
}
// CreateOrganizationRequest { Name, AcceptedTermsVersion }   ChangeOrganizationMemberRequest { Role, Version }
// OrganizationHomeDto { CanCreate, CreationBlockedCode?, TermsVersion?, TermsUrl?, DataProcessingUrl?, Organizations: OrganizationSummaryDto[] { Id, Name, Status, Role } }
// OrganizationDto { Id, Name, Status, StatusReason?, Role, CreatedAt, Version }
// OrganizationMemberDto { UserId, FullName, Email, Role, IsActive, JoinedAt, Version }
```

| Ruta bajo `/api/organizations` | Nivel | Prueba de identidad |
|---|---|---|
| `GET /` · `POST /` (`[Idempotent]`, límite nuevo de 10 por hora y dirección) | `PanelSession` | — |
| `GET /{organizationId:guid}` · `GET /{organizationId:guid}/members` | `Member` | — |
| `PUT` · `DELETE /{organizationId:guid}/members/{userId:guid}` | `Administrator` | `organization.member.change` |

- [ ] **Step 1: `OrganizationTestClients`:** `CreatePersonAsync(factory)`, `CreateOrganizationAsync(factory, administrator, params (person, role)[])` directos en la base, y `PanelClientAsync(factory, person, applicationCode = SystemCodes.Organizations)`, que emite la sesión con `IAuthenticationSessionIssuer` y la manda como Bearer.

- [ ] **Step 2: La prueba de aislamiento, que falla.** Descubre las rutas en `EndpointDataSource`; no hay lista que mantener:

```csharp
public static bool IsOrganizationRoute(RouteEndpoint e) => e.RoutePattern.RawText!.StartsWith("api/organizations", StringComparison.OrdinalIgnoreCase);

EveryOrganizationRoute_DeclaresItsAccess
//  toda ruta lleva OrganizationAccessAttribute; con {organizationId} exige Member o Administrator; si no es GET, Administrator
EveryOrganizationRoute_RejectsWhoeverIsNotAllowed
//  por cada ruta con {organizationId}, contra la empresa A:
//    administrador de B → 404 ORGANIZATION_NOT_FOUND      persona sin empresa → 404 ORGANIZATION_NOT_FOUND
//    lector de A, si no es GET → 403 ORGANIZATION_ROLE_REQUIRED      sin sesión → 401
//    administrador de A con sesión de AUTHCENTER → 403 ORGANIZATION_SIGN_IN_REQUIRED
//    empresa suspendida: GET → no 409; el resto → 409 ORGANIZATION_SUSPENDED      empresa cerrada → 404
EveryNestedResource_OfAnotherOrganization_IsNotFound
//  por cada ruta con otro parámetro además de {organizationId}: el administrador de B, con su propia empresa en la ruta,
//  el recurso de A, un cuerpo válido y prueba de identidad → 404, y el recurso de A no cambia.
//  Cuerpo y propósito salen de una tabla por ruta: una ruta que no esté en ella hace fallar la prueba.
```

- [ ] **Step 3: Pruebas que fallan de comportamiento** en `OrganizationTests`:

```csharp
Create_MakesTheCreatorAdministrator_AndRecordsTheTerms    // audita ORGANIZATION_CREATED con OrganizationId y UserId
Create_Twice_WithTheSameKey_MakesOneOrganization          // Review Focus 3
Create_WhenSwitchedOff            // ORGANIZATIONS_DISABLED; GET / devuelve CanCreate=false y las existentes
Create_WithOldTerms               // 409 TERMS_CHANGED
Create_BeyondTheLimit             // 409 ORGANIZATION_LIMIT_REACHED; cuentan las no cerradas donde es administrador
Create_WhileAdministratorOfASuspendedOne   // 403 ORGANIZATION_CREATION_BLOCKED
Create_WithAForbiddenName                  // 400 VALIDATION_FAILED
MemberChanges_NeedTheProof                 // 403 REAUTHENTICATION_REQUIRED y nada cambia
RemovedMember_LosesAccessAtOnce            // la misma sesión, siguiente petición → 404
LastAdministrator_CannotBeRemovedNorDemoted   // 409 LAST_ORGANIZATION_ADMINISTRATOR; una cuenta inactiva no cuenta como administrador
StaleVersion_Conflicts                     // 409 CONCURRENCY_CONFLICT
MembersNeverReceiveAdministrationPermissions  // la sesión del panel no lleva permisos AUTHCENTER_* y GET /api/users → 403
[RelationalFact] SimultaneousRemovals_LeaveAnAdministrator  // dos administradores se quitan uno al otro a la vez, 20 veces: siempre queda exactamente uno
[RelationalFact] SimultaneousCreations_RespectTheLimit      // 6 a la vez → 3
```

- [ ] **Step 4: Ejecutar** `dotnet test --filter "FullyQualifiedName~Organization"` → FAIL.

- [ ] **Step 5: Implementar.** El filtro comprueba, en este orden: sesión; claim `applications` = `AUTHCENTER_ORGANIZATIONS`; pertenencia, leída de la base; que no esté cerrada; papel; estado. Todas las consultas filtran por `access.OrganizationId`. Cambiar y quitar miembros: `RunRetriableAsync`, transacción, `OrganizationLock`, y releer dentro el papel del actor y el número de administradores activos. Crear: `AcquireForPersonAsync` antes de contar.

- [ ] **Step 6: Ejecutar** el filtro → PASS. Comprobar que la prueba protege: quitar el atributo de una ruta, ver el fallo y reponerlo.

- [ ] **Step 7: Commit** `Add organizations and their members, with a test that walks every organization route`

---

### Task 4: Borrar la cuenta del único administrador

**Files:**
- Modify: `AccountManagementService.DeleteAccountCoreAsync`, `UserAccessService.AdminDeleteUserCoreAsync`, `wwwroot/assets/portal.js`
- Test: `tests/AuthCenter.IntegrationTests/OrganizationAccountDeletionTests.cs`

**Interfaces — Consumes:** `OrganizationLock` y `OrganizationTestClients` (Task 3).

- [ ] **Step 1: Pruebas que fallan**

```csharp
SoleAdministratorOfAnActiveOrganization_CannotDeleteTheAccount   // 409 SOLE_ORGANIZATION_ADMINISTRATOR; details = nombres de las empresas; la cuenta sigue activa
WithAnotherActiveAdministrator_TheAccountIsDeleted               // y su pertenencia desaparece
SoleAdministratorOfASuspendedOrClosedOne_CanDeleteTheAccount     // la empresa conserva su estado, sin administrador
AuthCenterAdministrator_CanDeactivateOrDeleteTheSoleAdministrator
[RelationalFact] TwoAdministratorsDeletingAtOnce_LeaveOne
```

- [ ] **Step 2: Ejecutar** `dotnet test --filter FullyQualifiedName~OrganizationAccountDeletion` → FAIL.
- [ ] **Step 3: Implementar** dentro de la transacción existente: bloquear, en orden de identificador, cada empresa que la persona administra; comprobar; borrar sus `OrganizationMembers` donde ya se borran los `ApplicationOwners`. El borrado del administrador sólo borra las filas. El controlador responde 409.
- [ ] **Step 4: Texto del portal:** «Eres el único administrador de {empresas}. Nombra a otro o cierra la empresa antes de borrar tu cuenta.»
- [ ] **Step 5: Ejecutar** el filtro y `FullyQualifiedName~AccountManagement` → PASS.
- [ ] **Step 6: Commit** `Keep an active organization from losing its only administrator`

---

### Task 5: Aplicaciones externas de sólo lectura para la consola y SCIM

**Files:**
- Create: `ExternalApplicationWriteGuard.cs`, `src/AuthCenter.Application/Common/Exceptions/ExternalApplicationReadOnlyException.cs`, `src/AuthCenter.Api/Middleware/ExternalApplicationGuardMiddleware.cs`
- Modify: `AuthCenterDbContext.cs`, `ApplicationService.DeactivateAsync`, `ExceptionHandlingMiddleware.cs`, `Program.cs`, `AdminApiMetadataController.cs` (código de error)
- Test: `tests/AuthCenter.IntegrationTests/ExternalApplicationGuardTests.cs`

**Interfaces — Produces:**

```csharp
public static class ExternalApplicationWriteGuard   // estado en AsyncLocal: el contexto está en pool y no admite dependencias por petición
{
    public static IDisposable Enforce();
    public static IDisposable Allow();              // lo abre sólo la suspensión de empresas (Task 6)
    internal static Task CheckAsync(AuthCenterDbContext db, CancellationToken ct);   // desde SaveChanges y SaveChangesAsync
}
```

Respuesta: 409 `EXTERNAL_APPLICATION_READ_ONLY`.

- [ ] **Step 1: Pruebas que fallan**

```csharp
EveryAdministrativeWrite_OnAnExternalApplication_IsRejected
//  recorre toda ruta que no sea GET con política AUTHCENTER_*_WRITE. Cada una debe estar en una de dos tablas:
//  la de peticiones válidas contra la aplicación externa (→ 409 EXTERNAL_APPLICATION_READ_ONLY, y ni la aplicación, ni sus
//  roles, clientes, accesos o tokens cambian), o la de rutas que no tocan una aplicación, con el motivo escrito.
//  Una ruta en ninguna de las dos hace fallar la prueba.
ScimWrites_OnAnExternalApplication_AreRejected
SavingAPersonsAccess_KeepsTheirExternalApplications        // Review Focus 4: misma lista más una interna → 200
RemovingAnExternalApplicationFromAPerson_IsRejected
DeactivatingAndDeletingAPerson_StillWorks
InternalApplications_AreUnaffected
```

- [ ] **Step 2: Ejecutar** `dotnet test --filter FullyQualifiedName~ExternalApplicationGuard` → FAIL.
- [ ] **Step 3: Implementar.** El middleware llama a `Enforce()` si el endpoint tiene una política `AUTHCENTER_*` o la ruta empieza por `/scim`. `CheckAsync` mira las entradas añadidas, modificadas y borradas: la propia `ApplicationSystem`; toda entidad con propiedad `ApplicationSystemId`, por metadatos de EF y con valor original y actual, de modo que una entidad futura quede cubierta sola; y las que apuntan a un rol (`IdentityUserRole<Guid>`, `RolePermission`, `GroupRoleAssignment`, `SeparationOfDutiesRule`), por la aplicación del rol. Una sola consulta, y sólo si hay candidatas. `DeactivateAsync` lo comprueba antes de revocar tokens, porque esa revocación no pasa por `SaveChanges`; si la prueba detecta otro caso igual, se corrige del mismo modo.
- [ ] **Step 4: Ejecutar** el filtro y la suite completa `dotnet test` → PASS: la protección alcanza a toda la consola.
- [ ] **Step 5: Commit** `Keep the console and SCIM from changing applications an organization owns`

---

### Task 6: Suspender, cerrar, recuperar y nombrar administrador

**Files:**
- Create: `IOrganizationAdministrationService.cs`, `OrganizationAdministrationService.cs`, `OrganizationStatusChanges.cs`, `OrganizationAdministrationController.cs` y sus contratos
- Modify: `IOrganizationService`/`OrganizationService` y `OrganizationsController` (cerrar), `IRefreshTokenService`/`RefreshTokenService`, `ApplicationsController` y `OAuthClientsController` (filtro por empresa) con sus servicios y DTO, `ReauthenticationService.AllowedPurposes`, `EventTypes.cs`, `AdminApiMetadataController.cs`
- Test: `tests/AuthCenter.IntegrationTests/OrganizationAdministrationTests.cs`

**Interfaces**
- Consumes: `OrganizationLock`, `ExternalApplicationWriteGuard.Allow()`.
- Produces:

```csharp
Task<OperationResult> IOrganizationService.CloseAsync(OrganizationAccess access, CancellationToken ct = default);
//  POST /api/organizations/{organizationId}/close · Administrator · prueba "organization.close"

/// Ends the client grants of one application and tells its clients. The browser's AuthCenter session is not touched.
Task IRefreshTokenService.RevokeApplicationGrantsAsync(Guid applicationSystemId, CancellationToken ct = default);

public interface IOrganizationAdministrationService
{
    Task<PagedResult<OrganizationListItemDto>> GetAsync(OrganizationQuery query, CancellationToken ct = default);   // Search, Status, WithoutAdministrator
    Task<OrganizationDetailDto?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<OperationResult<OrganizationDetailDto>> SuspendAsync(Guid id, string reason, CancellationToken ct = default);
    Task<OperationResult<OrganizationDetailDto>> ReactivateAsync(Guid id, string reason, CancellationToken ct = default);
    Task<OperationResult<OrganizationDetailDto>> ReopenAsync(Guid id, string reason, CancellationToken ct = default);
    Task<OperationResult<OrganizationDetailDto>> AppointAdministratorAsync(Guid id, string email, string reason, CancellationToken ct = default);
}
// OrganizationListItemDto { Id, Name, Status, HasAdministrator, MemberCount, ApplicationCount, CreatedAt }
// OrganizationDetailDto = lo anterior + StatusReason?, StatusChangedAt?, AcceptedTermsVersion, Members: OrganizationMemberDto[], Applications: { Id, Code, Name, IsActive }[]
```

Rutas `/api/organization-administration`: `GET /` y `GET /{id}` con `OrganizationsRead`; `POST /{id}/suspend`, `/reactivate`, `/reopen` y `/administrators` con `OrganizationsWrite` y la prueba de identidad `admin.organization.change`. Motivo obligatorio, de 1 a 500 caracteres. `ApplicationDto` y el DTO de clientes ganan `OrganizationId` y `OrganizationName`; sus listas admiten `organizationId`.

Transiciones: suspender desde activa **o cerrada**, para que cerrar antes no evite el bloqueo; reactivar desde suspendida; cerrar desde activa; reabrir desde cerrada. Cualquier otra → 409 `ORGANIZATION_STATE_INVALID`.

- [ ] **Step 1: Pruebas que fallan**

```csharp
Suspend_TurnsOffItsApplications_AndEndsOnlyTheirSessions
//  tokens del cliente revocados y aviso de cierre en cola; la sesión de AuthCenter abierta desde esa aplicación y los tokens de otra siguen vivos
Suspend_LeavesThePanelReadOnly_WithTheReason
Reactivate_RestoresOnlyWhatTheSuspensionTurnedOff          // la que la empresa ya tenía apagada sigue apagada
Close_HidesItFromThePanel_AndOnlyAnAdministratorReopensIt  // reabrir restaura lo que apagó el cierre
SuspendingAClosedOne_StillBlocksItsAdministrators          // crear otra → ORGANIZATION_CREATION_BLOCKED
AppointAdministrator_PromotesOrAdds_AndEmailsTheWholeTeam  // también a la persona nombrada
AppointAdministrator_NeedsAnActiveConfirmedAccount         // 409 USER_NOT_ELIGIBLE
WithoutAdministrator_IsMarkedAndFiltered                   // al desactivar la cuenta de su único administrador
EachChange_NeedsReasonProofAndPermission                   // 400 · 403 REAUTHENTICATION_REQUIRED · Admin sin permiso → 403
EachChange_IsAudited                                       // OrganizationId, actor y motivo
ApplicationAndClientLists_FilterByOrganization
[RelationalFact] TheseScenarios_RunOnSqlServer
```

- [ ] **Step 2: Ejecutar** `dotnet test --filter FullyQualifiedName~OrganizationAdministration` → FAIL.
- [ ] **Step 3: Implementar.** `OrganizationStatusChanges` hace el cambio de estado, el apagado y la restauración con `DeactivatedWithOrganization` para suspensión y cierre, dentro de la transacción y bajo `Allow()`; tras confirmar, borra `app_settings:{code}` de cada aplicación. Los correos usan `SendNotificationAsync` con enlace a `{Oidc:PublicOrigin}/empresas/`.
- [ ] **Step 4: Ejecutar** el filtro más `OrganizationIsolation` (que ya cubre `close` sin tocarla) y `ExternalApplicationGuard` → PASS.
- [ ] **Step 5: Commit** `Let the administrator suspend, recover and staff organizations`

---

### Task 7: El panel `/empresas`

**Files:**
- Create: `organizations.html`, `vite.organizations.config.ts` (base `/empresas/`, salida `dist-organizations`, puerto 5175); `src/organizations/{main,OrganizationsRouter,OrganizationShell,HomePage,CreateOrganizationForm,OverviewPage,MembersPage}.tsx`, `src/organizations/organizations.ts` y su prueba; `e2e/organizations.spec.ts` (todo bajo `src/AuthCenter.Admin`)
- Modify: `src/api/client.ts`, `src/auth/session.tsx`, `src/main.tsx`, `src/api/types.ts`, `package.json`, `playwright.config.ts`, `eslint.config.js`, `scripts/check-bundle-budget.mjs`, `.gitignore`, `AuthCenter.Api.csproj`, `Program.cs`
- Test: además, `tests/AuthCenter.IntegrationTests/OrganizationsFrontendHostingTests.cs`

**Interfaces — Produces:** `configureClient({ applicationCode: string })` en `api/client.ts` (por defecto `AUTHCENTER`); `SessionProvider` recibe `applicationCode` y los textos de espera y de error. El resto de componentes se reutiliza sin copiarlo.

- [ ] **Step 1: Pruebas de alojamiento que fallan**, con la forma de `AdminFrontendHostingTests`: `/empresas` redirige a `/empresas/`; el documento y sus rutas internas son HTML con `no-store` y CSP; sus recursos son inmutables y comprimidos; `/admin-v2/` sigue igual.
- [ ] **Step 2: Pruebas de navegador que fallan** en `organizations.spec.ts`, con la API simulada y `axe` en cada pantalla, en escritorio, tableta y móvil:

```ts
"creates the first organization and lands on it"         // el envío exige marcar los términos y manda su versión
"explains why a person cannot create one"                // apagado, límite, empresa suspendida
"opens the only organization directly, and offers a choice with several"
"changes a role and removes a member after confirming the identity"
"a reader sees the team without any control to change it"
"a suspended organization shows its reason and no control to change it"
"says it when the person no longer belongs to the organization"   // Review Focus 5: 404 → aviso y enlace a /empresas/, sin ir a /login
"closes the organization after confirming the identity"
```

- [ ] **Step 3: Implementar.** Rutas: `/` (elegir o crear), `/:organizationId` (nombre, estado, motivo, cerrar) y `/:organizationId/equipo`. `npm run build` compila las dos salidas; el presupuesto comprueba ambas, con 110 KB de entrada para el panel. El `.csproj` publica `dist-organizations` en `wwwroot/empresas`; `Program.cs` reutiliza para las dos el mismo bloque de alojamiento, extraído a una función local con prefijo, carpeta y documento.
- [ ] **Step 4: Ejecutar**

```bash
cd src/AuthCenter.Admin && npm run lint && npm run typecheck && npm run test:coverage && npm run build && npm run budget && npm run test:e2e -- --trace off
```

  y `dotnet test --filter FullyQualifiedName~FrontendHosting` → PASS.
- [ ] **Step 5: Mirar** el panel en 390, 768 y 1440 px antes de darlo por bueno.
- [ ] **Step 6: Commit** `Add the organizations panel at /empresas`

---

### Task 8: «Empresas» en la consola

**Files:**
- Create: `src/AuthCenter.Admin/src/features/organizations/{OrganizationsPage,OrganizationDetailPage}.tsx`, `organizations.ts` y su prueba
- Modify: `Router.tsx`, `AppShell.tsx` (grupo «Empresas»), `Icon.tsx`, `api/types.ts`, `api/catalog.ts`; las listas y editores de aplicaciones, clientes OAuth y roles; `e2e/support.ts`
- Test: `src/AuthCenter.Admin/e2e/organizations-admin.spec.ts`

**Interfaces — Consumes:** las rutas y DTO de la Task 6; `ReauthenticationDialog` con `admin.organization.change`.

- [ ] **Step 1: Pruebas de navegador que fallan**

```ts
"finds organizations by name, status and missing administrator"
"suspends with a reason and the identity confirmed, and reactivates"
"reopens a closed organization"
"appoints an administrator and explains when the account is not eligible"
"hides the section without its permission, and the actions without the write one"
"an external application is shown with its organization and cannot be edited"   // aplicación, cliente y rol: aviso y sin botón Guardar
"filters applications and clients by organization"
```

- [ ] **Step 2: Implementar.** Los selectores de aplicación de `catalog.ts` omiten las externas al crear o asignar. Texto del aviso: «Esta aplicación es de {empresa}. Sólo su equipo la cambia; tú puedes suspender la empresa.»
- [ ] **Step 3: Ejecutar** el comando de la Task 7 → PASS.
- [ ] **Step 4: Commit** `Show organizations in the console`

---

### Task 9: Recorrido real, despliegue y documentación

**Files:**
- Create: `tests/AuthCenter.HostedUi.Tests/e2e/organizations.spec.mjs`
- Modify: `tests/AuthCenter.HostedUi.Tests/playwright.config.mjs` (autoservicio encendido, con términos de prueba), `.github/workflows/ci.yml` (`empresas/` en la comprobación del despliegue), `OKTA-LEVEL-ROADMAP.md`, `docs/operations/OWNER-ACTIONS.md`

- [ ] **Step 1: Recorridos** contra la API y SQL Server reales:
  - Sin cuenta: registrarse desde `/empresas/`, confirmar el correo, configurar el segundo factor, crear la empresa y verla.
  - Con cuenta de otra aplicación: iniciar sesión, aceptar, configurar el segundo factor y entrar.
  - El administrador suspende en la consola y el panel de esa empresa muestra el motivo; reactiva y vuelve a permitir cambios.
- [ ] **Step 2: Roadmap.** Sustituir la primera decisión de arquitectura por la del diseño: separación entre empresas sobre `ApplicationSystem`, cuentas compartidas, sin directorios separados; con enlace al diseño.
- [ ] **Step 3: `OWNER-ACTIONS.md`**, entrada nueva: antes de `Organizations:Enabled=true` hacen falta los términos y las condiciones de tratamiento de datos revisados, publicados en `https`, y su versión en `Organizations:TermsVersion`; y aplicar `AddOrganizations` según OPS-03. Indicar que no conviene encenderlo antes de la entrega 5.
- [ ] **Step 4: Suites completas:** `dotnet test`, el comando de la Task 7 y, en `tests/AuthCenter.HostedUi.Tests`, `npx playwright test --trace off` → PASS. Comprobar con `git diff origin/main --stat -- tests` que ninguna prueba previa cambió fuera de la excepción de las restricciones.
- [ ] **Step 5: Commit** `Cover the organizations journey end to end and record the decision`
