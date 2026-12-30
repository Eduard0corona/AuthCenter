# AuthCenter — Architecture

## Overview

AuthCenter is built with Clean Architecture. The solution is divided into five layers with strict dependency rules.

```
src/
├── AuthCenter.Domain          ← Core business entities and enums
├── AuthCenter.Contracts       ← Shared DTOs for API input/output
├── AuthCenter.Application     ← Interfaces, use-case logic, validators
├── AuthCenter.Infrastructure  ← EF Core, Identity, JWT, external services
└── AuthCenter.Api             ← Controllers, middleware, DI composition root
```

## Layer Responsibilities

### AuthCenter.Domain
- Contains all business entities: `ApplicationUser`, `ApplicationRole`, `ApplicationSystem`,
  `DirectoryGroup`, group assignments, `Permission`, `RefreshToken`, etc.
- Contains `ApplicationRegistrationMode` enum and `DomainConstants`.
- **Has no dependencies on other layers.**
- References `Microsoft.Extensions.Identity.Core` only to allow `ApplicationUser : IdentityUser<Guid>`.

### AuthCenter.Contracts
- Contains request/response DTOs shared between the API and external consumers.
- No business logic. No infrastructure dependencies.
- Depends on: **nothing**.

### AuthCenter.Application
- Defines all service interfaces (`IAuthService`, `ITokenService`, `IGoogleAuthService`, etc.).
- Contains FluentValidation validators for all incoming requests.
- Contains `OperationResult<T>` for typed, non-throwing service outcomes.
- Contains application exception types (`NotFoundException`, `ConflictException`, `ForbiddenException`).
- Depends on: **Domain**, **Contracts**.

### AuthCenter.Infrastructure
- Implements all interfaces defined in Application.
- Contains `AuthCenterDbContext : IdentityDbContext<ApplicationUser, ApplicationRole, Guid>`.
- All entity configurations via `IEntityTypeConfiguration<T>`.
- JWT token generation with `System.IdentityModel.Tokens.Jwt`.
- Google ID Token validation with `Google.Apis.Auth`.
- Refresh token rotation with SHA-256 hashing.
- `AuthCenterSeeder` for initial data.
- Depends on: **Application**, **Domain**, **Contracts**.

### AuthCenter.Api
- ASP.NET Core Web API with Controllers (no Minimal APIs).
- `Program.cs` is the DI composition root.
- Contains `ExceptionHandlingMiddleware` mapping exceptions to HTTP status codes.
- `PermissionPolicyProvider` + `PermissionAuthorizationHandler` for claim-based permission policies.
- `CurrentUserService` extracts the authenticated user from `HttpContext`.
- Depends on: **Application**, **Infrastructure**, **Contracts**.

## Dependency Rules

```
Api ──────────────────────────→ Application
 │                                    │
 ├──────────────────────────→ Infrastructure
 │                                    │
 └──────────────────────────→ Contracts
                                      │
                                   Domain
```

No layer may reference a layer above it. Infrastructure must not reference Api.

## Key Design Decisions

- **No MediatR**: Services are injected and called directly. This keeps the call graph explicit and avoids ceremony for a service with focused scope.
- **OperationResult pattern**: Services return `OperationResult<T>` instead of throwing for expected failures. Only truly exceptional cases (entity not found after an assumption) throw exceptions caught by middleware.
- **Refresh token rotation**: Every use of a refresh token creates a new one and revokes the previous. Detected reuse (presenting a token that was already rotated) revokes the user's sessions for the application; the token of a session that was closed is only refused.
- **Permission policies**: `PermissionPolicyProvider` intercepts any policy name and creates a `PermissionRequirement` from it, enabling `[Authorize(Policy = "AUTHCENTER_USERS_READ")]` without registering each permission manually.
- **Configuration validation**: non-development environments fail fast when critical connection, JWT, and CORS settings are missing or still use placeholder values.
- **Dates**: every `DateTime` is an instant in UTC. SQL Server's `datetime2` does not keep the zone, so a convention of `AuthCenterDbContext` reads all of them with `Kind = Utc`: services and controllers never call `DateTime.SpecifyKind` on what they read, and the API answers them with `Z`.
- **Integration testing**: API integration tests run against EF Core InMemory and seed the same default `AUTHCENTER` application, roles, permissions, and admin flow used by the application seed.
- **Application-scoped tokens**: login and refresh issue JWT roles, permissions, and application claims scoped to the requested application, preventing cross-application permission leakage.
- **One session, one current credential**: a browser keeps the same single sign-on session (and `sid`) while the person moves between applications, and withdrawing access ends the sessions last used for that application. The hosted-login cookie and the first-party access token are therefore valid only for the session's latest sign-in: `FirstPartySessionCheck` refuses one issued for another application or before that sign-in, so a kept copy cannot outlive the access it describes.
- **Effective group entitlements**: group membership grants access only through an explicit
  application assignment; group roles must belong to that application. Role and permission queries
  union direct and group-derived entitlements, and entitlement changes revoke affected sessions.
- **Universal directory profiles**: stable custom-attribute definitions own type and bounded
  validation constraints. Values are canonical JSON linked by definition/user, required attributes
  always have a valid default, and incompatible schema edits are rejected before existing data can
  be invalidated.
- **Versioned fail-closed application policies**: one editable draft per application is isolated
  from runtime. Published versions are immutable and rules evaluate user, group, CIDR, UTC schedule,
  risk and assurance in priority order. Publishing atomically archives the previous version, audits
  the transition and revokes sessions. The same evaluator powers an administrative dry-run with
  per-rule explanations, so simulation and production cannot drift.
- **Passkeys**: ASP.NET Core Identity WebAuthn validates exact RP/origin, challenge, signature,
  user-verification flags and replay counter. Ceremony application context is single-use and
  distributed; verified assertions issue the same application-scoped JWT/refresh sessions as other
  authentication methods and satisfy an MFA policy without weakening its assurance.
- **Step-up and adaptive risk**: sensitive operations use opaque, random, short-lived, single-use
  proofs bound to a user and closed purpose; only the proof hash is retained. A user-verified
  passkey raises assurance to `PhishingResistant`. Adaptive observations retain HMAC-protected
  network prefixes and device families instead of raw values, detect new contexts, failure bursts
  and impossible travel, and expire automatically.
- **Enterprise federation**: providers are data scoped to an application. OIDC uses server-side
  authorization-code redemption, PKCE, nonce/state, discovery and cached JWKS with forced refresh
  after signing-key failure; client secrets are protected with shared Data Protection keys. SAML
  emits signed Redirect-binding AuthnRequests and metadata, accepts only a signed correlated POST
  response with one assertion, exact issuer/audience/destination, bounded clock skew and SQL-backed
  replay protection. Routing evaluates application, email domain, directory group and canonical
  profile value before audited JIT provisioning or explicitly configured verified-email linking.
- **Lifecycle automation**: SCIM provisioning tokens are random, stored only as SHA-256 hashes,
  scoped per application/resource/action, expiring and rotatable. SCIM Users/Groups enforce
  application boundaries, bounded `eq` filters and pagination, PATCH allowlists, deprovisioning and
  entitlement-session invalidation. Authoritative profile mappings reject writes from other
  sources; dynamic group rules feed the existing group application/role model.
- **Event hooks**: verified public HTTPS destinations receive a minimized event envelope. The body
  is signed with a per-hook HMAC secret protected by Data Protection, and stable event/idempotency
  headers allow consumer deduplication. Audit creation and delivery enqueue share one database
  save; workers claim rows across instances, retry exponentially and expose terminal dead letters
  for explicit replay.
- **First-party web experience**: the hosted login, self-service portal and administrative console
  use an encrypted `HttpOnly`, `Secure`, `SameSite=Strict` cookie selected independently from API
  bearer authentication. Unsafe cookie-authenticated requests require a same-origin CSRF header;
  every administrative API still authorizes effective permissions server-side. Per-application
  branding accepts only bounded colors and HTTPS links, while CSP disallows inline scripts and
  custom CSS. OAuth consent is persisted per user/client/scope and revocation also invalidates the
  affected refresh sessions.
- **Developer platform**: the .NET SDK generates PKCE and configures strict RS256 resource-server
  validation through discovery/JWKS. The dependency-free TypeScript SDK keeps token storage as an
  explicit consumer decision. Executable SPA/web/API quickstarts contain only public example
  values, and a CI conformance profile exercises OIDC and SCIM contracts.
- **Observability and reliability**: OpenTelemetry emits ASP.NET Core, outbound HTTP, runtime and
  bounded platform metrics to Azure Monitor when its Key Vault connection reference is present.
  Custom dimensions are a fixed low-cardinality allowlist and never contain identity, credentials,
  raw URLs or network values. Serilog writes the log to the console and hands warnings and errors to
  `LogExportSink`, which exports them through the same pipeline, with the resource and trace of the
  operation, even when that trace is not sampled. Only the values that a message names leave the
  process, and `LogRedaction` takes credentials and email addresses out of them. The DbContext attaches the current W3C trace ID to every new audit
  entry, including event-hook envelopes, so operators can move between a request trace and System
  Log without widening the log payload. SLOs, multi-window burn alerts, k6 profiles and guarded
  restart/restore/failover scripts are versioned under `ops/` and `scripts/ops/`.
- **Administrative workflows**: user creation, invitations, pending access approval, role/permission activation, and audit-log search are exposed through permission-protected controllers.
- **Organizations kept apart**: one attribute, `OrganizationAccessAttribute`, decides who may call each action of the panel's API. It asks for a session of the panel and reads the membership from the database in every request, so someone removed loses access at once, and an organization that is not theirs answers 404. `OrganizationIsolationTests` walks every route of the panel, including future ones, to check that none lacks it.
- **External applications are read-only**: `ExternalApplicationWriteGuard` inspects what each save of the console or SCIM is about to change and refuses anything that belongs to an application with an organization (`409 EXTERNAL_APPLICATION_READ_ONLY`). It works on the model rather than in each service, and a test fails when a new entity refers to an application in a way it does not follow.
- **Access to an external application is born at consent**: signing in towards an organization's application only proves who the person is. `ExternalApplicationEntry` decides who may enter and is the only place that grants the access, when the person accepts on the hosted page, which every sign-in method and every open session goes through. The count of people in testing and the grant are one transaction under a lock per application, so two people cannot take the last place. Leaving from the portal takes the access, its roles and the consent away together, and so does being withdrawn by the organization, which leaves an inactive record so that the person does not come back alone.
- **An invitation is the organization's and gives nothing until it is accepted**: `OrganizationInvitation` keeps the address and a hash of the token, and a pending one is only another reason why `ExternalApplicationEntry` lets somebody in. It says nothing of the account behind the address, and once accepted the address goes away: from then on it is the person's. Entering takes only the lock of the people of the application, not that of the organization, so accepting, canceling and sending again decide on the row of the invitation, with a conditional update, which came first.
- **An account that nobody confirmed belongs to whoever has the address**: anybody could have created it. The link of an email proves the inbox and not who created it. `AddressProofs` confirms an address only for whoever also proves that the account is theirs, with its password or its open session, or takes it by choosing a password. `UnconfirmedAccount` gives it to them then, and when they register from an invitation, without what a stranger could have left in it. An emailed sign-in link never confirms, and the word of an enterprise provider about the address does not link its identity to such an account. `CredentialMark` ties each step of a sign-in to the security stamp of the credential that it proved, and `LastingCredentials` does the same with what an open session adds, so that nothing begun before the change ends after it.
- **The activity of an organization is a closed list**: `OrganizationActivity` says for each audited action what it is called, whom it may name and which single field it shows; one that is not in the table is not shown, and a test fails when an event with an organization is neither in it nor hidden on purpose. The address of somebody is shown only while they are in. `AuditLogs` has an index for it that only holds rows with an organization, so internal events pay nothing.
- **An external application signs out only of itself**: an organization must not sign people out of the others, so its sign-out ends its own grants of the session and the hosted page asks about AuthCenter. Its notices name the person and not the session: the session of AuthCenter goes on with the same `sid`, and a client that remembers a notified `sid` as ended would refuse the person when they come back. `AuthCenter.Client` 1.1.0 does so for as long as its own sessions last (8 hours by default); later versions refuse only the sessions opened before the notice, but an organization may use any library.
- **The stage of an external application is a date**: `ApplicationSystem.ProductionAt`, null while it is in testing. Only `ExternalApplications.IsInTesting` decides from it whether the limit of people and the notice apply, and nothing clears it: there is no way back to testing. `ProductionRules` is likewise the only place that says which addresses production admits, for going there, for changing the addresses afterwards and for the domain that the consent page names.
- **AuthCenter names an unproven destination before it sends the browser there**: a link of AuthCenter that ends in the site of a stranger borrows its good name. `UncheckedDestinations` says whether an address of an external application is one that AuthCenter does not answer for (the application is in testing, or the host is outside the proven domains of its organization); the sign-out page and `/continuar`, for the errors of `/oauth/authorize`, use the same rule. Internal applications and this same computer never show it.
- **The public site has one text for each setting**: its files hold both, `SitePages` keeps at startup the one of `Organizations:Enabled`, and a file asked by its name leads to its page, so nobody is offered what is switched off.
- **The DNS is never asked with a lock open**: an answer may take seconds, and the changes of an organization go one at a time under its lock. The check from the panel asks first and then reads the domain again under the lock. The weekly one (`OrganizationDomainReview`) claims a domain by putting its next check off for an hour, asks, and saves the result only if the claim is still its own and nobody changed the domain meanwhile; so several instances can run it.
- **Silence is not a miss**: a DNS server that does not answer says nothing about the record, and a fault of ours would take their domains away from everybody. A check without an answer is repeated the next day, and counts only after 30 days without any; the time in which nobody asked, because the service was stopped or the organization suspended, is left out of them.
- **Losing a domain cuts nothing**: the organization hears of the first miss, and after three in a row the domain admits no new addresses and takes no application to production, but the applications that were there go on, with every address they had, and people keep entering. A domain that an application in production needs cannot be removed, not even once lost: it is the one to recover.
- **An organization that comes back proves its domains again**: nobody asks while it is suspended or closed, so reactivating or reopening it (`OrganizationStatusChanges`) has its proven domains asked for in the next round. The earlier misses are forgotten, unless the check of the domain is more than 21 days late: the three weeks that lose one have already passed and the first miss loses it. It is measured on the check, and not on the last change of status, because suspending a closed organization would hide how long nobody asked. Otherwise a proof of any age would be worth three more weeks. A silence counts from the return.
- **A suspended organization keeps its domains from the others**: two organizations may prove the same domain, but not while one that proved it is suspended, or suspending would be avoided with a new organization. It reaches the domains above and below it. Only those it proved count: if adding one were enough, anybody could block the domain of somebody else. The answer, `DOMAIN_UNAVAILABLE`, does not give the reason, because no organization has to know that another one is suspended.
- **Access governance**: application owners, access requests (portal, registrations that require approval, pending access), periodic access reviews with recurrence and separation of duties rules live in `Services/Governance`. Owners decide from the portal and administrators from the console; nobody decides on themselves. Separation of duties is preventive for administrative changes and detective for SCIM, dynamic rules and federation. `GovernanceMaintenanceService` expires requests and completes and repeats reviews, one instance per campaign.
