# Autoservicio, entrega 3 («Producción») Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Una empresa demuestra que controla su dominio con un registro TXT y pasa su aplicación a producción: desaparecen el límite de 25 personas y el aviso, y quien entra ve el dominio comprobado.

**Architecture:** Los dominios son de la empresa (`OrganizationDomain`) y los cambia `OrganizationDomainService` bajo `/api/organizations/{organizationId}/domains`. La etapa es una fecha en la aplicación, `ApplicationSystem.ProductionAt`; `ExternalApplications.IsInTesting` sigue siendo el único sitio que la interpreta. `ProductionRules` decide qué direcciones valen en producción y la usan el paso, los cambios de dirección y el consentimiento. Un servicio en segundo plano repite la comprobación cada semana.

**Tech Stack:** .NET 10, EF Core (SQL Server), `DnsClient` 1.8.0 (Apache-2.0, sin dependencias), xUnit; JavaScript sin dependencias en el login hospedado; React 19, TypeScript, Vite y Playwright.

**Spec:** `docs/superpowers/specs/2026-12-27-organization-self-service-design.md`

## Global Constraints

- «Las pruebas actuales de aplicaciones internas pasan sin modificarse.» Si una falla, se corrige el código. Excepción: listas que enumeran todo.
- Registro TXT en `_authcenter.<dominio>`, «con un valor aleatorio propio de esa empresa y ese dominio». «Dos empresas pueden verificar el mismo dominio si ambas lo demuestran.»
- Producción: todas las direcciones de la aplicación, «incluidos logo y enlaces», con `https` y en un dominio verificado o sus subdominios. «No se vuelve a pruebas.»
- «Tras tres fallos seguidos, el dominio deja de contar como verificado, no admite direcciones nuevas y se avisa a la empresa y al administrador. Lo que ya funciona no se corta solo.»
- Los dominios de una empresa suspendida «no se pueden verificar en otra».
- Un recurso de otra empresa responde 404, igual que uno inexistente. Toda ruta de empresa lleva `OrganizationAccessAttribute`.
- Toda operación de empresa queda en `AuditLogs` con empresa y actor, en la misma transacción que el cambio.
- Ninguna consulta de DNS ocurre con una transacción o un bloqueo abiertos.
- CSP `default-src 'self'`: sin scripts ni estilos en línea.
- Interfaz en español y con palabras corrientes; errores de la API, código, comentarios y commits en inglés.
- Entrada del panel: 110 KB comprimidos como máximo (hoy 103,4). No se sube el presupuesto.
- Una sola migración, aditiva: `AddOrganizationDomains`.

## Decisiones de este plan

El diseño no las fija, o las deja a quien construya:

1. **Hace falta un dominio propio.** Una aplicación en `algo.azurewebsites.net` o `algo.github.io` se queda en pruebas: nadie más que el dueño de esa plataforma puede poner el registro. El panel lo dice al añadir el dominio.
2. **Que el DNS no conteste no es un fallo.** En la revisión semanal se repite al día siguiente y no cuenta; sólo cuenta si lleva 30 días sin contestar. Así una avería nuestra no hace perder dominios a todos.
3. **Un dominio perdido se recupera a mano**, con el mismo registro y «Comprobar». Mientras, sus aplicaciones siguen en producción y sólo se rechazan las direcciones que se **añadan**; quitar o conservar las que ya estaban no pide nada.
4. **Quitar un dominio** se impide mientras una aplicación en producción lo necesite, también si se perdió: es el que hay que recuperar.
5. **El bloqueo por suspensión** alcanza también a los dominios de encima y de debajo (`tienda.acme.com` si la suspendida tenía `acme.com`), y sólo cuenta los que la suspendida llegó a verificar: si no, bastaría con escribir el dominio de otro para bloqueárselo.
6. **Hasta 20 dominios por empresa**, configurable.
7. **El consentimiento enseña un solo dominio:** el que cubre la dirección a la que vuelve la persona.
8. **El correo del administrador es obligatorio para encender el autoservicio**, porque es quien recibe los avisos.
9. **Una empresa que vuelve de una suspensión o un cierre** se revisa en la siguiente vuelta. Empieza sin fallos, salvo que la revisión de un dominio lleve más de 21 días de retraso: entonces las tres semanas ya pasaron sin que nadie preguntara y el primer fallo pierde el dominio. Se aparta de los «tres fallos seguidos» del diseño: si no, una prueba de hace un año valdría tres semanas más.

## Review Focus

1. La empresa pega `https://www.Acme.com/`, `acme.com.` o `ñandú.mx`: se guarda el nombre que usan los navegadores, o se dice qué sobra (Tasks 1 y 5).
2. Pulsa «Comprobar» antes de que el registro se vea en internet: no queda bloqueada ni pierde el valor, y puede repetir (Tasks 1 y 5).
3. Una dirección que se parece al dominio (`acme.com.malo.net`, `falsoacme.com`) no pasa a producción (Task 2).
4. Se quita o se pierde un dominio en el mismo instante en que una aplicación pasa a producción: nunca queda en producción sin dominio (Tasks 2 y 3).
5. El DNS de AuthCenter falla el día de la revisión: ninguna empresa pierde su dominio ni recibe un aviso falso (Task 3).

## Preparación

Empieza desde `main` con la entrega 2 ya fusionada ([PR 95](https://github.com/Eduard0corona/AuthCenter/pull/95)). Las pruebas `[RelationalFact]` y las del login hospedado necesitan SQL Server y `AUTHCENTER_RELATIONAL_TEST_CONNECTION`, como en `.github/workflows/ci.yml`.

## Archivos

| Archivo | Responsabilidad |
|---|---|
| `src/AuthCenter.Domain/Entities/OrganizationDomain.cs` | Un dominio de una empresa y en qué estado está |
| `src/AuthCenter.Domain/Common/DomainNames.cs` | Normalizar un dominio y saber si cubre un servidor |
| `src/AuthCenter.Infrastructure/Services/Organizations/DnsDomainRecords.cs` | Consultar el TXT |
| `src/AuthCenter.Infrastructure/Services/Organizations/OrganizationDomainService.cs` | Añadir, comprobar y quitar dominios |
| `src/AuthCenter.Infrastructure/Services/Organizations/OrganizationChanges.cs` | Un cambio de la empresa cada vez, por quien aún la administra |
| `src/AuthCenter.Infrastructure/Services/Organizations/ProductionRules.cs` | Qué direcciones valen en producción |
| `src/AuthCenter.Infrastructure/Services/Organizations/OrganizationDomainReview.cs` | La revisión semanal y sus avisos |
| `src/AuthCenter.Admin/src/organizations/domains/` | Página «Dominios», cargada bajo demanda |

---

### Task 1: Dominios de la empresa

**Files:**
- Create: los cinco primeros de la tabla salvo `ProductionRules.cs`; `src/AuthCenter.Application/Interfaces/{IDomainRecords,IOrganizationDomainService}.cs`; `src/AuthCenter.Contracts/{Requests,Responses}/Organizations/OrganizationDomain*.cs`; `src/AuthCenter.Api/Controllers/OrganizationDomainsController.cs`; configuración de EF y migración `AddOrganizationDomains`
- Modify: `ApplicationSystem.cs` (`DateTime? ProductionAt`), `OrganizationApplicationService.cs` (usa `OrganizationChanges`), `OrganizationSettings.cs` y su validador, `OrganizationRequestValidators.cs`, `OrganizationResponses.cs`, `RateLimitingExtensions.cs`, `EventTypes.cs`, `AdminApiMetadataController.cs`, `InfrastructureServiceExtensions.cs`, `AuthCenter.Infrastructure.csproj`, `appsettings.json`
- Test: `tests/AuthCenter.UnitTests/Validators/DomainNamesTests.cs`, `tests/AuthCenter.IntegrationTests/{OrganizationDomainTests,DnsDomainRecordsTests,OrganizationIsolationTests}.cs`

**Interfaces**
- Consumes: `OrganizationAccess`, `OrganizationLock.AcquireAsync`, `IOrganizationAccessService.CheckAsync`, `db.AddAudit(...)`, `db.RunRetriableAsync(...)`.
- Produces:

```csharp
public class OrganizationDomain : IVersionedEntity
{
    public Guid Id; public long Version; public Guid OrganizationId;
    public string Name;              // 240, ASCII en minúsculas; único con OrganizationId
    public string Token;             // 32 caracteres aleatorios
    public DateTime CreatedAt; public DateTime? VerifiedAt; public DateTime? LostAt;
    public DateTime? AnsweredAt;     // última vez que el DNS contestó
    public DateTime? NextCheckAt; public int FailedChecks;
}
// Pending: VerifiedAt null. Verified: VerifiedAt y sin LostAt. Lost: con LostAt.

public static class DomainNames
{
    /// The name as browsers send it, or null if it is not a domain that a company can prove.
    public static string? Normalize(string? value);
    /// Whether the host is the domain or is below it.
    public static bool Covers(string domain, string host);
}

public enum DomainRecordResult { Found, Missing, NoAnswer }
public interface IDomainRecords { Task<DomainRecordResult> FindTxtAsync(string name, string value, CancellationToken ct = default); }

public interface IOrganizationDomainService
{
    Task<OrganizationDomainListDto> GetAsync(OrganizationAccess access, CancellationToken ct = default);
    Task<OperationResult<OrganizationDomainDto>> AddAsync(OrganizationAccess access, AddOrganizationDomainRequest request, CancellationToken ct = default);
    Task<OperationResult<OrganizationDomainDto>> CheckAsync(OrganizationAccess access, Guid domainId, CancellationToken ct = default);
    Task<OperationResult> RemoveAsync(OrganizationAccess access, Guid domainId, CancellationToken ct = default);
}
// AddOrganizationDomainRequest { Name }
// OrganizationDomainListDto { Domains[], CanAdd }
// OrganizationDomainDto { Id, Name, RecordName, RecordValue, State: "Pending"|"Verified"|"Lost", VerifiedAt, LostAt, FailedChecks, NextCheckAt }

/// One change of the organization at a time, by who still administers it; saved whole or not at all.
public sealed class OrganizationChanges
{
    public Task<OperationResult<T>> RunAsync<T>(OrganizationAccess access, Func<Task<OperationResult<T>>> change, CancellationToken ct);
}
```

- Rutas: `GET` (miembro), `POST` (administrador, 201), `POST {domainId}/check` y `DELETE {domainId}` (administrador). Límite `organization-domain-change`: 60 por hora y persona.
- `RecordName` = `_authcenter.<dominio>`; `RecordValue` = `authcenter-domain-verification=<Token>`.
- Ajustes: `Organizations:MaxDomains` (20, de 1 a 1000), `Organizations:DnsServers` (lista de `ip` o `ip:puerto`; vacía usa los del sistema).
- Errores: `DOMAIN_NOT_FOUND` 404; `DOMAIN_ALREADY_ADDED`, `DOMAIN_LIMIT_REACHED`, `DOMAIN_RECORD_NOT_FOUND`, `DOMAIN_LOOKUP_FAILED` y `DOMAIN_UNAVAILABLE` 409.
- Auditoría: `ORGANIZATION_DOMAIN_ADDED`, `ORGANIZATION_DOMAIN_VERIFIED`, `ORGANIZATION_DOMAIN_REMOVED`.

- [ ] **Step 1: Pruebas unitarias que fallan** en `DomainNamesTests`:

```csharp
[InlineData("Acme.COM", "acme.com")] [InlineData(" acme.com. ", "acme.com")] [InlineData("ñandú.mx", "xn--and-6ma2c.mx")]
[InlineData("https://acme.com/", null)] [InlineData("localhost", null)] [InlineData("192.0.2.1", null)] [InlineData("[::1]", null)]
[InlineData("*.acme.com", null)] [InlineData("_x.acme.com", null)] [InlineData("a..b", null)] [InlineData("", null)]
// 240 caracteres valen y 241 no: con "_authcenter." delante caben en los 253 del DNS.

Covers("acme.com", "acme.com"), ("acme.com", "tienda.acme.com"), ("acme.com", "ACME.com.") → true
Covers("acme.com", "falsoacme.com"), ("acme.com", "acme.com.malo.net"), ("tienda.acme.com", "acme.com") → false
```

El valor esperado de `ñandú.mx` se toma de `new Uri("https://ñandú.mx").IdnHost`, no de aquí.

- [ ] **Step 2: Pruebas de integración que fallan** en `OrganizationDomainTests`, con un `IDomainRecords` de prueba:
  - `Add_GivesTheRecordToPublish`: nombre y valor como arriba; otra empresa que añade el mismo dominio recibe **otro** valor.
  - `Check_VerifiesOnlyWithTheRecord`: `Missing` → `DOMAIN_RECORD_NOT_FOUND` y sigue `Pending` con el mismo valor; `NoAnswer` → `DOMAIN_LOOKUP_FAILED`; `Found` → `Verified`, `FailedChecks` 0 y `NextCheckAt` a 7 días.
  - `Check_OfAVerifiedDomain_NeverTakesItAway`: con `Missing` responde `DOMAIN_RECORD_NOT_FOUND`, y sigue `Verified` con los mismos `FailedChecks`.
  - `TwoOrganizations_MayProveTheSameDomain`.
  - `DomainOfASuspendedOrganization_CannotBeVerifiedElsewhere`: `acme.com` verificado en la suspendida impide `acme.com`, `tienda.acme.com` y, si era `tienda.acme.com`, también `acme.com` (`DOMAIN_UNAVAILABLE`); sólo pendiente en la suspendida no impide nada; al reactivarla se puede.
  - `Limit_CountsEveryDomain` y `SameDomainTwice_IsRefused` (también con dos altas a la vez, `[RelationalFact]`).
  - `Lookup_HappensOutsideTheLock` `[RelationalFact]`: mientras el DNS de prueba no contesta, otro cambio de la misma empresa termina.
  - `Audit_NamesOrganizationAndActor`.
- [ ] **Step 3: Prueba del DNS que falla**, `DnsDomainRecordsTests`, contra un servidor UDP de prueba en `127.0.0.1` indicado en `DnsServers`: valor partido en dos cadenas → `Found`; otro valor, respuesta vacía y `NXDOMAIN` → `Missing`; `SERVFAIL` y silencio → `NoAnswer` en menos de 10 segundos.
- [ ] **Step 4: Rutas en `OrganizationIsolationTests`:** `POST …/domains/{domainId}/check` y `DELETE …/domains/{domainId}`, con el dominio de cada empresa de prueba.
- [ ] **Step 5: Implementar.** `LookupClient` sin caché, 3 segundos por intento, 1 reintento y `ThrowDnsErrors = false`: `NoError` sin el valor y `NotExistentDomain` son `Missing`; todo lo demás, `NoAnswer`. `CheckAsync` consulta el DNS y **después** entra en `OrganizationChanges.RunAsync`, donde vuelve a leer el dominio.
- [ ] **Step 6: Ejecutar** `dotnet test --filter "FullyQualifiedName~Domain|FullyQualifiedName~OrganizationIsolation|FullyQualifiedName~OrganizationApplication"` → PASS
- [ ] **Step 7: Commit** `Let organizations prove which domains are theirs`

---

### Task 2: Pasar a producción

**Files:**
- Create: `ProductionRules.cs`; `src/AuthCenter.Contracts/Requests/Organizations/PromoteApplicationRequest.cs`
- Modify: `ExternalApplications.cs`, `OrganizationApplicationService.cs` y su interfaz, `OrganizationDomainService.cs`, `OrganizationApplicationDtos.cs`, `OrganizationApplicationsController.cs`, `OrganizationResponses.cs` (detalles), `ReauthenticationService.AllowedPurposes`, `OrganizationSettings.cs` y su validador, `EventTypes.cs`, `AdminApiMetadataController.cs`
- Test: `tests/AuthCenter.UnitTests/Validators/ProductionRulesTests.cs`, `tests/AuthCenter.IntegrationTests/OrganizationProductionTests.cs`, `OrganizationIsolationTests.cs`

**Interfaces**
- Consumes: `OrganizationDomain`, `DomainNames.Covers`, `OrganizationChanges.RunAsync`, `IEmailService.SendNotificationAsync`.
- Produces:

```csharp
public static bool IsInTesting(ApplicationSystem application) => application is { OrganizationId: not null, ProductionAt: null };

public sealed record AddressProblem(string Address, string Reason);   // "NotHttps" | "DomainNotVerified"
public static class ProductionRules
{
    /// Every address of the application that production does not admit, once each.
    public static IReadOnlyList<AddressProblem> Problems(OAuthClient client, ApplicationBrandingSettings? branding, IReadOnlyCollection<string> verifiedDomains);
    /// The most specific domain that covers the address; null if none does.
    public static string? DomainOf(string address, IReadOnlyCollection<string> domains);
}

Task<OperationResult<OrganizationApplicationDto>> IOrganizationApplicationService.PromoteAsync(OrganizationAccess access, Guid applicationId, PromoteApplicationRequest request, CancellationToken ct = default);
// PromoteApplicationRequest { ConnectionVersion }
// OrganizationApplicationDto gana ProductionAt y ProductionProblems[] { Address, Reason }
```

- Ruta: `POST …/applications/{applicationId}/promote`, administrador, con prueba `organization.application.promote` y el límite `organization-application-change`.
- Ajuste: `Organizations:AdministratorEmail`, con formato de correo si está puesto y obligatorio con `Enabled`.
- Errores: `APPLICATION_NOT_READY` 409, `APPLICATION_INACTIVE` 409, `DOMAIN_IN_USE` 409, `ADDRESS_NOT_IN_VERIFIED_DOMAIN` 400. El primero y el último llevan en `details` una línea por dirección: `'<dirección>' must use HTTPS in a verified domain of the organization.`
- Auditoría: `ORGANIZATION_APPLICATION_PROMOTED`, con los dominios que la cubren.

- [ ] **Step 1: Pruebas unitarias que fallan** en `ProductionRulesTests`: cada dirección cuenta (regreso, salida, orígenes, aviso, logo, soporte, privacidad y términos); `http://localhost` → `NotHttps`; `https://acme.com.malo.net` y `https://falsoacme.com` → `DomainNotVerified`; `https://tienda.acme.com:8443/x` cubierta por `acme.com`; `DomainOf` elige `tienda.acme.com` antes que `acme.com`.
- [ ] **Step 2: Pruebas de integración que fallan** en `OrganizationProductionTests`:
  - `Promote_WithEveryAddressCovered_LiftsTheLimit`: con el límite de prueba lleno, la siguiente persona entra tras el cambio; `InTesting` es falso en el panel, el login y el consentimiento.
  - `Promote_SaysWhichAddressesAreMissing`: `APPLICATION_NOT_READY`, una línea por dirección, y no cambia nada.
  - `Promote_NeedsProofAndTheConnectionThatWasSeen`: sin prueba, 403; con otra `ConnectionVersion`, `CONCURRENCY_CONFLICT`.
  - `Promote_Twice_IsTheSame`: segundo intento con éxito, sin otro correo ni otro evento.
  - `Promote_TellsTheAdministrator`: un correo con empresa, aplicación y dominio; que falle no deshace el cambio.
  - `InProduction_NewAddressesNeedAVerifiedDomain`: `ADDRESS_NOT_IN_VERIFIED_DOMAIN`; con el dominio perdido se puede guardar quitando o conservando las que ya estaban, pero no añadir.
  - `Domain_ThatAnApplicationNeeds_CannotBeRemoved`; si otro dominio verificado la cubre también, sí.
  - `PromotingWhileTheDomainIsRemoved_NeverLeavesItWithoutOne` `[RelationalFact]`, 20 rondas a la vez.
  - `SuspendingAndReactivating_KeepsProduction`.
- [ ] **Step 3: Implementar.** El paso y las reglas se deciden dentro de `OrganizationChanges.RunAsync`; el correo sale después, como en `OrganizationAdministrationService.NotifyTeamAsync`, con el asunto «{Aplicación} pasó a producción».
- [ ] **Step 4: Ejecutar** `dotnet test --filter "FullyQualifiedName~Production|FullyQualifiedName~Organization|FullyQualifiedName~ExternalApplication"` → PASS
- [ ] **Step 5: Commit** `Move an application to production once its addresses are proven`

---

### Task 3: Revisión semanal

**Files:**
- Create: `OrganizationDomainReview.cs` (el trabajo y su `BackgroundService`)
- Modify: `InfrastructureServiceExtensions.cs`, `EventTypes.cs`, `AdminApiMetadataController.cs`
- Test: `tests/AuthCenter.IntegrationTests/OrganizationDomainReviewTests.cs`

**Interfaces**
- Consumes: `IDomainRecords`, `OrganizationLock.AcquireAsync`, `OrganizationMemberships.ActiveAdministrators`, `Organizations:AdministratorEmail`.
- Produces: `Task<int> OrganizationDomainReview.RunDueAsync(CancellationToken ct)`, llamado cada 15 minutos. Evento `ORGANIZATION_DOMAIN_LOST`, sin actor.

Toca a los dominios `Verified` de empresas activas con `NextCheckAt` vencido, hasta 50 por vuelta. Una instancia se queda con cada uno moviendo `NextCheckAt` una hora adelante, sólo si aún valía lo leído. El resultado se guarda bajo el bloqueo de la empresa y releyendo el dominio:

| DNS | Resultado |
|---|---|
| `Found` | `FailedChecks` 0; siguiente en 7 días |
| `Missing` | `FailedChecks` + 1; siguiente en 7 días; al tercero, `LostAt` y avisos |
| `NoAnswer` | Siguiente en 1 día, sin contar; con más de 30 días desde `AnsweredAt`, como `Missing` |

Al reactivar o reabrir una empresa, en la misma transacción, sus dominios `Verified` quedan con `NextCheckAt` ahora y `FailedChecks` 0, o 2 si su revisión llevaba más de 21 días de retraso (decisión 9). El silencio cuenta desde la vuelta.

- [ ] **Step 1: Pruebas que fallan** en `OrganizationDomainReviewTests` (`[RelationalFact]`, reloj de prueba):
  - `ThreeMissesInARow_LoseTheDomain`: a los 7, 14 y 21 días; un `Found` en medio vuelve a empezar.
  - `Loss_IsToldOnce`: correo a cada administrador activo de la empresa y al del ajuste, con las aplicaciones afectadas; ninguno más en vueltas siguientes.
  - `Loss_CutsNothing`: la aplicación sigue en producción, la gente entra y sus tokens se renuevan.
  - `NoAnswer_IsNotAMiss`: 29 días sin respuesta no cambian `FailedChecks`; a partir de 30, cada vuelta cuenta.
  - `TwoInstances_CheckOnce`; `SuspendedOrganization_IsNotChecked`, y al reactivarla se comprueba en la siguiente vuelta.
  - `OneDomainThatThrows_DoesNotStopTheRest`.
  - `Check_FromThePanel_RecoversTheDomain`: `Lost` → `Verified`, con `LostAt` vacío.
- [ ] **Step 2: Implementar**, con las consultas de una vuelta de 5 en 5.
- [ ] **Step 3: Ejecutar** `dotnet test --filter FullyQualifiedName~OrganizationDomain` → PASS
- [ ] **Step 4: Commit** `Check the proven domains every week`

---

### Task 4: Lo que ve quien entra

**Files:**
- Modify: `OAuthInteractionResponse.cs` (`External.VerifiedDomain`), `OAuthAuthorizationService.cs`, `wwwroot/login.html`, `wwwroot/assets/login.js`, `tests/AuthCenter.HostedUi.Tests/{playwright.config.mjs,e2e/support.mjs}`
- Create: `tests/AuthCenter.HostedUi.Tests/dns.mjs`
- Test: `tests/AuthCenter.IntegrationTests/ExternalApplicationConsentTests.cs`, `tests/AuthCenter.HostedUi.Tests/e2e/external-applications.spec.mjs`

**Interfaces**
- Consumes: `ProductionRules.DomainOf`, `ExternalApplications.IsInTesting`, rutas de las Tasks 1 y 2.
- Produces: `VerifiedDomain`, el dominio ahora verificado que cubre el `redirect_uri` de la petición; `null` en pruebas o si se perdió. En `support.mjs`, `publishRecord(name, value)` y `promote(...)`.

Textos del consentimiento, bajo «Entrar a {aplicación}»:

- En pruebas: el aviso de hoy.
- Con dominio: «AuthCenter comprobó que {empresa} controla {dominio}.»
- En producción con el dominio perdido: «AuthCenter ya no puede comprobar que esta dirección sea de {empresa}: {servidor}.»

- [ ] **Step 1: Pruebas que fallan** en `ExternalApplicationConsentTests`: dominio del `redirect_uri` pedido cuando la aplicación tiene dos; `null` en pruebas y al perderlo; una aplicación interna responde lo mismo que antes.
- [ ] **Step 2: DNS simulado.** `dns.mjs`: un servidor UDP que contesta TXT y una dirección HTTP local para publicar y borrar registros, sin dependencias. Playwright lo arranca como segundo `webServer` y pasa su puerto en `Organizations__DnsServers__0`.
- [ ] **Step 3: Pruebas de navegador que fallan:** los tres textos a 390 y 1440 px con nombres largos, sin errores de axe; el aviso de pruebas desaparece del inicio de sesión y del consentimiento al pasar a producción.
- [ ] **Step 4: Implementar.** Empresa, dominio y servidor sólo se escriben como texto.
- [ ] **Step 5: Ejecutar** `dotnet test --filter FullyQualifiedName~ExternalApplicationConsent` y, en `tests/AuthCenter.HostedUi.Tests`, `npm test && npm run test:e2e -- --trace off` → PASS
- [ ] **Step 6: Commit** `Tell people which domain AuthCenter checked`

---

### Task 5: Dominios y producción en el panel

**Files:**
- Create: `src/AuthCenter.Admin/src/organizations/domains/{DomainsPage.tsx,domains.ts,domains.test.ts,useDomains.ts}`, `applications/ProductionSection.tsx`, `e2e/organization-domains.spec.ts`
- Modify: `OrganizationsRouter.tsx`, `OrganizationShell.tsx`, `ApplicationPage.tsx`, `ConnectionForm.tsx`, `connection.ts`, `applications.ts`, `organizations.ts`, `api/types.ts`

**Interfaces**
- Consumes: rutas, errores y DTO de las Tasks 1 y 2; `IdentityDialog`, `useOrganization`, `useApplicationChanges`.
- Produces: ruta `/empresas/{id}/dominios` y pestaña «Dominios» después de «Equipo».

**Dominios.** «Añadir dominio» pide el nombre. Si pegan una dirección completa, el panel se queda con el dominio y lo enseña antes de enviarlo. Ayuda: «Uno tuyo, como acme.com: sirve para todos sus subdominios. No vale el que te presta una plataforma, como azurewebsites.net.» Cada dominio:

| Estado | Texto | Acciones |
|---|---|---|
| `Pending` | «Sin comprobar», pasos: entrar donde se administra el dominio, crear un registro TXT con este nombre y este valor (cada uno con «Copiar»), volver y pulsar «Comprobar» | Comprobar, Quitar |
| `Verified` | «Comprobado» | Quitar |
| `Verified` con fallos | «En la última revisión no pudimos ver el registro. Revisa que siga puesto y que el DNS del dominio conteste antes del {fecha}, o dejará de estar comprobado.» El último día: «La próxima revisión puede ser hoy mismo. Revisa que el registro siga puesto y que el DNS del dominio conteste, o dejará de estar comprobado.» | Comprobar, Quitar |
| `Lost` | «Dejó de estar comprobado el {fecha}. Tus aplicaciones siguen funcionando, pero no puedes añadirles direcciones.» y los pasos | Comprobar, Quitar |

`DOMAIN_RECORD_NOT_FOUND` dice: «Todavía no vemos el registro. Puede tardar en llegar a internet, a veces unas horas. No cambies el valor y vuelve a comprobarlo más tarde.»

**Aplicación en pruebas:** sección «Pasar a producción» después de «Direcciones». Lista las direcciones que faltan con su motivo («usa https» o «su dominio no está comprobado», con enlace a «Dominios»). Sin nada pendiente, el botón pide confirmar la identidad y avisa: «Cualquiera que pueda entrar entrará sin límite de personas. No se puede volver a pruebas; para trabajar en tu equipo, crea otra aplicación.»

**Aplicación en producción:** «Direcciones» dice que sólo valen las `https` de dominios comprobados, y cada rechazo se muestra en su campo. Si `ProductionProblems` trae algo, un aviso arriba dice qué dominio volver a comprobar, y qué direcciones no están en ninguno comprobado.

- [ ] **Step 1: Pruebas que fallan** en `domains.test.ts` (dominio a partir de lo pegado, fecha límite con 1 y 2 fallos) y `organization-domains.spec.ts` con API simulada: añadir, copiar, comprobar sin registro y con él; quitar uno en uso; límite alcanzado; lector sin botones; empresa suspendida; paso a producción con y sin direcciones pendientes; rechazo de una dirección en producción; aviso del dominio perdido; un nombre de 240 caracteres. Axe y sin desbordar a 390 px.
- [ ] **Step 2: Implementar**, con `lazy()` para la página de dominios.
- [ ] **Step 3: Ejecutar** en `src/AuthCenter.Admin`: `npm run lint && npm run typecheck && npm run test:coverage && npm run build && npm run budget && npm run test:e2e -- --trace off` → PASS, entrada ≤ 110 KB
- [ ] **Step 4: Mirar las páginas** a 390, 768 y 1440 px, con contenido real y extremo.
- [ ] **Step 5: Commit** `Add domains and production to the organizations panel`

---

### Task 6: Consola, recorrido y documentación

**Files:**
- Modify: `OrganizationDtos.cs`, `OrganizationAdministrationService.GetByIdAsync`, `src/AuthCenter.Admin/src/features/organizations/OrganizationDetailPage.tsx`, `api/types.ts`, `e2e/organizations-admin.spec.ts`, `tests/AuthCenter.HostedUi.Tests/e2e/organizations.spec.mjs`, `tests/AuthCenter.IntegrationTests/OrganizationAdministrationTests.cs`, `README.md`, `docs/architecture.md`, `docs/authentication-flow.md`, `docs/operations/{OWNER-ACTIONS,RUNBOOKS}.md`

**Interfaces**
- Consumes: todo lo anterior.
- Produces: en `OrganizationDetailDto`, `Domains[] { Name, State, VerifiedAt, LostAt, LosesOn }`; en cada aplicación, `ProductionAt`.

- [ ] **Step 1: Pruebas que fallan** de la consola: el detalle de una empresa muestra sus dominios con su estado y qué aplicaciones están en producción, sólo de lectura.
- [ ] **Step 2: Recorrido real que falla** en `organizations.spec.mjs`, con el DNS simulado: una empresa añade `acme.test`, comprueba sin registro, lo publica, comprueba, pasa su aplicación a producción, y otra persona entra y lee «AuthCenter comprobó que … controla acme.test».
- [ ] **Step 3: Implementar.**
- [ ] **Step 4: Documentar** rutas, errores, ajustes y la revisión semanal. En OPS-19: aplicar `AddOrganizationDomains` **antes** de desplegar; poner `Organizations__AdministratorEmail`; si «Comprobar» dice siempre que el DNS no contesta, poner `Organizations__DnsServers__0=168.63.129.16` (el de Azure); seguir sin encender el autoservicio. En RUNBOOKS: la versión anterior trata las aplicaciones en producción como si estuvieran en pruebas (vuelven el aviso y el límite, y nadie pierde el acceso).
- [ ] **Step 5: Comprobar todo**

```bash
dotnet test
cd src/AuthCenter.Admin && npm run lint && npm run typecheck && npm run test:coverage && npm run build && npm run budget && npm run test:e2e -- --trace off
cd tests/AuthCenter.HostedUi.Tests && npm test && npm run test:e2e -- --trace off && npm run test:sdk -- --trace off
dotnet ef migrations has-pending-model-changes --project src/AuthCenter.Infrastructure --startup-project src/AuthCenter.Api
```

  → PASS, sin pruebas de aplicaciones internas modificadas.
- [ ] **Step 6: Commit** `Show domains in the console and document going to production`

---

## Para las entregas siguientes

- **4:** el logo de una aplicación en pruebas no se muestra en el login, el consentimiento ni el portal; la apariencia y sus enlaces pasan por `ProductionRules` al guardarse en producción. Lo ya anotado en el [plan de la entrega 2](2026-12-28-organization-self-service-connection.md) sigue pendiente.
- **5:** lo anotado en ese mismo plan. La página que nombra el destino al salir sólo hace falta para aplicaciones en pruebas o con el dominio perdido. Un correo a la empresa al primer o segundo fallo de un dominio, y no sólo al perderlo. El runbook de suspensión dice que otra empresa de la misma gente que comprobó el dominio antes de la suspensión lo conserva.
