# Autoservicio, entrega 4 («Acceso») Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Una empresa decide quién entra en sus aplicaciones y cómo: invita a personas y a su equipo, reparte roles, quita accesos, elige la apariencia y ve la actividad.

**Architecture:** Una invitación (`OrganizationInvitation`) es de la empresa y no da nada hasta que la persona acepta. `ExternalApplicationEntry` sigue siendo el único sitio que da un acceso y ahora también lo quita; una invitación pendiente es otra forma de poder entrar. La página `/invitacion` es el login hospedado con un paso más, así que reutiliza inicio de sesión, alta y segundo factor. La actividad es una lista cerrada sobre `AuditLogs`, siempre por `OrganizationId`.

**Tech Stack:** .NET 10, EF Core (SQL Server), xUnit; JavaScript sin dependencias en el login hospedado; React 19, TypeScript, Vite y Playwright. Ningún paquete nuevo.

**Spec:** `docs/superpowers/specs/2026-12-27-organization-self-service-design.md`

## Global Constraints

- «Las pruebas actuales de aplicaciones internas pasan sin modificarse.» Si una falla, se corrige el código. Excepción: listas que enumeran todo.
- Invitaciones: «Caducan a los 7 días y se pueden cancelar o reenviar.» La empresa ve «pendiente», «aceptada» o «caducada». «Nunca si ese correo ya tenía cuenta»: ni en respuestas, ni en tiempos, ni en la actividad.
- «La empresa no ve a la persona hasta que acepta.» «Quien fue retirado por la empresa no vuelve a entrar solo.»
- «Quitar un acceso o cambiar un rol retira sólo los tokens de esa aplicación y avisa sólo a su cliente. La sesión de AuthCenter y las demás aplicaciones siguen.» Se usa `RevokeApplicationGrantsAsync(applicationId, userId)`, nunca `RevokeAllForUserAsync`.
- De una persona, la empresa ve nombre, correo, roles, fecha de acceso y última entrada a esa aplicación. Nunca otras aplicaciones, segundo factor, IP ni última entrada general.
- Límites: 20 miembros por empresa y 50 invitaciones al día por empresa, configurables; 25 personas en pruebas.
- Los correos llevan texto fijo; la empresa sólo pone su nombre y el de la aplicación.
- Una aplicación en pruebas no muestra su logo a quien entra.
- Un recurso de otra empresa responde 404. Toda ruta de empresa lleva `OrganizationAccessAttribute`, y toda operación queda en `AuditLogs` con empresa y actor, en la transacción del cambio.
- CSP `default-src 'self'`: sin scripts ni estilos en línea. Los nombres de empresa, aplicación, rol y persona sólo se escriben como texto.
- Interfaz en español y con palabras corrientes; errores de la API, código, comentarios y commits en inglés.
- Panel: entrada ≤ 110 KB (hoy 103,7) y total ≤ 155 KB (hoy 125,1). No se sube el presupuesto.
- Una sola migración, aditiva: `AddOrganizationInvitations`.

## Decisiones de este plan

El diseño no las fija, o las deja a quien construya:

1. **Una invitación pendiente vale también sin abrir el enlace.** Quien ya tiene cuenta con ese correo confirmado puede ir directamente a la aplicación y aceptar allí: demuestra lo mismo que el enlace.
2. **Una cuenta que nadie confirmó no es de fiar.** Cualquiera pudo crearla con el correo de otro. Al aceptar la invitación, su dueño pone contraseña nueva y desaparecen las sesiones, passkeys, segundo factor y proveedores que tuviera.
3. **Reenviar es invitar otra vez:** enlace y plazo nuevos, y el anterior deja de valer. Como mucho 3 correos al día a la misma dirección desde cada empresa.
4. **Los dominios de correo admitidos valen también para invitar**, como en las aplicaciones internas.
5. **Sin contraseña no hay alta abierta:** si la empresa la apaga, quien no tenga cuenta sólo entra con una invitación. Contraseña o enlace por correo: siempre queda uno.
6. **Un rol tiene un nombre que no cambia,** porque es lo que recibe la aplicación. Se crea y se borra, y no se puede borrar mientras alguien lo tenga. Hasta 20 por aplicación.
7. **La empresa puede volver a invitar a quien retiró;** retirar a alguien anula sus invitaciones pendientes a esa aplicación.
8. **Una entrada silenciosa** (`prompt=none`) actualiza la última entrada, pero no aparece en la actividad.
9. **Invitar al equipo pide confirmar la identidad,** como cambiar un papel. Invitar a una aplicación, no.
10. **La apariencia es la del diseño:** nombre, dos colores, logo por dirección y tres enlaces. Los estilos y la subida del logo del [PR 86](https://github.com/Eduard0corona/AuthCenter/pull/86) son otro trabajo, aún sin aprobar.

## Review Focus

1. Alguien creó antes una cuenta con el correo de la persona invitada y no lo confirmó: al aceptar, esa contraseña, sus passkeys y sus sesiones ya no sirven (Task 2).
2. El correo de la empresa abre los enlaces para analizarlos: abrir la invitación no la gasta ni crea nada (Tasks 2 y 3).
3. Se abre la invitación con otra cuenta iniciada, después de reenviarla, de cancelarla o de haberla aceptado: se dice qué pasa y cómo seguir (Tasks 2 y 3).
4. La empresa quita a una persona en el mismo instante en que acepta, entra o renueva: nunca queda dentro ni con tokens (Task 4).
5. Una persona se fue o borró su cuenta: su correo no aparece en invitaciones, búsqueda ni actividad (Tasks 1, 4 y 6).

## Preparación

Empieza desde `main` con las entregas 1 a 3. Las pruebas `[RelationalFact]` y las del login hospedado necesitan SQL Server y `AUTHCENTER_RELATIONAL_TEST_CONNECTION`, como en `.github/workflows/ci.yml`. Si el [PR 87](https://github.com/Eduard0corona/AuthCenter/pull/87) se fusiona antes, la migración se vuelve a generar encima de la suya.

## Archivos

| Archivo | Responsabilidad |
|---|---|
| `src/AuthCenter.Domain/Entities/OrganizationInvitation.cs` | Una invitación y en qué estado está |
| `src/AuthCenter.Infrastructure/Services/Organizations/OrganizationInvitationService.cs` | Invitar, reenviar, cancelar y listar |
| `src/AuthCenter.Infrastructure/Services/Organizations/InvitationAcceptance.cs` | Qué ofrece un enlace y aceptarlo |
| `src/AuthCenter.Infrastructure/Services/Organizations/OrganizationPeopleService.cs` | Personas y roles de una aplicación |
| `src/AuthCenter.Infrastructure/Services/Organizations/OrganizationActivity.cs` | La lista cerrada de lo que ve la empresa |
| `src/AuthCenter.Domain/Common/BrandColors.cs` | Si un color deja leer |
| `src/AuthCenter.Api/wwwroot/assets/invitation.js` | El paso de la invitación en el login hospedado |
| `src/AuthCenter.Admin/src/organizations/{invitations,people,activity}/` | Páginas nuevas del panel, cargadas bajo demanda |

---

### Task 1: Invitar

**Files:**
- Create: `OrganizationInvitation.cs`, `OrganizationInvitationService.cs`, `src/AuthCenter.Application/Interfaces/IOrganizationInvitationService.cs`, `src/AuthCenter.Contracts/{Requests,Responses}/Organizations/OrganizationInvitation*.cs`, `src/AuthCenter.Api/Controllers/OrganizationInvitationsController.cs`, configuración de EF y migración `AddOrganizationInvitations`
- Modify: `UserApplicationAccess.cs` (`DateTime? LastEntryAt`, que usa la Task 4), `OrganizationSettings.cs` y su validador, `OrganizationRequestValidators.cs`, `OrganizationResponses.cs`, `RateLimitingExtensions.cs`, `RetentionCleanupService.cs`, `EventTypes.cs`, `AdminApiMetadataController.cs`, `InfrastructureServiceExtensions.cs`, `appsettings.json`
- Test: `tests/AuthCenter.IntegrationTests/{OrganizationInvitationTests,OrganizationIsolationTests}.cs`

**Interfaces**
- Consumes: `OrganizationChanges.RunAsync`, `db.AddAudit(...)`, `ExternalApplications.People`, `EmailDomains.IsAllowed`, `IEmailService.SendNotificationAsync`, `OidcSettings.NormalizedPublicOrigin`.
- Produces:

```csharp
public class OrganizationInvitation
{
    public Guid Id; public Guid OrganizationId;
    public Guid? ApplicationSystemId; public Guid? RoleId;      // a una aplicación, con rol opcional…
    public OrganizationMemberRole? MemberRole;                  // …o al equipo: exactamente una de las dos
    public string? Email; public string? NormalizedEmail;       // 256; vacíos desde que se acepta
    public string TokenHash;                                    // SHA-256 en hexadecimal, único
    public DateTime CreatedAt; public DateTime ExpiresAt; public Guid InvitedByUserId;
    public DateTime? AcceptedAt; public Guid? AcceptedByUserId;
    public DateTime? EndedAt;                                   // cancelada, reenviada o anulada
}

/// The invitations that still let somebody in: not accepted, not ended, not expired.
internal static IQueryable<OrganizationInvitation> OrganizationInvitations.Pending(AuthCenterDbContext db, DateTime now);

public interface IOrganizationInvitationService
{
    Task<IReadOnlyList<OrganizationInvitationDto>> GetTeamAsync(OrganizationAccess access, CancellationToken ct = default);
    Task<IReadOnlyList<OrganizationInvitationDto>?> GetApplicationAsync(OrganizationAccess access, Guid applicationId, CancellationToken ct = default);
    Task<OperationResult<OrganizationInvitationDto>> InviteToTeamAsync(OrganizationAccess access, InviteToTeamRequest request, CancellationToken ct = default);
    Task<OperationResult<OrganizationInvitationDto>> InviteToApplicationAsync(OrganizationAccess access, Guid applicationId, InviteToApplicationRequest request, CancellationToken ct = default);
    Task<OperationResult<OrganizationInvitationDto>> ResendAsync(OrganizationAccess access, Guid invitationId, CancellationToken ct = default);
    Task<OperationResult> CancelAsync(OrganizationAccess access, Guid invitationId, CancellationToken ct = default);
}
// InviteToTeamRequest { Email, Role: "Administrator"|"Reader" }; InviteToApplicationRequest { Email, RoleId? }
// OrganizationInvitationDto { Id, Email, State: "Pending"|"Accepted"|"Expired", Role?, SentAt, ExpiresAt, AcceptedAt? }
```

- Rutas: `GET` y `POST …/{organizationId}/invitations` (equipo; `POST` con prueba `organization.member.change`), `GET` y `POST …/applications/{applicationId}/invitations`, `POST …/invitations/{invitationId}/resend`, `DELETE …/invitations/{invitationId}`. Leen los miembros; cambian los administradores. Límite `organization-invitation`: 100 por hora y persona.
- Enlace: `{PublicOrigin}/invitacion?token=<32 bytes en base64url>`. El token sólo existe en el correo.
- Ajustes: `Organizations:MaxMembers` (20, de 1 a 1000) y `Organizations:MaxInvitationsPerDay` (50, de 1 a 10000).
- Errores: `INVITATION_NOT_FOUND` 404; `EMAIL_DOMAIN_NOT_ALLOWED` y `ROLE_NOT_FOUND` 400; `ALREADY_INVITED`, `ALREADY_IN_APPLICATION`, `ALREADY_A_MEMBER`, `MEMBER_LIMIT_REACHED`, `INVITATION_LIMIT_REACHED`, `INVITATION_RECIPIENT_LIMIT`, `APPLICATION_INACTIVE` 409.
- Auditoría: `ORGANIZATION_INVITATION_SENT` y `ORGANIZATION_INVITATION_CANCELED`, con el id de la invitación y su destino, **sin el correo**.

Correo, dirigido a la dirección y no a un nombre: asunto «{Empresa} te invita a {Aplicación}» o «{Empresa} te invita a su equipo»; texto «Para aceptar, abre el enlace antes del {fecha}. Si no esperabas esta invitación, ignora este mensaje: no pasa nada hasta que alguien la acepte.»; botón «Ver la invitación».

- [ ] **Step 1: Pruebas que fallan** en `OrganizationInvitationTests`:
  - `Invite_SendsOneEmail_AndGivesNothing`: un correo con el enlace; ni acceso ni miembro; la tabla guarda el hash y no el token.
  - `Invite_AnswersTheSame_WithAndWithoutAccount`: correo sin cuenta, con cuenta, con cuenta sin confirmar y con cuenta inactiva dan la misma respuesta, lista y auditoría.
  - `Invite_SomebodyWhoIsAlreadyIn_IsRefused` y `Twice_AsksToResend`, sin distinguir mayúsculas.
  - `Resend_ReplacesTheLink`: el hash anterior queda con `EndedAt`; una sola fila visible; plazo de 7 días desde ahora.
  - `DailyLimit_CountsResends` (la 51.ª) y `Recipient_GetsThreeADay`; con dos a la vez, `[RelationalFact]`.
  - `TeamLimit_CountsMembersAndPending`: con 18 miembros y 2 pendientes, `MEMBER_LIMIT_REACHED`.
  - `Role_OfAnotherApplication_IsRefused`.
  - `List_HidesWhoLeft`: una aceptada muestra el correo actual mientras la persona siga dentro, y desaparece si se fue, la retiraron o borró su cuenta.
  - `EmailThatFails_LeavesNoInvitation`: se guardan juntos.
  - `Cleanup_DeletesThemThirtyDaysAfterTheyExpire`.
- [ ] **Step 2: Rutas en `OrganizationIsolationTests`**, con una invitación al equipo y otra a una aplicación en cada empresa de prueba.
- [ ] **Step 3: Implementar** dentro de `OrganizationChanges.RunAsync`; los límites diarios cuentan las filas de las últimas 24 horas.
- [ ] **Step 4: Ejecutar** `dotnet test --filter "FullyQualifiedName~Invitation|FullyQualifiedName~OrganizationIsolation|FullyQualifiedName~Retention"` → PASS
- [ ] **Step 5: Commit** `Let organizations invite people`

---

### Task 2: Aceptar una invitación

**Files:**
- Create: `InvitationAcceptance.cs`, `src/AuthCenter.Contracts/{Requests,Responses}/Auth/Invitation*.cs`
- Modify: `ExternalApplicationEntry.cs`, `ApplicationJoinService.cs`, `AuthService.cs` y su interfaz, `UiSessionController.cs`, `RateLimitingExtensions.cs`, `EventTypes.cs`
- Test: `tests/AuthCenter.IntegrationTests/InvitationAcceptanceTests.cs`, `ExternalApplicationSignInTests.cs`

**Interfaces**
- Consumes: `OrganizationInvitations.Pending`, `OrganizationLock`, `ExternalApplications.Scopes`, `OrganizationMemberships.WithdrawnFromPanel`.
- Produces:

```csharp
public sealed class InvitationAcceptance
{
    /// What the link offers, without changing anything. Failure: INVITATION_NOT_AVAILABLE or INVITATION_EXPIRED.
    public Task<OperationResult<InvitationOfferDto>> DescribeAsync(string token, Guid? signedInUserId, CancellationToken ct);
    public Task<OperationResult<AcceptedInvitationDto>> AcceptAsync(string token, Guid userId, CancellationToken ct);
}
// InvitationOfferDto { OrganizationName, ApplicationName?, ApplicationCode, MemberRole?, Email, Scopes[], InTesting,
//   Account: "None"|"Unconfirmed"|"Ready", AsksPassword, IsAccepted }
// AcceptedInvitationDto { ApplicationUrl?, OrganizationId? }

Task<OperationResult<AuthResponse>> IAuthService.RegisterInvitedAsync(RegisterInvitedRequest request, string? ipAddress, string? userAgent, CancellationToken ct = default);
// RegisterInvitedRequest { Token, FullName, Password? }
```

- Rutas: `POST /ui-api/session/invitation/{describe,register,accept}`. Las dos primeras sin sesión; `accept` con sesión y CSRF. Límites de `Register`.
- `ApplicationCode` es la aplicación hacia la que se inicia sesión: la de la invitación, o `AUTHCENTER_ORGANIZATIONS` si es al equipo.
- `ApplicationUrl`: la primera dirección de regreso sin el final que ponen los SDK (`/signin-authcenter`, `/callback`); si termina en otra cosa, su origen.
- Errores: `INVITATION_NOT_AVAILABLE` 404 (no existe, cancelada, reemplazada, aceptada por otra persona, empresa suspendida o cerrada, aplicación apagada, cuenta inactiva), `INVITATION_EXPIRED` 410, `INVITATION_FOR_ANOTHER_ACCOUNT` 409, `ACCOUNT_EXISTS` 409, `MEMBER_LIMIT_REACHED` y `APPLICATION_TEST_LIMIT_REACHED` 409.
- Auditoría: `APPLICATION_JOINED` como hoy, con `invitationId`; `ORGANIZATION_MEMBER_JOINED`.

Reglas:

| Cuenta con ese correo | `register` |
|---|---|
| No hay | La crea con el correo confirmado, y con contraseña sólo si la aplicación la admite |
| Sin confirmar | Pone nombre y contraseña, confirma el correo y borra sesiones, dispositivos de confianza, passkeys, segundo factor y proveedores vinculados (decisión 2) |
| Confirmada | `ACCOUNT_EXISTS`: hay que iniciar sesión |

Después sigue el inicio de sesión normal hacia `ApplicationCode`, con su segundo factor. Quien crea la cuenta así no ve la pregunta de unirse al panel.

`ExternalApplicationEntry.CheckAsync` da por abierta la aplicación, y no mira un acceso retirado, si hay una invitación pendiente para el correo confirmado de la persona. Los dominios admitidos y el límite de pruebas siguen valiendo. `EnterAsync` usa esa invitación, venga del enlace o del consentimiento: da su rol (o el predeterminado), reactiva el acceso retirado con fecha de hoy y la marca como aceptada, vaciando su correo.

- [ ] **Step 1: Pruebas que fallan** en `InvitationAcceptanceTests`:
  - `NewPerson_CreatesTheAccount_AndEnters`: correo confirmado, rol de la invitación, consentimiento con los datos del cliente; la aplicación ya no vuelve a preguntar.
  - `UnconfirmedAccount_IsTakenBack`: tras crearla otra persona con contraseña, passkey, segundo factor y sesión abierta, nada de eso sirve después.
  - `Describe_ChangesNothing`: 20 veces, sin sesión; la invitación sigue pendiente.
  - `Accept_NeedsThatConfirmedEmail`: otra cuenta recibe `INVITATION_FOR_ANOTHER_ACCOUNT` y no cambia nada.
  - `OldLink_AfterResendingOrCanceling_IsNotAvailable`; `Expired_SaysSo`, justo antes y justo después de 7 días.
  - `AcceptTwice_IsTheSame`, también dos a la vez (`[RelationalFact]`): un acceso, un evento.
  - `WithdrawnPerson_ComesBackOnlyInvited`, con y sin la aplicación abierta.
  - `InviteOnly_WithAPendingInvitation_MayBeAcceptedAtConsent` (decisión 1).
  - `TestLimit_AppliesToInvitedPeople`, con dos a la vez por la última plaza (`[RelationalFact]`).
  - `Team_JoinsWithItsRole`: exige el segundo factor para abrir el panel; con el autoservicio apagado también funciona; quien fue retirado del panel recibe `INVITATION_NOT_AVAILABLE`.
  - `SuspendedOrganization_AcceptsNobody`, y al reactivarla el mismo enlace vale si no caducó.
  - `WithoutPassword_TheAccountHasNone`: entra con el enlace por correo.
- [ ] **Step 2: Implementar.** Al equipo, los bloqueos van en el orden de `OrganizationLock`: persona y después empresa.
- [ ] **Step 3: Ejecutar** `dotnet test --filter "FullyQualifiedName~Invitation|FullyQualifiedName~ExternalApplication|FullyQualifiedName~Organization|FullyQualifiedName~Join"` → PASS
- [ ] **Step 4: Commit** `Let an invited person in when they accept`

---

### Task 3: La página de la invitación

**Files:**
- Create: `wwwroot/assets/invitation.js`, `tests/AuthCenter.HostedUi.Tests/e2e/invitations.spec.mjs`
- Modify: `HostedPages.cs` y `Program.cs` (`/invitacion` sirve `login.html`, con `no-referrer`), `login.html`, `login.js`, `portal.js`, `OAuthConsentGrantDto` (`NeedsInvitation`), `e2e/{support,portal.spec}.mjs`

**Interfaces**
- Consumes: rutas de la Task 2; `continueSignIn`, `registerForm` y las vistas de segundo factor de `login.js`.
- Produces: en `support.mjs`, `invite(request, organizationId, { applicationId?, email, role? })`, que devuelve el enlace del correo.

El token sale de la barra de direcciones al abrir, como en `/magic-link`; si la persona pide un enlace por correo para iniciar sesión, viaja en el mismo almacén de 15 minutos.

| Situación | Lo que ve |
|---|---|
| Sin sesión, cuenta `Ready` | «{Empresa} te invita a {Aplicación}», «Inicia sesión con {correo} para verla.» y el inicio de sesión con ese correo fijo |
| Sin sesión, `None` | El alta con ese correo fijo; sin contraseña si la aplicación no la usa. Botón «Crear cuenta y continuar» |
| Sin sesión, `Unconfirmed` | Lo mismo, con «Ya había una cuenta con este correo, pero nadie lo confirmó. Elige una contraseña nueva: la anterior dejará de servir.» |
| Con esa cuenta | A una aplicación: los datos que recibirá la empresa y el aviso de pruebas o dominio, como al entrar. Al equipo: «Podrás {administrar la empresa / ver la empresa, sin cambiar nada}.» «Aceptar» y «Ahora no» |
| Con otra cuenta | «Esta invitación es para {correo} y ahora usas {otro}.» «Cambiar de cuenta» |
| Aceptada | «Ya tienes acceso a {Aplicación}.» y «Ir a {servidor}», o «Ir a {Empresa}» en el panel |
| `INVITATION_EXPIRED` | «Esta invitación caducó. Pide otra a quien te invitó.» |
| `INVITATION_NOT_AVAILABLE` | «Esta invitación ya no sirve. Puede que te enviaran otra más reciente o que la cancelaran.» |

En el portal, al salir de una aplicación con `NeedsInvitation`, la pregunta añade: «Para volver necesitarás otra invitación.»

- [ ] **Step 1: Pruebas de navegador que fallan:** cada fila de la tabla a 390 y 1440 px, con nombres de 100 caracteres y uno escrito de derecha a izquierda, sin errores de axe; recargar no pierde ni gasta nada; doble clic en «Aceptar»; el token no queda en la dirección ni en el historial; abrir la página sin JavaScript no cambia la invitación.
- [ ] **Step 2: Implementar.**
- [ ] **Step 3: Ejecutar** en `tests/AuthCenter.HostedUi.Tests`: `npm test && npm run test:e2e -- --trace off` → PASS
- [ ] **Step 4: Commit** `Add the page of an invitation`

---

### Task 4: Personas y roles

**Files:**
- Create: `OrganizationPeopleService.cs`, `src/AuthCenter.Application/Interfaces/IOrganizationPeopleService.cs`, `src/AuthCenter.Contracts/{Requests,Responses}/Organizations/OrganizationPeople*.cs`, `src/AuthCenter.Api/Controllers/OrganizationPeopleController.cs`
- Modify: `ExternalApplicationEntry.cs`, `OAuthAuthorizationService.cs` (`LastEntryAt`), `RoleService.cs`, `OrganizationResponses.cs`, `OrganizationRequestValidators.cs`, `EventTypes.cs`, `AdminApiMetadataController.cs`
- Test: `tests/AuthCenter.IntegrationTests/{OrganizationPeopleTests,ExternalApplicationClaimsTests,OrganizationIsolationTests}.cs`

**Interfaces**
- Consumes: `OrganizationChanges.RunAsync`, `OrganizationLock.AcquireForPeopleOfApplicationAsync`, `RevokeApplicationGrantsAsync`, `OrganizationInvitations.Pending`.
- Produces:

```csharp
public interface IOrganizationPeopleService
{
    Task<OrganizationPeopleDto?> GetAsync(OrganizationAccess access, Guid applicationId, string? search, int page, CancellationToken ct = default);
    Task<OperationResult> RemoveAsync(OrganizationAccess access, Guid applicationId, Guid userId, CancellationToken ct = default);
    Task<OperationResult<OrganizationPersonDto>> SetRolesAsync(OrganizationAccess access, Guid applicationId, Guid userId, SetPersonRolesRequest request, CancellationToken ct = default);
    Task<IReadOnlyList<OrganizationRoleDto>?> GetRolesAsync(OrganizationAccess access, Guid applicationId, CancellationToken ct = default);
    Task<OperationResult<OrganizationRoleDto>> CreateRoleAsync(OrganizationAccess access, Guid applicationId, CreateOrganizationRoleRequest request, CancellationToken ct = default);
    Task<OperationResult> DeleteRoleAsync(OrganizationAccess access, Guid applicationId, Guid roleId, CancellationToken ct = default);
}
// OrganizationPeopleDto { People[] { UserId, FullName, Email, Roles[] { Id, Name }, JoinedAt, LastEntryAt? }, Total, Page, PageSize: 50 }
// SetPersonRolesRequest { RoleIds[] }; CreateOrganizationRoleRequest { Name }; OrganizationRoleDto { Id, Name, People, IsDefault }

/// Withdraws a person: the record stays inactive, so that they cannot enter again by themselves.
internal Task ExternalApplicationEntry.WithdrawAsync(OAuthClient client, Guid userId, CancellationToken ct);
```

- Rutas bajo `…/applications/{applicationId}`: `GET people?search=&page=`, `DELETE people/{userId}`, `PUT people/{userId}/roles`, `GET` y `POST roles`, `DELETE roles/{roleId}`. Límite `organization-application-change` en los cambios.
- Nombre de rol: de 1 a 50 letras, números, espacios, `-` o `_`; único en la aplicación sin distinguir mayúsculas. Es el claim `role` del token.
- Errores: `PERSON_NOT_FOUND` y `ROLE_NOT_FOUND` 404; `ROLE_EXISTS`, `ROLE_IN_USE` (alguien lo tiene, es el predeterminado o lo da una invitación pendiente) y `ROLE_LIMIT_REACHED` 409.
- Auditoría: `ORGANIZATION_PERSON_REMOVED`, `ORGANIZATION_PERSON_ROLES_CHANGED`, `ORGANIZATION_ROLE_CREATED`, `ORGANIZATION_ROLE_DELETED`, con el código de la aplicación.

- [ ] **Step 1: Pruebas que fallan** en `OrganizationPeopleTests`:
  - `List_ShowsOnlyWhoIsIn`: ni quien fue invitado y no aceptó, ni quien se fue, ni cuentas borradas; el JSON sólo tiene los campos del DTO.
  - `Search_LooksOnlyInTheApplication`: el correo de alguien con cuenta que no está dentro da cero resultados.
  - `Pages_AreStable`: 120 personas con el mismo nombre, en 3 páginas sin repetir ni saltar.
  - `Remove_EndsOnlyThisApplication`: su token de renovación deja de valer, el cliente recibe un aviso de cierre, y siguen vivos la sesión de AuthCenter, otra aplicación de la misma empresa y una interna.
  - `RemovedPerson_CannotComeBackAlone`, con la aplicación abierta; sus invitaciones pendientes a ella quedan anuladas.
  - `Roles_ReachTheNextToken`: el token anterior no se renueva y el nuevo lleva el rol; guardar los mismos no revoca nada.
  - `RemovingWhileTheyEnter_LeavesNothing` `[RelationalFact]`, 20 rondas contra aceptar, pedir código y canjearlo.
  - `Role_InUse_CannotBeDeleted`; `Role_OfAnotherApplication_IsNotFound`.
  - `LastEntry_IsOfThisApplication`.
- [ ] **Step 2: Prueba que falla** en `ExternalApplicationClaimsTests`: `GlobalRoleOfAuthCenter_NeverReachesAnOrganization`. Hoy `GetRoleNamesForUserAsync(userId, applicationId)` incluye los roles sin aplicación, y el nombre de un rol interno llegaría a la empresa.
- [ ] **Step 3: Rutas en `OrganizationIsolationTests`**; la búsqueda y las páginas, con prueba propia: buscar en una empresa el correo de una persona de otra no devuelve nada.
- [ ] **Step 4: Implementar.** Los cambios toman el bloqueo de la empresa y después el de las personas de la aplicación.
- [ ] **Step 5: Ejecutar** `dotnet test --filter "FullyQualifiedName~OrganizationPeople|FullyQualifiedName~ExternalApplication|FullyQualifiedName~OrganizationIsolation|FullyQualifiedName~Role"` → PASS
- [ ] **Step 6: Commit** `Let organizations manage the people and roles of their applications`

---

### Task 5: Cómo se entra y apariencia

**Files:**
- Create: `BrandColors.cs`, `src/AuthCenter.Contracts/Requests/Organizations/{UpdateApplicationAccess,UpdateApplicationAppearance}Request.cs`
- Modify: `OrganizationApplicationService.cs` y su interfaz, `OrganizationApplicationsController.cs`, `OrganizationApplicationDtos.cs`, `OrganizationRequestValidators.cs`, `ApplicationService.cs`, `AccountManagementService.cs`, `OAuthAuthorizationService.cs`, `EventTypes.cs`
- Delete: `UpdateOrganizationApplicationRequest` y su ruta `PUT …/{applicationId}`
- Test: `tests/AuthCenter.UnitTests/Validators/BrandColorsTests.cs`, `tests/AuthCenter.IntegrationTests/{OrganizationApplicationTests,OrganizationProductionTests,ExternalApplicationSignInTests}.cs`

**Interfaces**
- Produces:

```csharp
Task<OperationResult<OrganizationApplicationDto>> UpdateAccessAsync(OrganizationAccess access, Guid applicationId, UpdateApplicationAccessRequest request, CancellationToken ct = default);
Task<OperationResult<OrganizationApplicationDto>> UpdateAppearanceAsync(OrganizationAccess access, Guid applicationId, UpdateApplicationAppearanceRequest request, CancellationToken ct = default);
// UpdateApplicationAccessRequest { Entry, AllowPassword, AllowEmailLink, RequireMfa, EmailDomains[], DefaultRoleId?, Version }
// UpdateApplicationAppearanceRequest { Name, PrimaryColor, BackgroundColor, LogoUrl?, SupportUrl?, PrivacyUrl?, TermsUrl?, Version }
// OrganizationApplicationDto cambia Entry por Access { … } y gana Appearance { … }, con los mismos campos

public static class BrandColors
{
    /// Whether white text on the primary colour and the text of the pages on the background reach 4.5:1.
    public static bool AreReadable(string primary, string background);
}
```

- Rutas: `PUT …/applications/{applicationId}/access` y `…/appearance`, administrador.
- Validación: contraseña o enlace, al menos uno; hasta 20 dominios, normalizados con `DomainNames.Normalize`, que juntos quepan en 1000 caracteres; colores `#RRGGBB` legibles; las cuatro direcciones con `https`, también en pruebas. En producción, las direcciones **nuevas** pasan por `ProductionRules` (`ADDRESS_NOT_IN_VERIFIED_DOMAIN`), como las de la conexión.
- Auditoría: `ORGANIZATION_APPLICATION_ACCESS_CHANGED` y `ORGANIZATION_APPLICATION_APPEARANCE_CHANGED`, con lo de antes y lo de después; `ORGANIZATION_APPLICATION_UPDATED` sigue en la lista de eventos por los que ya existen.

- [ ] **Step 1: Pruebas que fallan:**
  - `Access_AppliesToTheNextSignIn`: sin contraseña, el login no la pide y sólo ofrece enlace y passkey; con segundo factor obligatorio, lo pide también a quien llega con la sesión abierta.
  - `Access_NeedsAWayIn`: apagar los dos, 400. `DefaultRole_OfAnotherApplication_IsRefused`.
  - `EmailDomains_StopNewPeople_NotThoseInside`.
  - `Logo_IsNotShownInTesting`: vacío en la marca pública, en las opciones de login y en la lista de aplicaciones del portal; aparece al pasar a producción. El panel siempre lo recibe.
  - `Appearance_InProduction_NeedsAVerifiedDomain`: sólo las nuevas; con el dominio perdido se puede guardar un color.
  - `SilentRequest_NeverTellsWhetherAPersonMayEnter`: con sesión y sin acceso, `prompt=none` responde `consent_required` siempre: aplicación abierta, sólo con invitación, dominio de correo no admitido, persona retirada, límite lleno o segundo factor pendiente.
  - `BrandColorsTests`: `#2563EB`/`#F8FAFC` se leen; `#FACC15` como principal y `#111827` como fondo, no.
- [ ] **Step 2: Implementar.**
- [ ] **Step 3: Ejecutar** `dotnet test --filter "FullyQualifiedName~BrandColors|FullyQualifiedName~Organization|FullyQualifiedName~ExternalApplication|FullyQualifiedName~Branding"` → PASS
- [ ] **Step 4: Commit** `Let organizations choose how people sign in and how it looks`

---

### Task 6: Actividad

**Files:**
- Create: `OrganizationActivity.cs`, `src/AuthCenter.Application/Interfaces/IOrganizationActivityService.cs`, `src/AuthCenter.Contracts/Responses/Organizations/OrganizationActivityDtos.cs`, `src/AuthCenter.Api/Controllers/OrganizationActivityController.cs`
- Modify: `IAuditService` y `AuditService` (`organizationId`), `AuthService.cs`, `OAuthAuthorizationService.cs`, `OrganizationApplicationService.cs` (código de aplicación en sus eventos)
- Test: `tests/AuthCenter.IntegrationTests/{OrganizationActivityTests,OrganizationIsolationTests}.cs`

**Interfaces**
- Produces: `Task<OrganizationActivityDto?> GetAsync(OrganizationAccess access, Guid? applicationId, string? before, CancellationToken ct = default)`, en `GET …/{organizationId}/activity?applicationId=&before=`, para cualquier miembro, de 50 en 50.

```csharp
// OrganizationActivityDto { Events[], Before? }
// OrganizationActivityEventDto { Id, At, Kind, Succeeded, ApplicationName?, Actor?, Person?, Detail? }
// ActivityPersonDto { Kind: "Person"|"Gone"|"AuthCenter", Name?, Email? }
```

La consulta es sólo por `OrganizationId` y una tabla cerrada `Action → Kind`. Para eso, dos eventos que ya existen pasan a llevar la empresa cuando la aplicación es externa:

- `OAUTH_AUTHORIZATION_GRANTED`, si la entrada no fue silenciosa: «entró».
- `LOGIN_FAILED` y `LOGIN_LOCKED_OUT`, sólo si la persona tenía acceso en ese momento: «no pudo entrar». La comprobación se hace siempre, exista o no la cuenta, para que el tiempo no lo revele.

Quién se nombra, decidido al leer:

| Persona | Se muestra |
|---|---|
| Está en la aplicación, o la empresa la retiró | Nombre y correo |
| Se fue de la aplicación o borró su cuenta | «Persona que ya no está» |
| Es o fue del equipo y su cuenta existe, en los cambios del equipo | Nombre y correo |
| Actuó el administrador de AuthCenter (suspender, reactivar, reabrir, nombrar administrador) | «AuthCenter» |

`Detail` sale de una lista de campos por tipo (papel, rol, dominio), nunca de `MetadataJson` entero.

- [ ] **Step 1: Pruebas que fallan** en `OrganizationActivityTests`:
  - `EveryOrganizationEvent_IsShownOrHiddenOnPurpose`: recorre `EventTypes`; un `ORGANIZATION_*` nuevo sin clasificar la hace fallar.
  - `FailedSignIns_OnlyOfWhoIsIn`: con cuenta y sin acceso, y sin cuenta, no aparece nada.
  - `WhoNeverAccepted_LeavesNoTrace`: iniciar sesión, denegar, pedir enlace y registrarse sin aceptar no aparecen.
  - `WhoLeft_HasNoName` y `WhoWasRemoved_KeepsIt`; tras borrar la cuenta, ninguno de los dos.
  - `Json_HasNoOtherData`: ni IP, ni navegador, ni segundo factor, ni otras aplicaciones, ni el correo de una invitación.
  - `Pages_AreStable` con 120 eventos del mismo instante.
- [ ] **Step 2: En `OrganizationIsolationTests`:** `applicationId` y `before` de otra empresa no devuelven nada suyo.
- [ ] **Step 3: Implementar.**
- [ ] **Step 4: Ejecutar** `dotnet test --filter "FullyQualifiedName~Activity|FullyQualifiedName~OrganizationIsolation|FullyQualifiedName~Audit|FullyQualifiedName~Login"` → PASS
- [ ] **Step 5: Commit** `Show organizations their own activity`

---

### Task 7: Invitaciones, personas y roles en el panel

**Files:**
- Create: `src/AuthCenter.Admin/src/organizations/invitations/{InvitationForm,InvitationList}.tsx`, `invitations.ts`, `invitations.test.ts`; `people/{PeoplePage,RolesSection}.tsx`, `people.ts`; `applications/ApplicationShell.tsx`; `e2e/organization-people.spec.ts`
- Modify: `OrganizationsRouter.tsx`, `MembersPage.tsx` (pasa a cargarse bajo demanda), `ApplicationPage.tsx`, `applications.ts`, `organizations.ts`, `organizations.css`, `api/types.ts`

**Interfaces**
- Consumes: rutas, errores y DTO de las Tasks 1 y 4.
- Produces: `ApplicationShell` lee la aplicación, pone su título, sus avisos y sus pestañas, y la da a sus páginas: «Conexión» (`/aplicaciones/{id}`, la de hoy sin «Quién entra»), «Personas» (`…/personas`), «Acceso» y «Apariencia» (Task 8).

- **Equipo:** «Invitar a alguien» pide correo y papel, y confirma la identidad. Debajo, las invitaciones con su estado, «Reenviar» y «Cancelar». Al llegar al límite dice: «Tu equipo ya tiene {n} personas, contando las invitadas.»
- **Personas:** buscador, lista con roles, «Entró por primera vez» y «Última entrada»; «Cambiar roles» y «Quitar» por persona; «Invitar a alguien» con correo y rol; invitaciones; roles de la aplicación.
- «Quitar» pregunta: «{Nombre} saldrá de {Aplicación} en unos minutos como mucho y no podrá volver si no la invitas. Su cuenta de AuthCenter y sus otras aplicaciones no cambian.»
- `ALREADY_INVITED` ofrece «Reenviar». Después de invitar: «Enviamos la invitación a {correo}. Caduca el {fecha}.»
- El aviso «Todavía no puede entrar nadie» lleva a «Personas» para invitar.

- [ ] **Step 1: Pruebas que fallan** en `invitations.test.ts` y `organization-people.spec.ts` con API simulada: invitar, reenviar y cancelar; cada error con su texto; lista vacía, 50 y 120 personas; búsqueda sin resultados; cambiar roles y quitar; crear y borrar un rol, y uno en uso; lector sin botones; empresa suspendida; correo de 256 caracteres. Axe y sin desbordar a 390 px.
- [ ] **Step 2: Implementar.**
- [ ] **Step 3: Ejecutar** en `src/AuthCenter.Admin`: `npm run lint && npm run typecheck && npm run test:coverage && npm run build && npm run budget && npm run test:e2e -- --trace off` → PASS
- [ ] **Step 4: Mirar las páginas** a 390, 768 y 1440 px, con contenido real y extremo.
- [ ] **Step 5: Commit** `Add invitations, people and roles to the organizations panel`

---

### Task 8: Acceso, apariencia y actividad en el panel

**Files:**
- Create: `applications/{AccessPage,AppearancePage}.tsx`, `applications/appearance.ts`, `applications/appearance.test.ts`, `activity/{ActivityPage.tsx,activity.ts,activity.test.ts}`, `e2e/organization-access.spec.ts`
- Modify: `OrganizationsRouter.tsx`, `OrganizationShell.tsx` (pestaña «Actividad»), `ApplicationShell.tsx`, `connection.ts`, `api/types.ts`
- Delete: `applications/AccessForm.tsx`

**Interfaces**
- Consumes: rutas y DTO de las Tasks 5 y 6; `useApplicationForm`, `SaveFooter`, `Field`.

- **Acceso:** quién entra; con qué (contraseña, enlace por correo; «Las passkeys funcionan siempre»); segundo factor; dominios de correo; rol de quien entra. Al apagar la contraseña con la aplicación abierta: «Quien no tenga cuenta en AuthCenter sólo podrá entrar si le invitas.»
- **Apariencia:** nombre, colores, logo y enlaces, con una vista previa del login. En pruebas: «El logo se verá cuando la aplicación pase a producción.» Color ilegible: «Con este color no se leen bien los botones. Elige uno más oscuro.» o «Con este fondo no se lee bien el texto. Elige uno más claro.»
- **Actividad:** lista por días, con filtro por aplicación y «Ver más». Cada tipo tiene su frase; uno que el panel no conozca se omite. Vacía: «Aquí verás los cambios de tu equipo y las entradas a tus aplicaciones.»

- [ ] **Step 1: Pruebas que fallan:** textos de cada tipo de evento, que cubren la tabla entera de la Task 6; colores en el límite de 4,5:1, iguales que en `BrandColorsTests`; navegador con API simulada: guardar, conflicto de versión, rechazo de una dirección en su campo, salir sin guardar, logo que no carga, «Ver más», persona que ya no está, lector y empresa suspendida. Axe y sin desbordar a 390 px.
- [ ] **Step 2: Implementar.** Los colores de la vista previa se ponen con `style.setProperty`, que la CSP admite.
- [ ] **Step 3: Ejecutar** los mismos comandos de la Task 7 → PASS, entrada ≤ 110 KB y total ≤ 155 KB
- [ ] **Step 4: Mirar las páginas** a 390, 768 y 1440 px, con contenido real y extremo.
- [ ] **Step 5: Commit** `Add access, appearance and activity to the organizations panel`

---

### Task 9: Recorrido, consola y documentación

**Files:**
- Modify: `src/AuthCenter.Admin/src/features/system-log/entities.ts`, `tests/AuthCenter.HostedUi.Tests/e2e/organizations.spec.mjs`, `tests/AuthCenter.HostedUi.Tests/sdk/`, `README.md`, `docs/{architecture,authentication-flow}.md`, `docs/operations/{OWNER-ACTIONS,RUNBOOKS,CONSOLE-RUNBOOKS}.md`

- [ ] **Step 1: Recorrido real que falla** en `organizations.spec.mjs`: una administradora invita a un compañero sin cuenta, que la crea, configura su segundo factor y abre el panel como lector; invita a otra persona a una aplicación sólo con invitación, con un rol; esa persona acepta y entra; la administradora ve su entrada en «Actividad», la quita, y la persona sigue dentro de otra aplicación pero no puede volver a ésta.
- [ ] **Step 2: Recorrido con el SDK de .NET que falla:** el rol de la invitación llega a `User.IsInRole(...)`, y al quitar a la persona la aplicación de ejemplo cierra su sesión.
- [ ] **Step 3: Implementar** lo que falte y dar nombre y enlace en el System Log a las entidades y eventos nuevos.
- [ ] **Step 4: Documentar** rutas, errores, ajustes, la página `/invitacion` y la regla «una invitación no da nada hasta que se acepta». En OPS-19: anotar como hecha `AddOrganizationDomains` y aplicar `AddOrganizationInvitations` **antes** de desplegar. En RUNBOOKS, volver a la versión con el PR 98: los enlaces de invitación no abren y nadie puede aceptarlas; los accesos, roles y ajustes ya guardados siguen valiendo; las invitaciones vuelven a servir con la versión nueva si no caducaron.
- [ ] **Step 5: Comprobar todo**

```bash
dotnet test
cd src/AuthCenter.Admin && npm run lint && npm run typecheck && npm run test:coverage && npm run build && npm run budget && npm run test:e2e -- --trace off
cd tests/AuthCenter.HostedUi.Tests && npm test && npm run test:e2e -- --trace off && npm run test:sdk -- --trace off
dotnet ef migrations has-pending-model-changes --project src/AuthCenter.Infrastructure --startup-project src/AuthCenter.Api
```

  → PASS, sin pruebas de aplicaciones internas modificadas.
- [ ] **Step 6: Commit** `Cover the way of an invited person and document access`

---

## Para la entrega 5

Lo anotado en los planes de las entregas [2](2026-12-28-organization-self-service-connection.md) y [3](2026-12-28-organization-self-service-production.md), y cerrar `GET /api/admin-metadata` a las cuentas de las empresas (OPS-19). Los correos de confirmación, enlace de acceso y cambio de contraseña salen en inglés: quien entra a la aplicación de una empresa los recibe.
