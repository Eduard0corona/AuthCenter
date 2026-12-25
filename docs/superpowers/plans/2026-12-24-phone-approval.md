# Phone Approval Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let a user finish the second step of the hosted sign-in by tapping a web push notification, typing the number on screen and confirming with fingerprint or face.

**Architecture:** A linked phone is a row in `UserApprovalDevices`, identified by a hashed token in an HttpOnly cookie. Requests live in the existing `ITransientStateStore`. The phone page `/device` approves with a user-verified passkey, and the waiting login page redeems the approval through the existing `AuthService.VerifyMfaAsync`.

**Tech Stack:** .NET 10, EF Core/SQL Server, ASP.NET Identity passkeys, `Lib.Net.Http.WebPush` 3.3.1, plain ES modules, service worker, xUnit, `node --test`, Playwright.

**Spec:** `docs/superpowers/specs/2026-12-24-phone-approval-design.md`

## Global Constraints

- Request lifetime 120 s; number 10–99 from `RandomNumberGenerator`; 5 requests per account per 15 min; 2 wrong numbers cancel; a denial pauses 15 min.
- Pairing code: 8 characters of `ABCDEFGHJKMNPQRSTUVWXYZ23456789`, 10 minutes, single use, stored hashed. At most 5 phones per user, one account per phone.
- The number is never sent to the phone or put in the push payload.
- Approval reaches `AuthenticationAssuranceLevel.Mfa`, never `PhishingResistant`.
- With no VAPID keys configured the feature is invisible and existing behavior is unchanged.
- UI copy in Spanish; code, comments, API messages, audit names and commits in English.
- Every audited action must be in `EventTypes`. CSP stays `'self'`: no inline scripts or styles.
- Follow the existing `OperationResult` / `ApiResponse` patterns.

## Review Focus

1. The push never arrives: opening `/device` shows the pending request (Task 4, Task 8).
2. A second sign-in starts while the first waits: the first reports `expired`, its id cannot be approved (Task 4).
3. The user types a code while the request is pending: approving afterwards answers `PHONE_REQUEST_EXPIRED` (Task 4).
4. The phone's subscription died (404/410) or permission was revoked: the row stays, the page offers to turn notifications on again (Task 2, Task 5).
5. iPhone in Safari, not installed: installation steps instead of a button that fails (Task 5).

---

### Task 1: Settings, entity and migration

**Files:**
- Create: `src/AuthCenter.Infrastructure/Settings/PhoneApprovalSettings.cs`, `PhoneApprovalSettingsValidator.cs`
- Create: `src/AuthCenter.Domain/Entities/UserApprovalDevice.cs`, `src/AuthCenter.Infrastructure/Persistence/Configurations/UserApprovalDeviceConfiguration.cs`, migration `AddUserApprovalDevices`
- Modify: `AuthCenterDbContext.cs`, `InfrastructureServiceExtensions.cs` (beside `PasskeySettings`), `Program.cs:75` (`ValidateOnStart`), `appsettings.json`
- Test: `tests/AuthCenter.UnitTests/Settings/PhoneApprovalSettingsValidatorTests.cs`

**Interfaces — Produces:**
- `PhoneApprovalSettings` (section `PhoneApproval`): `string VapidSubject`, `VapidPublicKey`, `VapidPrivateKey` (default `""`), `string[] AllowedPushHosts` (default `[]`), `bool IsConfigured`, `IReadOnlyList<string> PushHosts` (`AllowedPushHosts`, or when empty `fcm.googleapis.com`, `*.push.apple.com`, `updates.push.services.mozilla.com`, `*.notify.windows.com`).
- `UserApprovalDevice`: `Guid Id, Guid UserId, string Name (100), string TokenHash (128, unique), string? PushEndpoint (2048), string? PushP256dh (128), string? PushAuth (64), DateTime CreatedAt, DateTime? LastUsedAt, ApplicationUser User`. Index on `UserId`, cascade delete. `DbSet<UserApprovalDevice> UserApprovalDevices`.

- [ ] **Step 1: Failing tests.** All three values empty is valid with `IsConfigured == false`. Only one key set fails. A public key that does not decode (base64url) to 65 bytes or a private key not of 32 bytes fails. A subject that is neither `mailto:` nor `https:` fails. A generated P-256 pair is valid with `IsConfigured == true`.
- [ ] **Step 2:** `dotnet test tests/AuthCenter.UnitTests --filter PhoneApprovalSettings` → does not compile.
- [ ] **Step 3:** Implement both classes, the entity, its configuration and the registrations. `appsettings.json` ships empty values.
- [ ] **Step 4:** `dotnet tool restore`, then `dotnet ef migrations add AddUserApprovalDevices --project src/AuthCenter.Infrastructure --startup-project src/AuthCenter.Api`. The migration must only create the table and its two indexes.
- [ ] **Step 5:** Rerun the tests → PASS. `dotnet ef migrations has-pending-model-changes …` → no changes.
- [ ] **Step 6:** Commit `Add the linked phones table and its push settings`.

### Task 2: Push delivery

**Files:**
- Create: `src/AuthCenter.Application/Interfaces/IPushNotificationSender.cs`, `src/AuthCenter.Infrastructure/Services/WebPushNotificationSender.cs`
- Modify: `AuthCenter.Infrastructure.csproj` (package), `InfrastructureServiceExtensions.cs` (named client `WebPush`, 5 s timeout, no redirects, `ConnectToPublicAddressAsync`, as `EventHooks`)
- Test: `tests/AuthCenter.IntegrationTests/WebPushNotificationSenderTests.cs`

**Interfaces — Produces:**
```csharp
public enum PushDeliveryResult { Delivered, SubscriptionGone, Failed }
public sealed record PushTarget(string Endpoint, string P256dh, string Auth);
public interface IPushNotificationSender
{
    bool IsAllowedEndpoint(string? endpoint);
    Task<PushDeliveryResult> SendAsync(PushTarget target, string payloadJson, TimeSpan timeToLive, CancellationToken ct = default);
}
```

- [ ] **Step 1: Failing tests** with a stub `HttpMessageHandler`:
  - `IsAllowedEndpoint`: true for `https://fcm.googleapis.com/fcm/send/x` and `https://web.push.apple.com/x`; false for `http://…`, `https://fcm.googleapis.com.evil.test/x`, `https://push.apple.com.evil.test/x`, `https://user@fcm.googleapis.com/x`, `https://fcm.googleapis.com:8443/x`, `null`.
  - 201 → `Delivered`; 404 and 410 → `SubscriptionGone`; 500, timeout and `HttpRequestException` → `Failed`, never an exception.
  - The request carries `TTL: 120`, `Urgency: high`, a `vapid` authorization, and a body without the plaintext payload.
  - A target that is not allowed → `Failed` with no HTTP call.
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement over `PushServiceClient(HttpClient)` with `VapidAuthentication` and `AutoRetryAfter = false`. Log failures with status and host only: the endpoint is a secret address.
- [ ] **Step 4:** Run → PASS. Commit `Deliver web push notifications to known push services only`.

### Task 3: Linking a phone

**Files:**
- Create: `IApprovalDeviceService.cs`, `ApprovalDeviceService.cs`, `src/AuthCenter.Api/Controllers/ApprovalDevicesController.cs` (`api/auth/approval-devices`), `src/AuthCenter.Api/Controllers/PhoneController.cs` (`ui-api/device`), DTOs under `Contracts/Requests/Auth` and `Contracts/Responses/Auth`
- Modify: `IPasskeyService.cs`, `PasskeyService.cs`, `EventTypes.cs`, `RateLimitingExtensions.cs`, DI, `TotpService.cs` (`DisableMfaAsync`, `AdminResetMfaAsync`), `AccountManagementService.cs` and `UserAccessService.cs` (account deletion)
- Test: `tests/AuthCenter.IntegrationTests/PhoneLinkingTests.cs`, `PhoneApprovalTestDoubles.cs`

**Interfaces — Consumes:** Tasks 1 and 2. **Produces:**
```csharp
// IPasskeyService additions; VerifyAssertionAsync requires that user and user verification.
Task<JsonElement?> GetAssertionOptionsAsync(Guid userId, CancellationToken ct = default);   // null: no passkey
Task<bool> VerifyAssertionAsync(Guid userId, string credentialJson, CancellationToken ct = default);

public interface IApprovalDeviceService
{
    Task<bool> IsAvailableAsync(Guid userId, CancellationToken ct = default); // configured, MFA on, one phone or more
    Task<ApprovalDevicesDto> GetAllAsync(Guid userId, CancellationToken ct = default);
    Task<OperationResult<PairingCodeResponse>> CreatePairingCodeAsync(Guid userId, CancellationToken ct = default);
    Task<OperationResult<PasskeyOptionsResponse>> GetPairingOptionsAsync(BeginPhonePairingRequest request, string? deviceToken, CancellationToken ct = default);
    Task<OperationResult<string>> CompletePairingAsync(CompletePhonePairingRequest request, string? deviceToken, string? ipAddress, string? userAgent, CancellationToken ct = default); // new device token
    Task<UserApprovalDevice?> FindAsync(string? deviceToken, CancellationToken ct = default); // active users only
    Task<OperationResult> UpdateSubscriptionAsync(string? deviceToken, PushSubscriptionDto subscription, CancellationToken ct = default);
    Task<OperationResult> RemoveAsync(Guid userId, Guid deviceId, CancellationToken ct = default);
    Task<OperationResult> RemoveCurrentAsync(string? deviceToken, CancellationToken ct = default);
}
```
- `ApprovalDevicesDto { bool Configured; ApprovalDeviceDto[] Devices }`, `ApprovalDeviceDto { Guid Id; string Name; DateTime CreatedAt; DateTime? LastUsedAt; bool NotificationsEnabled }`, `PairingCodeResponse { string Code; int ExpiresIn }`.
- `BeginPhonePairingRequest { string Code; bool UseExistingPasskey }`, `CompletePhonePairingRequest { string Code; bool UseExistingPasskey; string CredentialJson; string Name; PushSubscriptionDto Subscription }`, `PushSubscriptionDto { string Endpoint; string P256dh; string Auth }`.
- Routes: portal `GET /`, `POST /pairing` (proof `factor.enroll`), `DELETE /{id}`; phone `POST pairing/options`, `POST pairing/complete`, `PUT subscription`, `DELETE ""`.
- Cookie `__Host-AuthCenter.Phone`: HttpOnly, Secure, SameSite=Strict, Path=/, 400 days; 32 random bytes, stored with `ITokenService.HashToken`.
- Rate policies `PhonePairing` (5/min per IP) and `PhoneDevice` (30/min per IP).
- Audit: `PHONE_LINKED`, `PHONE_UNLINKED`, `PHONE_LINK_FAILED`, category `mfa`.
- Test doubles: `FakePushSender : IPushNotificationSender` (records payloads, configurable result) and `FakePasskeys`, an `IPasskeyService` decorator that accepts `{"stubUser":"<id>"}`.

- [ ] **Step 1: Failing tests:**
  - `CreatingACode_RequiresReauthentication` → 403 `REAUTHENTICATION_REQUIRED`.
  - `CreatingACode_WithoutMfa_IsRefused` → `MFA_NOT_ENABLED`; without VAPID keys → `PHONE_APPROVAL_NOT_CONFIGURED`.
  - `Linking_StoresTheHashAndSetsTheCookie`: cookie attributes as above, `TokenHash != cookie`, one security email, `PHONE_LINKED`.
  - `ACode_WorksOnce_AndExpires` → `INVALID_PAIRING_CODE` on reuse and after 10 minutes. Lower case and hyphens are accepted.
  - `Linking_WithAnEndpointOutsideTheAllowedHosts_IsRefused` → `INVALID_PUSH_SUBSCRIPTION`, code not consumed.
  - `ASixthPhone_IsRefused` → `PHONE_LIMIT_REACHED`.
  - `APhoneOfAnotherAccount_IsRefused` → `PHONE_ALREADY_LINKED`; the same account replaces its row.
  - `AUser_CannotRemoveAnotherUsersPhone` → `PHONE_NOT_FOUND`.
  - `DisablingMfa_AdminReset_AndDeletingTheAccount_RemoveThePhones`.
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement. Validate everything that does not need the code first, then take the code with `TakeAsync`, then attest (`RegisterAsync`) or verify the assertion.
- [ ] **Step 4:** Run these tests, `EventTypeCatalogTests`, `PasskeyTests`, `AccountManagementTests` → PASS.
- [ ] **Step 5:** Commit `Link a phone to an account with a one-time code and a passkey`.

### Task 4: Asking for and granting an approval

**Files:**
- Create: `IPhoneApprovalService.cs`, `PhoneApprovalService.cs`, `src/AuthCenter.Api/Extensions/MfaStep.cs`, DTOs
- Modify: `PhoneController.cs`, `UiSessionController.cs`, `OAuthController.cs:193`, `SamlIdpController.cs:117`, `VerifyMfaRequest.cs`, `AuthService.cs` (`VerifyMfaAsync`), `MfaStatePurposes.cs`, `AuthenticationContext.cs`, `DomainConstants.cs`, `EventTypes.cs`, `RateLimitingExtensions.cs`
- Test: `tests/AuthCenter.IntegrationTests/PhoneApprovalTests.cs`

**Interfaces — Consumes:** Tasks 2 and 3. **Produces:**
```csharp
public interface IPhoneApprovalService
{
    Task<OperationResult<PhoneApprovalStartedDto>> StartAsync(string mfaPendingToken, string? ipAddress, string? userAgent, CancellationToken ct = default);
    Task<string> GetStatusAsync(string mfaPendingToken, CancellationToken ct = default); // pending|approved|denied|mismatch|expired
    Task<PhoneStateDto> GetPhoneStateAsync(string? deviceToken, CancellationToken ct = default);
    Task<OperationResult<PasskeyOptionsResponse>> GetApprovalOptionsAsync(string? deviceToken, Guid requestId, CancellationToken ct = default);
    Task<OperationResult> ApproveAsync(string? deviceToken, ApproveSignInRequest request, string? ipAddress, string? userAgent, CancellationToken ct = default);
    Task<OperationResult> DenyAsync(string? deviceToken, Guid requestId, string? ipAddress, string? userAgent, CancellationToken ct = default);
    Task<bool> TakeApprovalAsync(Guid userId, string pendingTokenId, CancellationToken ct = default);
}
```
- `PhoneApprovalStartedDto { int Number; int ExpiresIn }`, `ApproveSignInRequest { Guid RequestId; int Number; string InteractionId; string CredentialJson }`, `PhoneStateDto { bool Linked; string? Name; string? Email; bool NotificationsEnabled; string? VapidPublicKey; PendingSignInDto? Request }`, `PendingSignInDto { Guid Id; string ApplicationName; string? UserAgent; string? IpAddress; DateTime CreatedAt; int ExpiresIn }`.
- Routes: `POST /ui-api/session/mfa/approval` and `/mfa/approval/status` with `{ mfaPendingToken }`; phone `GET ""` (also renews the cookie), `POST approval/options`, `approval/approve`, `approval/deny`.
- `VerifyMfaRequest.PhoneApproval` (`bool`). The three `requiresMfa` answers gain `phoneApproval` (`bool`); `MfaStep` builds them in one place.
- `MfaStatePurposes.SignInStep = "mfa"` replaces the private constant in `AuthService`.
- `AuthenticationMethods.MultipleChannel = "mca"` (RFC 8176); `AuthenticationContext.WithPhoneApproval(string? primaryMethod)` → primary, `mca`, `mfa`, level `Mfa`.
- Rate policies `PhoneApprovalStart` (10/min per IP), `PhoneApprovalStatus` (300/min per IP).
- Audit: `MFA_PHONE_APPROVAL_SENT`, `_APPROVED`, `_DENIED`, `_WRONG_NUMBER`, `_THROTTLED`.

State, all through `ITransientStateStore`:

| Purpose | Key | Value |
|---|---|---|
| `phone_request` | request id | JSON: user, pending token id, application name, number, user agent, IP, times |
| `phone_request_signin` | pending token id | request id |
| `phone_request_user` | user id | latest request id |
| `phone_request_result` | request id | `approved` / `denied` / `mismatch` |
| `phone_request_decided` | request id | consumed by the first decision |
| `phone_ceremony` | interaction id | device id and request id |
| `phone_paused` | user id | present for 15 min after a denial |

- [ ] **Step 1: Failing tests:**
  - `Approving_SignsIn`: password, start, approve with the number, status `approved`, `POST /ui-api/session/mfa { phoneApproval: true }` → session with `amr` `pwd mca mfa`. Redeeming again → `TOKEN_ALREADY_USED`.
  - `TheNumber_IsNotSentToThePhone`: absent as a field and value from the push payload; `PendingSignInDto` JSON has no `number`.
  - `RedeemingWithoutAnApproval_IsRefused` → `INVALID_MFA_CODE`.
  - `AnotherSignInOfTheSameUser_CannotRedeemTheApproval`.
  - `APhoneOfAnotherUser_CannotApproveNorDeny` → `PHONE_REQUEST_EXPIRED`.
  - `ApprovingWithoutAUserVerifiedPasskey_IsRefused`; `AnApprovalCeremony_WorksOnceAndForItsRequestOnly`.
  - `TwoWrongNumbers_CancelTheRequest` → `WRONG_NUMBER`, then status `mismatch`; the code still signs in.
  - `ParallelApproveAndDeny_HaveOneWinner`.
  - `Denying_EndsTheSignIn_EmailsAndPauses`: status `denied`, a valid TOTP on that sign-in → `TOKEN_ALREADY_USED`, next start → `PHONE_APPROVAL_PAUSED`.
  - `ASixthRequestIn15Minutes_IsRefused` → `PHONE_APPROVAL_PAUSED`; an approval clears the count.
  - `ANewRequest_ReplacesThePrevious`; `ARequest_ExpiresAfterTwoMinutes`; `ACodeTypedMeanwhile_EndsTheRequest` (Review Focus 2 and 3).
  - `AFailedPush_StillShowsTheRequestOnThePhone`; `AGoneSubscription_IsCleared_AndThePhoneStaysLinked` (Review Focus 1 and 4).
  - `APasskeyOnlyApplication_IsNotSatisfied` → `PASSKEY_REQUIRED`.
  - `WithoutPhones_TheAnswerSaysPhoneApprovalFalse`, for password, OAuth step-up and SAML step-up.
- [ ] **Step 2:** Run → FAIL.
- [ ] **Step 3:** Implement. Order in `ApproveAsync`: phone, latest request, sign-in not consumed, ceremony, passkey, number (`SecondFactorAttempts.ReserveAsync`, 2), decision marker, result. Send to all phones in parallel, then update the database sequentially. `VerifyMfaAsync` calls `TakeApprovalAsync` where the other factors are checked, so attempts, access and policy still apply.
- [ ] **Step 4:** Run these tests plus `AuthFlowTests`, `SingleSignOnTests`, `SamlIdentityProviderTests`, `EventTypeCatalogTests` → PASS.
- [ ] **Step 5:** Commit `Approve a sign-in from a linked phone by matching a number`.

### Task 5: The phone page

**Files:**
- Create in `src/AuthCenter.Api/wwwroot`: `device.html`, `device.webmanifest`, `device-sw.js`, `assets/device.js`, `assets/icon-192.png`, `icon-512.png`, `apple-touch-icon.png`
- Modify: `Program.cs` (route `/device` with `no-store`; CSP for `/device` and `/device.html`), `assets/shared.js` (`describeAgent` moves here from `portal.js`; `toBase64Url`), `assets/portal.js`, `assets/app.css`
- Test: `tests/AuthCenter.HostedUi.Tests/device-sw.test.mjs`, `UserExperienceTests.cs`

**Interfaces — Consumes:** phone routes of Tasks 3 and 4. **Produces:** `/device`, which reads the code from `#code=XXXXXXXX` and removes it from the address bar. Manifest: `start_url` and `scope` `/device`, `display` `standalone`. The worker registers with scope `/device`.

Views, one visible at a time: `install` (iPhone or iPad not in standalone: Share → "Agregar a pantalla de inicio"), `unsupported`, `link` (code, phone name, "Vincular este teléfono"), `idle` ("Este teléfono está vinculado a …", "Activar notificaciones" when off, "Desvincular"), `request`, `done`.

- [ ] **Step 1: Failing tests.** Load the worker in `node:vm` with a fake `self`: a push shows one notification titled "¿Estás iniciando sesión?" with tag `sign-in`, also for an empty or malformed payload; a click focuses an open `/device` window or opens one; a payload URL is ignored. In `UserExperienceTests`, `/device` and `/device.html` have the CSP and `/device.webmanifest` is served as `application/manifest+json`.
- [ ] **Step 2:** `npm test` in `tests/AuthCenter.HostedUi.Tests`, and `dotnet test tests/AuthCenter.IntegrationTests --filter UserExperienceTests` → FAIL.
- [ ] **Step 3:** Implement. Ask for notification permission from the button's click, before any `await`. On `InvalidStateError` while creating the passkey, link with `useExistingPasskey: true`. Reload the state on `visibilitychange` and on the worker's message. When permission is granted but the server has no subscription, subscribe again silently.
- [ ] **Step 4:** Run → PASS. Commit `Add the phone page that links and approves`.

### Task 6: Waiting for the phone in the login

**Files:**
- Modify: `src/AuthCenter.Api/wwwroot/login.html`, `assets/login.js`, `assets/app.css`

**Interfaces — Consumes:** `phoneApproval`, `/ui-api/session/mfa/approval`, `/approval/status`, `phoneApproval: true` on `/ui-api/session/mfa`. **Produces:** section `#phone-view` with `#phone-number`, `#phone-resend`, `#phone-use-code`.

- [ ] **Step 1:** `showMfa(result)` opens `#phone-view` when `result.phoneApproval`, else today's form. An email factor sends its code only once the user chooses the code.
- [ ] **Step 2:** Poll the status every 2 s with one request in flight; stop when the view or the step changes. `approved` → redeem; `denied` → back to login with "Rechazaste este inicio de sesión desde tu teléfono."; `mismatch` and `expired` → explain and show "Enviar otra vez"; a network error keeps polling until the request's own expiry.
- [ ] **Step 3:** `PHONE_APPROVAL_PAUSED` or `PHONE_APPROVAL_UNAVAILABLE` → the code form with an explanation. "Usar un código" is visible from the first moment.
- [ ] **Step 4:** The number is announced once by screen readers and is not re-announced while polling. Commit `Wait for the phone at the second step of the sign-in`.

### Task 7: Linking from the portal

**Files:**
- Modify: `src/AuthCenter.Api/wwwroot/portal.html`, `assets/portal.js`

**Interfaces — Consumes:** `/api/auth/approval-devices`, `qrSvg(text, label)`, `reauthenticate(purpose, description)`. **Produces:** card `#phones-card` with `#phones-list` and `#add-phone`; dialog `#phone-dialog` with `#phone-qr` and `#phone-code`.

- [ ] **Step 1:** Hide the card when `configured` is false. With MFA off, replace the button with "Activa primero la verificación en dos pasos."
- [ ] **Step 2:** "Vincular un teléfono" → `reauthenticate("factor.enroll", …)` → dialog with the QR of `${location.origin}/device#code=…`, the code as `XXXX-XXXX`, iPhone steps and its expiry. Poll the list every 3 s while open; close and confirm when a phone appears.
- [ ] **Step 3:** Each phone shows name, linked date, last use and "Notificaciones desactivadas" when so, with "Desvincular". Commit `Link and unlink phones from the portal`.

### Task 8: End to end, accessibility and documentation

**Files:**
- Create: `tests/AuthCenter.HostedUi.Tests/e2e/phone.spec.mjs`
- Modify: `e2e/support.mjs`, `e2e/accessibility.spec.mjs`, `playwright.config.mjs`, `docs/authentication-flow.md`, `docs/operations/OWNER-ACTIONS.md` (new OPS action), `README.md`, `OKTA-LEVEL-ROADMAP.md`

- [ ] **Step 1:** The Playwright server runs with a VAPID pair generated per run and `PhoneApproval__AllowedPushHosts__0=push.invalid`, a name that never resolves: delivery fails and nothing leaves the machine. `support.mjs` gains `linkPhone(browser, user)`: a second context with a virtual authenticator, granted notifications and a stubbed `PushManager.prototype.subscribe`.
- [ ] **Step 2: Tests:** link by QR address and by typed code; approve and land in the portal without touching the computer; "No soy yo" returns to the login; a wrong number then the right one; use a code instead; an OAuth request for an MFA application finishes with the phone; unlink in the portal, next sign-in asks for the code; an iPhone user agent sees the installation steps.
- [ ] **Step 3:** Add every new view to the axe checks and the 320 px reflow check.
- [ ] **Step 4:** Document the endpoints and rules, the `mca` value, and the owner action: `npx web-push generate-vapid-keys`, private key in Key Vault, the three `PhoneApproval__*` variables, migration first, what rotating the keys does, and a manual check on a real Android and a real iPhone. That check is the only proof of real delivery.
- [ ] **Step 5:** Run everything CI runs: Release build, pending model changes, all .NET tests with SQL Server, `npm test`, Playwright. Commit `Cover phone approval end to end and document it`.
