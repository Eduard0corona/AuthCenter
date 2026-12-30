# Autoservicio, entrega 5 («Apertura») Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Dejar el autoservicio listo para encenderse: el sitio público lleva a las empresas al panel y les explica cómo empezar, quien opera AuthCenter sabe suspender a una, y se cierran los riesgos que las entregas 2 a 4 dejaron anotados.

**Architecture:** Casi todo son cambios pequeños sobre lo que ya existe. El sitio público sigue siendo HTML estático; el servidor elige al arrancar qué bloques se ven según `Organizations:Enabled`. Una sola regla decide si AuthCenter responde por el destino al que envía el navegador, y la usan la salida y los errores de `/oauth/authorize`. Encender el ajuste en producción no es parte del código: lo hace el dueño con OPS-19.

**Tech Stack:** .NET 10, EF Core (SQL Server), xUnit; HTML, CSS y JavaScript sin dependencias; React 19 y TypeScript en el panel; Playwright. Ningún paquete nuevo.

**Spec:** `docs/superpowers/specs/2026-12-27-organization-self-service-design.md`

## Global Constraints

- «Un ajuste enciende el autoservicio y viene **apagado**. Apagado, no se crean empresas; las existentes siguen funcionando.» Este plan no cambia ese valor en ningún entorno desplegado.
- «Las pruebas actuales de aplicaciones internas pasan sin modificarse.» Excepciones: listas que enumeran todo y el idioma de los correos (Task 6).
- **Sin migración.** `dotnet ef migrations has-pending-model-changes` no encuentra cambios.
- Los nombres de empresa y aplicación, y los destinos, sólo se escriben como texto (`textContent`, `isolated()`), nunca como HTML. Un host se muestra en ASCII (`xn--…`).
- CSP `default-src 'self'`: sin scripts ni estilos en línea.
- Interfaz y correos en español y con palabras corrientes; errores de la API, código, comentarios y commits en inglés.
- El sitio público sólo promete lo que una empresa puede hacer sola. Fuera del autoservicio: APIs propias, clientes de máquina, SAML, SCIM, proveedor de acceso propio, grupos, políticas y revisiones de acceso.
- Panel: entrada ≤ 110 KB y total ≤ 155 KB. No se sube el presupuesto.

## Decisiones abiertas, para el dueño

El plan está escrito con la opción recomendada. Cambiar una sólo afecta a la tarea indicada.

| | Pregunta | Recomendado | Alternativa |
|---|---|---|---|
| A | ¿Dónde se publican los términos y las condiciones de tratamiento de datos? (Task 9) | En `authcenter.info/terminos` y `/tratamiento-de-datos`, junto al resto del sitio | En otra web tuya con `https`: la Task 9 desaparece |
| B | ¿En qué idioma salen los correos de cuenta? Hoy, en inglés, aunque todas las pantallas están en español. (Task 6) | En español para todos, también en las aplicaciones internas | Sólo para quien llega desde el panel o la aplicación de una empresa |
| C | Alguien entra con contraseña en el panel o en la aplicación de una empresa, y con esa sesión abre una aplicación interna que no admite contraseñas. (Task 5) | Se le pide entrar otra vez, con un método que esa aplicación admita | Dejarlo como está: ya ocurre hoy entre aplicaciones internas |

**Lo que sólo puede aportar el dueño:** el texto de los dos documentos con su revisión legal, y el correo que recibirá los avisos. Sin eso el autoservicio no se puede encender (AuthCenter no arranca). No impide construir ni desplegar las Tasks 1 a 8.

## Decisiones de este plan

1. **La página que nombra el destino sale también con un ID token válido** si el navegador no tiene sesión. El plan de la entrega 2 la pedía sólo sin él, pero el dueño de una aplicación tiene ID tokens suyos y puede ponerlos en un enlace para otra persona.
2. **Sólo sale cuando AuthCenter no responde por el destino:** aplicación en pruebas, o dirección fuera de los dominios comprobados. `localhost` y las direcciones de la propia máquina no la muestran. Las aplicaciones internas, nunca.
3. **Los errores de `prompt=none` también la muestran en una navegación completa,** porque sirven igual para el engaño. Dentro de un `iframe` no: ahí la respuesta sigue siendo inmediata.
4. **Máximo de 50 aplicaciones por empresa contando las apagadas,** configurable. El de 10 encendidas sigue igual.
5. **Un aviso al primer fallo de un dominio,** uno por racha, sólo a quien administra la empresa. Así tienen dos semanas para arreglarlo.
6. **Un nombre no puede mezclar alfabetos en una palabra** ni leerse como «AuthCenter» con letras parecidas. Dos empresas sí pueden llamarse igual: a quien entra se le muestra el dominio comprobado.
7. **El sitio no anuncia lo que está apagado.** Con el autoservicio apagado, la portada y Desarrolladores se quedan como hoy.
8. **Los correos de solicitudes y revisiones de acceso siguen en inglés:** ninguna empresa los recibe.

## Review Focus

1. Un enlace de `authcenter.info` que acaba en la web de un desconocido, por la salida o por un error de `/oauth/authorize`: la persona ve antes a dónde va (Task 4).
2. Alguien abre el sitio con el autoservicio apagado, o entra por `/index.html`: no encuentra un «Crear cuenta de empresa» que no funciona (Task 7).
3. Un nombre legítimo con acentos, «ñ» o todo en griego o cirílico: se acepta (Task 3).
4. El dominio falla, se recupera y vuelve a fallar: hay un aviso por racha, y ninguno si la empresa está suspendida (Task 6).
5. Quien tiene que entrar otra vez por la Task 5 no queda en un bucle ni puede evitarlo sumando sólo el segundo factor (Task 5).

## De qué depende

- **PR [#100](https://github.com/Eduard0corona/AuthCenter/pull/100) (entrega 4): fusionado** el 2026-12-30 a las 19:00 UTC, commit `a09eeff`. Este plan parte de ahí. Antes de empezar, comprobar que su run de `CI/CD` en `main` terminó en verde y que `https://authcenter.info/invitacion` dice «Enlace incompleto».
- El [PR 87](https://github.com/Eduard0corona/AuthCenter/pull/87) y el [PR 86](https://github.com/Eduard0corona/AuthCenter/pull/86) siguen en borrador. No hacen falta y no chocan con la base, porque aquí no hay migración.
- Las pruebas `[RelationalFact]` y las del login hospedado necesitan SQL Server y `AUTHCENTER_RELATIONAL_TEST_CONNECTION`, como en `.github/workflows/ci.yml`.

## Cómo se enciende

`Organizations:Enabled` vale `false` en `appsettings.json`; en producción manda la variable `Organizations__Enabled` del App Service, que no está en el repositorio. **Comprobado desde fuera el 2026-12-30: está apagado.** `GET /ui-api/session/login-options?applicationCode=AUTHCENTER_ORGANIZATIONS` responde `allowSelfRegistration: false`, y para el panel, que se crea con registro abierto, eso significa ajuste apagado.

Con `true`, `OrganizationSettingsValidator` exige además `Organizations__TermsVersion`, `Organizations__TermsUrl`, `Organizations__DataProcessingUrl` (ambas `https`) y `Organizations__AdministratorEmail`; si falta una, AuthCenter no arranca. No hay encendido por empresa, pero el panel respeta los dominios de correo admitidos de su propia aplicación: sirve para ensayar en producción con gente propia antes de abrir (Task 8).

## Archivos

| Archivo | Responsabilidad |
|---|---|
| `src/AuthCenter.Domain/Common/LookAlikeLetters.cs` | Cómo se lee un texto con letras parecidas |
| `src/AuthCenter.Infrastructure/Services/Organizations/UncheckedDestinations.cs` | Si AuthCenter responde por la dirección a la que envía |
| `src/AuthCenter.Api/wwwroot/{continuar.html,assets/continue.js}` | La página que nombra el destino de un error |
| `src/AuthCenter.Api/Extensions/SitePages.cs` | Qué bloques del sitio se ven, según el ajuste |
| `src/AuthCenter.Api/wwwroot/guia-empresas.html` | La guía pública para empresas |

---

### Task 1: Demostrar que un enlace de confirmación usado ya no sirve

La prueba actual recarga la página, pero `account.js` ya quitó el token de la dirección: «Enlace incompleto» sale siempre, también con un enlace sin usar. Sólo cambia la prueba.

**Files:**
- Modify: `tests/AuthCenter.HostedUi.Tests/e2e/confirmation.spec.mjs` (prueba «too many attempts are said to be so…»)

**Interfaces**
- Consumes: `linkIn`, `waitForMail`, `newPassword`, `canSignIn`, `other`, `statusOf`.
- Produces: `openConfirmation(page, person)` devuelve el enlace que abrió (`Promise<string>`).

- [ ] **Step 1: Sustituir** las tres últimas líneas de la prueba (el comentario, `page.reload()` y su aserción) por la apertura del mismo enlace, guardado en `const link = await openConfirmation(page, person)`:

```js
  // Once used, the very same link does not serve to choose a password either.
  await page.goto(link);
  await expect(page.getByRole("heading", { level: 1 })).toHaveText("Confirma tu correo");
  await other(page).click();
  const chosen = newPassword();
  await page.locator("#new-password").fill(chosen);
  await page.locator("#confirm-password").fill(chosen);
  await page.getByRole("button", { name: "Guardar y confirmar correo" }).click();
  await expect(statusOf(page)).toHaveText("El enlace no es válido, expiró o ya se usó. Pide uno nuevo.");
  expect(await canSignIn(request, { ...person, password: chosen })).toBe(false);
  expect(await canSignIn(request, person)).toBe(true);
```

- [ ] **Step 2: Ver que la prueba muerde:** quitar por un momento la condición de `NewPassword` en `AddressProofs.ConfirmAsync` (que un correo ya confirmado responda siempre `Success`), ejecutar y ver que falla; deshacerlo.
- [ ] **Step 3: Ejecutar** `npm run test:e2e -- confirmation.spec.mjs --trace off` en `tests/AuthCenter.HostedUi.Tests` → PASS
- [ ] **Step 4: Commit** `Check that a used confirmation link does not serve again`

---

### Task 2: Cerrar los metadatos de la consola y los rangos de red que faltan

**Files:**
- Modify: `src/AuthCenter.Api/Controllers/AdminApiMetadataController.cs`, `src/AuthCenter.Domain/Common/WebAddresses.cs`, `README.md` (`GET /api/admin-metadata`)
- Test: `tests/AuthCenter.IntegrationTests/{AdminBackendCompletionTests,OutboundUrlSafetyTests}.cs`

**Interfaces**
- Consumes: `DomainConstants.Claims.Applications`, `DomainConstants.SystemCodes.AuthCenter`, igual que `PermissionAuthorizationHandler`.
- Produces: `GET /api/admin-metadata` responde 403 `FORBIDDEN` a una sesión que no sea de la aplicación `AUTHCENTER`.

- [ ] **Step 1: Pruebas que fallan:**
  - `AdminMetadata_IsOnlyForTheConsole`: sin sesión, 401; con una sesión del panel de empresas y con la de otra aplicación, 403; con la de la consola, 200.
  - En `OutboundUrlSafetyTests`, no son públicas `::ffff:0:192.0.2.1`, `100::1`, `2001:20::1`, `2001:2f:ffff::1` y `5f00::1`; siguen siéndolo `2001:30::1`, `2001:4860:4860::8888` y `2606:4700::1111`.
- [ ] **Step 2: Implementar** en `IsPublic` los rangos `::ffff:0:0:0/96`, `100::/64`, `2001:20::/28` y `5f00::/16`.
- [ ] **Step 3: Ejecutar** `dotnet test --filter "FullyQualifiedName~AdminBackendCompletion|FullyQualifiedName~AdminConsoleContract|FullyQualifiedName~OutboundUrlSafety"` → PASS
- [ ] **Step 4: Commit** `Keep the console metadata and reserved networks out of reach`

---

### Task 3: Nombres que imitan y máximo total de aplicaciones

**Files:**
- Create: `src/AuthCenter.Domain/Common/LookAlikeLetters.cs`
- Modify: `OrganizationNameRules.cs`, `OrganizationSettings.cs` y su validador, `OrganizationApplicationService.cs`, `OrganizationApplicationDtos.cs`, `OrganizationResponses.cs`, `AdminApiMetadataController.cs`, `appsettings.json`, `README.md`; en el panel, `applications/{applications.ts,ApplicationList.tsx,NewApplicationPage.tsx}`, `api/types.ts`
- Test: `tests/AuthCenter.UnitTests/Validators/{OrganizationNameRulesTests,OrganizationSettingsValidatorTests}.cs`, `tests/AuthCenter.IntegrationTests/OrganizationApplicationTests.cs`, `applications/applications.test.ts`

**Interfaces**
- Produces:

```csharp
public static class LookAlikeLetters
{
    /// Whether a word has letters of Latin and also of Greek, Cyrillic, Armenian or Cherokee.
    public static bool MixesAlphabets(string text);
    /// The text in lower-case Latin as it is read: without accents, and with the look-alikes of the letters of "authcenter" (3, 4 and 7 included) as those letters.
    public static string AsRead(string text);
}
// OrganizationSettings.MaxApplicationsIncludingInactive = 50 (1..1000, nunca menor que MaxApplications)
// OrganizationApplicationListDto.MaxApplicationsIncludingInactive (int)
// Error: APPLICATION_TOTAL_LIMIT_REACHED (409)
```

- `OrganizationNameRules.IsAllowed` rechaza si `MixesAlphabets(text)` o si las letras y cifras de `AsRead(text)` contienen `authcenter`. Vale para empresas y aplicaciones, que ya comparten la regla.
- El total se comprueba sólo al **crear**, dentro de `OrganizationChanges.RunAsync`; reactivar no suma. `CanCreate` tiene en cuenta los dos límites.
- Panel, al llegar al total: «La empresa ya creó {n} aplicaciones, contando las desactivadas, y no puede crear más. Reactiva una que ya no uses y cambia sus datos.»

- [ ] **Step 1: Pruebas que fallan:**
  - Se rechazan `АuthCenter` (А cirílica), `AuthCеnter` (е cirílica), `AuthCénter`, `Auth-Cent3r`, `4uthcenter` y `Tiеnda` (е cirílica). Se aceptan `Peña y Núñez`, `Café 47`, `Яндекс Маркет`, `Ελλάδα` y `Acme Москва` (cada palabra, en un alfabeto).
  - `MaxApplicationsIncludingInactive`: 0 y 1001 fallan, y también uno menor que `MaxApplications`.
  - `Create_CountsThoseThatAreOff`: con el máximo en 3 y tres aplicaciones, dos apagadas, crear da `APPLICATION_TOTAL_LIMIT_REACHED` y reactivar una funciona. `[RelationalFact]`: dos altas a la vez con un solo hueco dejan una.
- [ ] **Step 2: Implementar.**
- [ ] **Step 3: Ejecutar** `dotnet test --filter "FullyQualifiedName~OrganizationName|FullyQualifiedName~OrganizationSettings|FullyQualifiedName~OrganizationApplicationTests"` y, en `src/AuthCenter.Admin`, `npm run test:coverage && npm run typecheck` → PASS
- [ ] **Step 4: Commit** `Refuse look-alike names and limit how many applications exist`

---

### Task 4: Decir a dónde se va

**Files:**
- Create: `UncheckedDestinations.cs`, `wwwroot/continuar.html`, `wwwroot/assets/continue.js`, `tests/AuthCenter.IntegrationTests/UncheckedDestinationTests.cs`
- Modify: `EndSessionService.cs`, `Models/EndSession.cs`, `OAuthAuthorizationService.cs`, `IOAuthAuthorizationService.cs`, `Models/AuthorizationResponse.cs`, `OAuthController.cs`, `Program.cs` (ruta y CSP), `wwwroot/logout.html`, `wwwroot/assets/logout.js`
- Test: además, `tests/AuthCenter.HostedUi.Tests/e2e/{external-applications,accessibility}.spec.mjs`

**Interfaces**

```csharp
public static class UncheckedDestinations
{
    /// The host, in ASCII, when AuthCenter does not answer for it; null for an internal application, for this
    /// same computer, and for a verified domain of an application in production.
    public static string? HostOf(ApplicationSystem application, string address, IReadOnlyCollection<string> verifiedDomains);
}
// EndSessionContext.UncheckedHost (string?)
// AuthorizationEndpointResult.UncheckedHost (string?), con ApplicationName (string?)
Task<string> StorePendingResponseAsync(AuthorizationResponse response, string? browserBinding, string? applicationName, TimeSpan lifetime, CancellationToken ct = default);
Task<PendingDestination?> GetPendingDestinationAsync(string responseId, string? browserBinding, CancellationToken ct = default); // sin gastarla
public sealed record PendingDestination(string ApplicationName, string Host);
```

- **Salida:** en `BeginAsync`, sin sesión en el navegador y con `UncheckedHost`, se guarda la petición y se va a `/logout?logout_id=…`, en vez de redirigir. Lo que hoy termina con el ID token (`EndNamedSessionAsync`) se sigue terminando antes.
- **Errores de `/oauth/authorize`:** el controlador va a `/continuar?id=…` si la respuesta es un error, hay `UncheckedHost`, `AcceptsHtml()` y `Sec-Fetch-Dest` no es `iframe` ni `frame`. La espera dura 10 minutos. `GET /oauth/authorize/pending/{responseId}` da `{ applicationName, host }` al navegador que la empezó y 404 a los demás; «Continuar» abre `/oauth/authorize/response/{responseId}`, que ya existe y la gasta.
- Una respuesta con `code` no cambia: esa persona ya aceptó entrar.
- Textos. `/continuar`, título «Vas a salir de AuthCenter»: «No pudimos completar la entrada en {aplicación}. Si continúas, irás a **{host}**. AuthCenter no ha comprobado de quién es ese sitio: no escribas ahí tu contraseña de AuthCenter.» Botones «Continuar a {host}» e «Ir a tu cuenta». Caducada o de otro navegador: «Este paso ya no está disponible. Vuelve a la aplicación e inténtalo otra vez.» En `/logout`, debajo de la pregunta: «Después irás a {host}. AuthCenter no ha comprobado de quién es ese sitio.»

- [ ] **Step 1: Pruebas que fallan** en `UncheckedDestinationTests`:
  - `HostOf`: interna → null; en pruebas → host; en pruebas con `http://localhost:5173` → null; en producción con el dominio comprobado → null, y perdido → host; `https://ñandú.example` → `xn--and-6ma2c.example`.
  - `SignOut_WithoutSession_NamesWhereItGoes`, con y sin ID token válido; interna y producción redirigen como hoy.
  - `AuthorizeError_NamesWhereItGoes`: scope no admitido y `prompt=none` sin sesión, en una navegación → `/continuar`; con `Sec-Fetch-Dest: iframe` o sin `Accept: text/html` → la redirección de hoy; interna → la de hoy.
  - `PendingDestination_IsOfOneBrowser`, y leerla dos veces no la gasta.
- [ ] **Step 2: Pruebas de navegador que fallan:** salir sin sesión de una aplicación en pruebas y volver a ella; un enlace con un error muestra el host, y «Continuar» entrega a la aplicación `error` y `state`, también con `form_post`; recargar la página no la rompe. Axe, 320 px y teclado en `/continuar`.
- [ ] **Step 3: Implementar.**
- [ ] **Step 4: Ejecutar** `dotnet test --filter "FullyQualifiedName~UncheckedDestination|FullyQualifiedName~Logout|FullyQualifiedName~OAuth"`, `npm run test:e2e -- external-applications accessibility --trace off` y `npm run test:sdk -- --trace off` → PASS, sin cambiar pruebas de aplicaciones internas
- [ ] **Step 5: Commit** `Say where the browser goes when AuthCenter does not answer for it`

---

### Task 5: Una sesión con contraseña de fuera no abre lo que no admite contraseñas

Depende de la decisión C.

**Files:**
- Modify: `ISsoAccessGate.cs`, `SsoAccessGate.cs`, `OAuthAuthorizationService.cs`, `Saml/SamlIdentityProviderService.cs`, `docs/authentication-flow.md`
- Test: `tests/AuthCenter.IntegrationTests/OutsidePasswordSessionTests.cs`, `tests/AuthCenter.HostedUi.Tests/e2e/login.spec.mjs`

**Interfaces**
- Produces: `SsoSessionInfo` gana `string ApplicationCode` (el de la fila de la sesión, que es el de la última autenticación: no hace falta columna nueva); `SsoAccessOutcome.SignInAgain`.
- Regla en `EvaluateAsync`, después del acceso y antes de la política: si la aplicación es interna y tiene `AllowPasswordLogin = false`, los métodos de la sesión incluyen `DomainConstants.AuthenticationMethods.Password`, y `ApplicationCode` es del panel o de una aplicación con empresa, el resultado es `SignInAgain`.
- Quien lo recibe: OAuth, al empezar, trata la sesión como si no sirviera (login, o `login_required` con `prompt=none`); al completar y al pedir el segundo factor, `LOGIN_REQUIRED`. SAML hace lo mismo en sus tres llamadas.

- [ ] **Step 1: Pruebas que fallan:** contraseña en el panel y en una aplicación de empresa → la interna sin contraseñas pide entrar, por OAuth y por SAML; con el segundo factor sumado, también; entrando entonces con passkey, enlace o proveedor, pasa y no vuelve a pedirlo. Sin cambios: passkey en el panel; contraseña en otra aplicación interna; una interna que admite contraseñas. Quien no tiene acceso sigue recibiendo la negativa de hoy.
- [ ] **Step 2: Prueba de navegador que falla:** el recorrido completo, sin bucle, hasta abrir la aplicación interna.
- [ ] **Step 3: Implementar.** Ninguna otra rama puede tratar `SignInAgain` como `Allowed` ni como `StepUp`.
- [ ] **Step 4: Ejecutar** `dotnet test --filter "FullyQualifiedName~OutsidePasswordSession|FullyQualifiedName~Saml|FullyQualifiedName~OAuth"` y `npm run test:e2e -- login saml --trace off` → PASS
- [ ] **Step 5: Commit** `Ask again when a password from outside does not serve an application`

---

### Task 6: Correos en español y aviso al primer fallo de un dominio

El idioma depende de la decisión B.

**Files:**
- Modify: `SmtpEmailService.cs`, `IEmailService.cs`, los `SendSecurityNoticeAsync` de `AccountManagementService.cs`, `TotpService.cs`, `AuthService.cs` y `FederationService.cs`, `OrganizationDomainReview.cs`
- Test: `tests/AuthCenter.IntegrationTests/{NotificationEmailTests,OrganizationDomainReviewTests}.cs`

**Interfaces**
- `purpose` no cambia: las pruebas y los avisos de operación lo usan. Los mensajes que ya estén en la cola se envían igual.
- Asuntos, todos con « - AuthCenter» al final: «Cambia tu contraseña», «Confirma tu correo», «Confirma tu correo nuevo», «Tu enlace para entrar», «Tu código para entrar», «Te invitaron a {aplicación}».
- **Cada correo dice cuánto dura lo suyo.** Hoy el del enlace para entrar dice 24 horas y dura `Jwt:MagicLinkTokenMinutes` (15 minutos).
- Los avisos de seguridad terminan con: «Si no fuiste tú, entra en tu cuenta, revisa tus sesiones y tus métodos de acceso, y cambia tu contraseña.»
- Dominio, cuando `FailedChecks` pasa de 0 a 1, a los administradores activos: asunto «No encontramos el registro de {dominio}»; texto «AuthCenter comprueba cada semana que {dominio} es de {empresa}, y esta vez no encontró el registro. No ha cambiado nada: tus aplicaciones siguen igual. Si sigue sin aparecer, el {fecha de `LosesOn`} dejará de contar como comprobado y no podrás añadir direcciones suyas.»; si el DNS no contesta, «…y el DNS del dominio lleva un mes sin contestar.»; botón «Abrir Dominios».

- [ ] **Step 1: Pruebas que fallan:** cada correo de cuenta y cada aviso de seguridad llega en español, con su duración real y con el nombre escapado (recorre todos los métodos de `IEmailService`, y uno nuevo sin caso la hace fallar). `FirstMiss_TellsTheAdministratorsOnce`: uno al primer fallo, ninguno al segundo, el de pérdida al tercero; otra racha avisa otra vez; ni a lectores ni al administrador de AuthCenter; ninguno con la empresa suspendida; si el correo falla, la revisión queda guardada.
- [ ] **Step 2: Implementar.** El aviso sigue el camino de `Loss`: se guarda la revisión y después se encola.
- [ ] **Step 3: Ejecutar** `dotnet test --filter "FullyQualifiedName~Email|FullyQualifiedName~OrganizationDomainReview"` y `npm run test:e2e -- confirmation login signup portal --trace off` → PASS
- [ ] **Step 4: Commit** `Write the emails of the account in Spanish and warn about a domain in time`

---

### Task 7: Sitio público y guía para empresas

**Files:**
- Create: `src/AuthCenter.Api/Extensions/SitePages.cs`, `wwwroot/guia-empresas.html`
- Modify: `wwwroot/{index,desarrolladores}.html`, `wwwroot/assets/site.css`, `HostedPages.cs`, `Program.cs`, `docs/integration-quickstarts.md`, `.github/workflows/ci.yml` (comprobación del despliegue: `guia-empresas` e `invitacion`); en el panel, `OverviewPage.tsx` (enlace «Guía para empresas»)
- Test: `tests/AuthCenter.IntegrationTests/PublicSiteTests.cs`, `tests/AuthCenter.HostedUi.Tests/e2e/site.spec.mjs`

**Interfaces**

```csharp
public static class SitePages
{
    /// Leaves the blocks between <!-- self-service --> and <!-- /self-service --> or, when it is off, those between
    /// <!-- by-request --> and <!-- /by-request -->. Fails on a block that is not closed.
    public static string Render(string html, bool selfService);
}
```

- Las páginas se preparan una vez al arrancar. `/index.html` y `/desarrolladores.html`, que hoy sirve el middleware de archivos, redirigen a `/` y `/desarrolladores` para que nadie vea los dos bloques.
- **Portada, encendido:** «Crear cuenta de empresa» (a `/empresas/`) es el botón principal y «Hablemos» pasa al pie; «Empresas» en la navegación. «Cómo se empieza»: «Crea tu empresa», «Conecta tu aplicación», «Demuestra tu dominio y ábrela a todos». Proveedor de identidad propio, y accesos que se piden y revisan, llevan «Escríbenos para activarlo».
- **Desarrolladores, encendido:** «Da de alta tu aplicación en el [panel de empresas](/empresas/): te propone estas direcciones y te da el identificador.» «Si tienes una API» dice que por ahora se pide por correo. Los `id` del código no cambian: los leen `site.spec.mjs` y `organization-applications.spec.ts`.
- **`/guia-empresas`:** crear la empresa y el segundo factor; conectar una aplicación; probarla (25 personas, aviso, `localhost`); invitar y dar roles; comprobar el dominio, con un ejemplo de registro TXT; pasar a producción; qué ve la empresa de una persona y qué no; límites; qué no ofrece todavía; a quién escribir. Con el autoservicio apagado responde 404.

- [ ] **Step 1: Pruebas que fallan:** `Render` con cada valor y con un bloque sin cerrar; con el ajuste apagado, `/` y `/desarrolladores` conservan el texto de hoy, no contienen `/empresas/` ni marcas, y `/guia-empresas` da 404; encendido, al revés; los `.html` redirigen con cada valor; `HEAD` y CSP de la página nueva.
- [ ] **Step 2: Prueba de navegador que falla** (la suite corre encendida): portada → «Crear cuenta de empresa» → alta en el panel; la guía entra en `pages` (axe, cuatro anchos) y se lee sin JavaScript; cada enlace interno del sitio responde 200.
- [ ] **Step 3: Implementar**, con los estilos de `site.css`. Contrastar cada frase de la guía con el panel real.
- [ ] **Step 4: Mirar las páginas** a 320, 390, 768 y 1440 px, con el ajuste encendido y apagado.
- [ ] **Step 5: Ejecutar** `dotnet test --filter "FullyQualifiedName~PublicSite"`, `npm run test:e2e -- site --trace off` y, en `src/AuthCenter.Admin`, `npm run build && npm run budget` → PASS
- [ ] **Step 6: Commit** `Open the public site to organizations`

---

### Task 8: Suspender a una empresa, encender y comprobar todo

**Files:**
- Modify: `docs/operations/{RUNBOOKS,CONSOLE-RUNBOOKS,OWNER-ACTIONS}.md`, `README.md`, `OKTA-LEVEL-ROADMAP.md`, `docs/architecture.md`

- [ ] **Step 1: Runbook «Suspender a una empresa»** en `RUNBOOKS.md`, enlazado desde `CONSOLE-RUNBOOKS.md` §12:
  - Cuándo: suplantación, engaño a personas, abuso de invitaciones o una orden legal. Cuándo no: un solo administrador comprometido (§2) o un dominio que falla.
  - Antes: guardar la ficha, la actividad y los eventos del System Log; anotar aplicaciones, dominios y equipo.
  - Hacerlo: **Empresas** → la empresa → **Suspender** (`ORGANIZATIONS_WRITE`, motivo y contraseña). El equipo **lee el motivo** en su panel: sin datos de quien avisó.
  - Qué pasa: aplicaciones apagadas y sesiones cerradas; un token ya emitido vale hasta 15 minutos (`Jwt:AccessTokenMinutes`); sus administradores no pueden crear otra empresa. AuthCenter no manda ningún correo: se avisa a mano.
  - Lo que no hace: otra empresa de la misma gente sigue activa y **conserva el dominio que comprobó antes de la suspensión**. Consulta SQL que las encuentra por miembros y por dominios en común, para suspenderlas aparte.
  - Comprobar que quedó suspendida, y volver con **Reactivar** (enlace a «Una empresa suspendida o cerrada vuelve»).
- [ ] **Step 2: OPS-19:** anotar como hechos la migración `AddOrganizationInvitations` y el despliegue del PR 100, tras confirmarlos con el dueño; quitar el aviso de no encenderlo antes de la entrega 5 y el de `admin-metadata`; añadir `Organizations__MaxApplicationsIncludingInactive`. Orden de encendido:
  1. Publicar los dos documentos.
  2. En la consola, limitar los dominios de correo de «AuthCenter para empresas» al propio.
  3. Poner las cinco variables y reiniciar. El sitio ya anuncia el autoservicio, así que los pasos 4 a 6 van seguidos.
  4. Ensayar con una empresa propia: alta, «Comprobar» un dominio (el DNS), aplicación, invitación, producción y correo al administrador.
  5. Ensayar el runbook con esa empresa: suspender, ver que su aplicación no entra, reactivar y cerrarla.
  6. Quitar el límite de dominios.
  7. Para volver atrás, `Organizations__Enabled=false`: nadie nuevo entra y las empresas que haya siguen funcionando.
- [ ] **Step 3: README, arquitectura y roadmap:** ajustes, errores, `/continuar`, `/guia-empresas` y el estado del autoservicio. En «Volver a una versión anterior»: esta entrega no cambia la base, así que volver a la del PR 100 no pide apagar nada; reaparecen los riesgos de las Tasks 2 a 5.
- [ ] **Step 4: Comprobar todo**

```bash
dotnet test
cd src/AuthCenter.Admin && npm run lint && npm run typecheck && npm run test:coverage && npm run build && npm run budget && npm run test:e2e -- --trace off
cd tests/AuthCenter.HostedUi.Tests && npm test && npm run test:e2e -- --trace off && npm run test:sdk -- --trace off
dotnet ef migrations has-pending-model-changes --project src/AuthCenter.Infrastructure --startup-project src/AuthCenter.Api
```

  → PASS, sin cambios de modelo y sin pruebas de aplicaciones internas modificadas, salvo las excepciones de las restricciones.
- [ ] **Step 5: Commit** `Document how to open self-service and how to suspend an organization`

---

### Task 9: Términos y tratamiento de datos

Depende de la decisión A y **espera el texto revisado del dueño**. Va en su propio pull request, para no retener el resto. No se publica ningún borrador ni texto de relleno.

**Files:**
- Create: `wwwroot/{terminos,tratamiento-de-datos}.html`
- Modify: `HostedPages.cs`, `Program.cs`, pies de página del sitio, `ci.yml`, `PublicSiteTests.cs`, `site.spec.mjs`

- [ ] **Step 1: Pruebas que fallan:** las dos páginas son públicas con cualquier valor del ajuste, muestran la versión y la fecha, y cumplen lo mismo que el resto del sitio.
- [ ] **Step 2: Implementar** con el texto recibido, sin reescribirlo.
- [ ] **Step 3: Ejecutar** `dotnet test --filter "FullyQualifiedName~PublicSite"` y `npm run test:e2e -- site --trace off` → PASS
- [ ] **Step 4: Commit** `Publish the terms and the data processing conditions`

---

## Queda fuera

Lo que el diseño deja fuera, y además: pedir a las empresas que acepten otra vez cuando cambien los términos (hoy se guarda qué versión aceptó cada una), avisar por correo de una suspensión, y los correos de solicitudes y revisiones de acceso en español.
