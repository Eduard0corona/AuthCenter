# AuthCenter - Authentication Flows

## Register with Email/Password

```
Client -> POST /api/auth/register
         { fullName, email, password, applicationCode }

1. Validate request.
2. Load ApplicationSystem by code. Return 400 if not found or inactive.
3. Check ApplicationRegistrationSettings:
   - AllowPasswordLogin must be true.
   - RegistrationMode must not be Closed or InviteOnly.
   - AllowedEmailDomains must allow the email domain when configured.
4. Verify email is not already taken.
5. Create ApplicationUser via UserManager.CreateAsync.
6. Grant UserApplicationAccess:
   - Open -> IsActive = true.
   - ApprovalRequired -> IsActive = false, plus the AccessRequest behind it (source Registration,
     asking for the default role); the application's owners are emailed. An owner decides it from
     the portal, or an administrator from the console queue or the users page; nobody decides their
     own request and separation of duties is checked first. A rejected request leaves the access
     revoked, never pending.
7. Assign DefaultRole if configured.
8. If RequireEmailConfirmation is true, send the confirmation link (same transaction).
9. Commit. The first sign-in runs after the commit: its services (risk signals, sessions) write
   through their own connections and would otherwise wait on the uncommitted user row.
10. If RequireEmailConfirmation, return EMAIL_CONFIRMATION_REQUIRED; if ApprovalRequired, return
    APPROVAL_REQUIRED.
11. Run the application's gate (access policy, MFA). A factor to enroll (MFA_SETUP_REQUIRED) or a
    denial keeps the account; otherwise build and return AuthResponse.
```

`/login?application={code}&return_url={path}&create_account=1` opens the form that creates an account instead
of the sign-in, where the application is open to self-registration. Whoever is already signed in goes on as
without it. The public site uses it to take a company to the panel.

## Email Confirmation

```
Client -> POST /api/auth/confirm-email
         { email, token, password?, newPassword? }

1. Check the token of the link, without spending it. Whatever is wrong with it, or if there is no such
   account, INVALID_TOKEN: nobody without the link learns anything.
2. With newPassword, take the account (below) and confirm. A weak one: WEAK_PASSWORD.
3. Otherwise the caller proves that the account is theirs, with its open session (the cookie of the browser
   or a first-party access token) or with its password. A wrong one: INVALID_PASSWORD, and it does not count
   to lock the account. None, or an account without a password: ACCOUNT_PROOF_REQUIRED (409).
4. Confirm, only if the credentials of the account are still those that were proved.
5. Record audit log: EMAIL_CONFIRMED, after ACCOUNT_TAKEN_BACK if it was taken.
6. User can now sign in when application access is active.
```

The link proves the inbox and not who created the account: anybody could have registered with the address of
somebody else, and be waiting for them to confirm it. Until 3 or 2 is met nothing changes and the link still serves.
A link of an address that is already confirmed changes nothing either.

Taking the account leaves it with only the new password: sessions, codes not yet redeemed, passkeys, trusted devices,
linked providers and consents end, and so does the second factor, unless somebody gave the account something (as in
the invitation, below), because a stolen mailbox must not be enough to skip it. `POST /api/auth/reset-password` does
the same with an account that nobody confirmed; that of a confirmed one keeps passkeys, providers and second factor.

A change of address (`POST /api/auth/email-change/confirm`, `{ userId, newEmail, token, password? }`) asks for the same
proof, without the way of taking the account: whoever has the new inbox may not be who asked for it. Its wrong
passwords do count, as at sign-in (ACCOUNT_LOCKED), and a link that is not good is EMAIL_CHANGE_FAILED.

## Invitation

```
Admin -> POST /api/users/invitations
         { fullName, email, applicationSystemId, roleIds?, callbackBaseUrl? }

1. Require AUTHCENTER_USERS_WRITE.
2. Validate target application and allowed email domains.
3. Create user if needed.
4. Grant application access.
5. Assign requested roles when compatible with the application.
6. Send invitation token. The same reset-password endpoint accepts the token and sets the first local password.
```

## Emailed links and the hosted pages

With `ActionLinks:DefaultBaseUrl` (or `ActionLinks:ApplicationBaseUrls:{code}`) pointing at
AuthCenter, the links in its emails open hosted pages:

| Link | Page action |
|---|---|
| `/reset-password?token&email&application` | New password → `POST /api/auth/reset-password` (confirms the address, closes every session and forgets trusted devices). It goes on, in the same browser, with the sign-in where it was asked for, if that was from an organization's application, the panel or the emailed link of any application |
| `/accept-invitation?token&email&application` | First password → `POST /api/auth/reset-password` |
| `/confirm-email?token&email&application` | The password of the account, or a new one → `POST /api/auth/confirm-email`. With the sign-in under way in the same browser it signs in with it and goes on. Signed in to that account, only a button |
| `/confirm-email-change?token&email&userId` | The password of the account → `POST /api/auth/email-change/confirm`. Signed in to that account, only a button |
| `/magic-link?token&email&application` | Sign in → `POST /ui-api/session/magic-link {token}` |
| `/invitacion?token` | An organization's invitation, always at AuthCenter: `POST /ui-api/session/invitation/describe`, then `register` or a sign-in, then `accept` |

The page removes the token from the address bar before anything else, is served with
`Referrer-Policy: no-referrer` and `Cache-Control: no-store`, and acts only on a click, so link
scanners that open it do not consume the token. A magic link requested from the hosted login
continues, in the same browser, the authorization request or return URL it was requested from.

## Invitation of an organization

```
Panel -> POST /api/organizations/{id}/applications/{applicationId}/invitations  { email, roleId }
         POST /api/organizations/{id}/invitations                               { email, role }   to the team
Email -> /invitacion?token=...   (7 days; sending it again makes another link and ends this one)

POST /ui-api/session/invitation/describe  { token }
     -> { organizationName, applicationName, applicationCode, memberRole, email, scopes, inTesting,
          verifiedDomain, redirectHost, account, hasPassword, canGetPassword, asksPassword, isSignedIn, isAccepted, accepted }
POST /ui-api/session/invitation/register  { token, fullName, password }   any of the steps of a sign-in
POST /ui-api/session/invitation/accept    { token }                       { applicationUrl } or { organizationId }
```

1. An invitation gives nothing until it is accepted. `describe` changes nothing, so the scanners of the
   mail do not use it up, and it is the only one that says whether the address has an account: whoever has
   the token received the email. The organization is never told.
2. `account` says what comes next: `None` or `Unconfirmed`, they register; `Ready`, they sign in, to the
   application or, for the team, to the panel; `NeedsRecovery`, the page sends them an email to choose
   another password and they open the invitation again; `NeedsAdministrator`, only AuthCenter's
   administrator can help them. `canGetPassword` says that a `Ready` account without a password may make one with
   `forgot-password`, where the application takes passwords.
3. Registering an `Unconfirmed` account gives it back to the owner of the address: anybody could have
   created it. The password is replaced, and its sessions, passkeys, second factor, trusted devices, linked
   providers and consents go (`ACCOUNT_TAKEN_BACK`). An account to which somebody gave something (a role
   that is not a default one, a group, a team, an access) is not taken back: it is `NeedsRecovery`, or
   `NeedsAdministrator` if it has no password of its own.
4. `accept` only takes the cookie of this browser, never a bearer token, and a session of the invited
   address. To an application it gives the access, the role of the invitation or the default one, and the
   consent, in one transaction. To the team it gives the membership; the panel asks for its second factor.
   Accepting again what was accepted is the same success.

| Code | Meaning |
|---|---|
| `404 INVITATION_NOT_AVAILABLE` | One answer for a token that does not exist and for an invitation that was canceled, sent again or accepted by somebody else, or whose application is off, organization not active, domain not admitted or person withdrawn from the panel |
| `410 INVITATION_EXPIRED` | Its 7 days passed |
| `409 INVITATION_FOR_ANOTHER_ACCOUNT` | Whoever is signed in has another address |
| `409 ACCOUNT_EXISTS`, `409 ACCOUNT_NEEDS_RECOVERY` | Registering, when they have to sign in or to recover the account |
| `409 APPLICATION_TEST_LIMIT_REACHED`, `409 MEMBER_LIMIT_REACHED` | There is no room now. The invitation goes on |

## Hosted sign-in steps

```
POST /ui-api/session/login | passkey/complete | magic-link | federation/complete | forced-change
  -> { user, csrfToken }                                     signed in
  -> { requiresMfa, mfaPendingToken, mfaMethod }             POST /ui-api/session/mfa
                                                             (email factor: POST /ui-api/session/mfa/email-otp)
  -> { requiresMfaEnrollment, enrollmentToken }              POST /ui-api/session/mfa/enrollment/start -> totpUri, secret
                                                             POST /ui-api/session/mfa/enrollment/complete -> session + backup codes
  -> { requiresPasskeyEnrollment, enrollmentToken }          POST /ui-api/session/passkey/enrollment/options|complete,
                                                             then a passkey sign-in
  -> { requiresPasswordChange, passwordChangeToken }         POST /ui-api/session/forced-change
  -> { requiresJoin, joinToken, applicationName, email }     POST /ui-api/session/join {joinToken}
```

1. Enrollment tokens are single-use, bound to the user, the application and the factor, and expire
   with twice the MFA window. JSON API clients receive a fixed message instead of the token.
2. A pending second factor allows five attempts; it is spent by the first success or the fifth
   failure. Ten failures without a success in 15 minutes, over any number of sign-ins, answer
   `ACCOUNT_LOCKED` for the account's second factor until the oldest failures expire. Each
   authenticator code is accepted once (its time step is remembered). Disabling MFA, regenerating
   the backup codes and enabling email codes from an open session spend the same ten attempts, and
   the password asked there (reauthentication, password change, account deletion) counts towards the
   sign-in lockout: a stolen session is not a place to guess either.
3. The OAuth step-up (`POST /oauth/interactions/{id}/step-up`) answers the same steps, so a user
   who lacks the factor the client's application requires enrolls it in place and the request
   completes on the same single sign-on session.
4. Direct visits read `GET /ui-api/session/login-options?applicationCode=` (password, magic link,
   federation); authorization requests read the interaction context, whose `expiresAt` the page
   uses to tell the user when the request expired.
5. `requiresJoin` is only for the organizations panel (`AUTHCENTER_ORGANIZATIONS`): someone with an
   account and a confirmed email, whom nobody gave or withdrew access to it before, is asked first.
   It is offered while self-service is on, to emails of the domains that registering in the panel
   accepts, and always to members of an organization that is not closed and to whoever has a pending
   invitation to the team of an active one; the MFA enrollment may also answer it. `joinToken` is single-use
   and expires with twice the MFA window; a spent one answers `INVALID_JOIN_TOKEN` (401). Accepting continues with any of
   the steps above, and the access is granted only when the session is created: a sign-in left
   halfway grants nothing.

## Login with Email/Password

```
Client -> POST /api/auth/login
         { email, password, applicationCode }

1. Validate request.
2. Find user by email. Return 401 if not found or IsActive=false.
3. Verify password.
4. Load requested ApplicationSystem with settings.
5. If RequireEmailConfirmation and EmailConfirmed=false, return 401.
6. Verify active UserApplicationAccess for that application.
7. Update LastLoginAt.
8. Return AuthResponse scoped to the requested application.
```

## Refresh Token

```
Client -> POST /api/auth/refresh-token
         { refreshToken, applicationCode? }

1. SHA256-hash the incoming token.
2. Query RefreshToken by TokenHash.
3. Reject missing, revoked, expired, or reused tokens.
4. Resolve the application from the stored ApplicationCode.
5. Reject if caller supplies a different applicationCode.
6. Verify user still has active access to the application.
7. Rotate refresh token and issue a new access token scoped to that application.
```

## Authorization by Permission

```
1. User logs in for one application.
2. JWT includes only roles and permissions valid for that application.
3. PermissionPolicyProvider creates a PermissionRequirement from the policy name.
4. PermissionAuthorizationHandler checks the permissions claim.
```

## OAuth 2.0 / OpenID Connect authorization code

Each OAuth client is attached to one `ApplicationSystem`. Register the application first, then
create the client with its `applicationSystemId`, exact redirect URIs, exact scopes and grant
types. Public and browser/mobile clients must never receive or persist a client secret.

```
Client -> GET /oauth/authorize
          ?response_type=code
          &client_id=<registered-client>
          &redirect_uri=<exact-registered-uri>
          &scope=openid email offline_access
          &state=<unpredictable-client-state>
          &nonce=<unpredictable-login-nonce>
          &code_challenge=<base64url-sha256-verifier>
          &code_challenge_method=S256

1. AuthCenter validates client, application, redirect URI, response type, exact scopes, state,
   nonce, PKCE, prompt, max_age, login_hint, id_token_hint, acr_values and response_mode.
2. Single sign-on: when the browser already holds a hosted-login session that satisfies the
   request (no prompt=login/select_account, within max_age, same subject as id_token_hint, consent
   already given), AuthCenter evaluates the client's application for that session (step 5) and, if
   it allows it, answers the client directly. prompt=none never shows a page: it returns
   login_required (no usable session or a step-up is needed), consent_required or access_denied. An
   organization's application gets consent_required for anybody who is not in it (see below).
3. Otherwise AuthCenter stores a 10-minute interaction bound to this browser and redirects to the
   client login URL (the hosted login, https://<authcenter>/login) with `interaction_id`. The page
   reads GET /oauth/interactions/{interactionId}/context and signs the user in to the client's
   application (its branding, password policy, access policy and MFA).
4. The consent UI calls authenticated GET /oauth/interactions/{interactionId} to render application
   name and requested scopes, then posts `{ interactionId, consent }` to /oauth/authorize/complete.
   For an organization's application it posts `{ interactionId, consent, personId }` (see below).
5. AuthCenter evaluates the client's application for the session: active application access, the
   published access policy (with the browser's address and risk), the application's MFA setting,
   the user's own MFA and the least demanding supported acr_values. A denial goes back to the
   client as access_denied. A session below the required assurance gets STEP_UP_REQUIRED without
   consuming the interaction: the hosted login calls POST /oauth/interactions/{id}/step-up, the user
   verifies a second factor (or a passkey) and the same single sign-on session, with the same sid,
   is strengthened before the request completes. An application of AuthCenter's own that does not
   admit passwords does not accept one written in the panel of organizations or in an application of
   theirs, even with a second factor: that session counts as none, so the page asks to sign in again
   (LOGIN_REQUIRED; login_required with prompt=none), and signing in with a passkey, an emailed link
   or a provider lets the person in. One that admits passwords accepts that session, but if it needs
   a second factor it asks for the whole sign-in: a step-up would hide where the password was
   written. SAML applications follow the same rule (NoPassive when the request is passive).
6. AuthCenter redirects to the exact callback with `code`, original `state` and `iss` (or renders
   an auto-submitted form for response_mode=form_post). Protocol errors use the same callback only
   after its URI is trusted; client/redirect errors are never redirected. An error for an
   organization's application at a host that AuthCenter does not answer for (in testing, or out of
   its verified domains, but this same computer) goes first to /continuar?id=..., which names the
   host and waits up to 10 minutes for the person; not when it is asked from a frame or a program.
7. The client exchanges the single-use code at /oauth/token with the original verifier. A
   confidential client authenticates with HTTP Basic or form credentials; a public client sends
   only client_id.
8. The access token contains application-scoped roles and permissions. `email` and `name` appear
   only when their scopes permit them. The ID token carries sid, auth_time, amr and acr; the
   access token carries auth_time, amr and acr too (RFC 9068), so an API can require "mfa" itself.
   amr is always a JSON array (`["pwd"]`, `["pwd","otp","mfa"]`, `["fed"]`, `["pop","mfa"]`...)
   taken from the authentication recorded on the session when the code was issued; request
   parameters (amr, claims, ...) never change it. An organization's application is told less: see
   the applications of an organization below.
9. `offline_access` creates a rotating refresh-token family with a fixed absolute expiration.
   Reuse of an old member revokes the entire family. Every refresh checks application access and
   the published access policy again (network conditions use the address of the sign-in session),
   and a denial revokes the family. A refreshed access token keeps the auth_time, amr and acr of
   the authentication that started the grant: a later step-up of the browser session does not
   upgrade an existing grant, the client has to authorize again.
```

The client must compare returned `state`, validate the ID token signature/issuer/audience/expiry,
and compare `nonce`. Never log authorization codes, client secrets, access tokens, refresh tokens,
PKCE verifiers or ID tokens.

### The applications of an organization

Signing in towards one of them only proves who the person is. The access is born when they accept:

```
GET  /oauth/interactions/{interactionId}
     -> external: { organizationName, personId, email, inTesting, verifiedDomain, redirectHost,
                    isFirstEntry, blockedCode }
POST /oauth/authorize/complete  { interactionId, consent, personId }
     -> access, default role and consent in one transaction, then the code
```

The page says whose the application is. With `inTesting`, that AuthCenter has not checked it yet. In
production, `verifiedDomain` is the proven domain of the organization that covers the address the person
goes back to, the most specific one if there are several: AuthCenter checked that the organization
controls it. It is null in testing, and in production once that domain is lost: the page then says that
AuthCenter can no longer check that `redirectHost`, the host of that address in ASCII, is the
organization's. It is only a notice: whoever could enter still can.

1. They are entered only from the hosted login. The JSON API (`/api/auth/*`) never gives a session towards
   them, not even to somebody with access: signing in answers `ACCESS_DENIED`, or `EMAIL_NOT_CONFIRMED`
   first if the address is not confirmed, and registering `REGISTRATION_CLOSED`. Completing the
   interaction with a bearer token answers `ACCESS_DENIED`. An account created from the hosted login of
   an `Open` one starts without access too.
2. `consent` has to be explicit: left out it means yes for the other applications, and here it is no
   answer. To accept, `personId` must be the `personId` of the interaction and the person signed in:
   another account may have signed in since the page asked. Otherwise the answer is `CONSENT_REQUIRED`
   and the interaction goes on. It is asked again only if the consent does not cover the requested
   scopes, or with `prompt=consent`.
3. Until they accept, the organization does not see them and they take no place. Declining goes back to
   the application as `access_denied`.
4. Who may enter is checked again when accepting. `APPLICATION_TEST_LIMIT_REACHED` (it is in testing and
   full) and `EMAIL_NOT_CONFIRMED` keep the interaction, and `blockedCode` tells them beforehand. Signing in
   with an address that is not confirmed answers `EMAIL_NOT_CONFIRMED` too. Somebody without access in an
   application that is not `Open`, or whom the organization withdrew, gets `ACCESS_DENIED` when signing
   in; with a session already open they go back to the application as `access_denied`. A pending invitation
   to their confirmed address opens both, also without its link: accepting here accepts it.
5. DELETE /oauth/consents/{grantId}, "Salir de la aplicación" in the portal, takes away the access, its
   roles, the consent and the grants. The AuthCenter session goes on.
6. While the application is off, or its organization suspended or closed, it has no active client: a
   refresh is refused, and `/oauth/authorize` never goes back to it. A browser (`Accept` with
   `text/html`) goes to `/login?application_unavailable=1`, which says that the application is not
   available and names neither it nor the reason, also with `prompt=none`. Anything else gets
   `400 INVALID_CLIENT`, as for a client that does not exist. An application of AuthCenter's own that is
   off answers the 400 to browsers too.

7. Its tokens carry `sid`, but neither how the person signed in to AuthCenter nor when. `amr` is never sent.
   `acr` only comes if the request had `acr_values`, with the first class of that list that the session
   meets, even if it meets a higher one. `auth_time` only comes if the request had `max_age`. A refreshed
   access token says the same as the first one.
8. A silent request (`prompt=none`) answers `consent_required` for whoever is signed in to AuthCenter and is
   not in the application, whatever the reason: an organization can ask it of anybody who visits its site,
   and must not learn whether they were withdrawn or could enter. It evaluates and records nothing. For
   whoever is in, it works as always and counts as their last entry, but the activity does not show it.
9. The organization decides how people sign in: password, emailed link or both; a second factor; the domains
   of the addresses. Without passwords nobody creates an account by themselves, only from an invitation;
   signing in with one answers `PASSWORD_LOGIN_DISABLED`. Asking there for the link, in the panel or in an
   internal application, with an address that nobody confirmed sends an email to choose the password: somebody else
   may have chosen the one it has. Choosing it takes the account (see Email Confirmation). An account without a password
   gets its confirmation again. The page says the same in every case. So does, and for the same reason, asking for the
   confirmation again from any application of an organization or from the panel.
   «¿Olvidaste tu contraseña?» also gives one to a confirmed account that has none, from an application that takes
   passwords and from the panel, which asks for it before every change that matters. The account needs
   something of an organization (an access or a membership, or an invitation, even if they ended) and nothing outside
   them that governs it: a linked provider, SCIM, or an access, a role or a group of an internal application.
10. When the organization withdraws somebody or changes their roles, only the grants of that application end.
    It learns by the back-channel notice, if it has a public address for it, or when it renews: the refresh
    token is refused. An access token already given lasts until it expires (`Jwt:AccessTokenMinutes`, 15)
    for whoever validates it alone; that of somebody withdrawn is refused at once by introspection and
    `/oauth/userinfo`. A session that the application keeps by itself, without renewing nor receiving the
    notice, is up to the application: the panel says that they may go on inside until it checks again.

The logo of an application is an address that its organization chose. `/oauth/authorize`, `/oauth/logout`,
the SAML pages and the answers of a sign-in refuse with `400 INVALID_REQUEST` what the browser loads as an
image, a style, a script, a font, audio or video (`Sec-Fetch-Dest`), so that a logo that redirects there
neither signs anybody in nor out. The hosted pages show their shield until the logo loads, if it ever does.

## APIs, token exchange and introspection

```
Client -> GET /oauth/authorize?...&scope=openid orders.read&resource=https://orders.example.com/api
Client -> POST /oauth/token  grant_type=authorization_code ... [resource=https://orders.example.com/api]

1. orders.read is an API scope of the catalog; resource, when sent, must name exactly the APIs of
   the requested API scopes (invalid_target otherwise).
2. The user needs access to the application that owns the API.
3. The access token audience is the API (plus urn:authcenter:userinfo with openid) and its roles
   and permissions are those of the API's application. A grant covering several APIs requires
   resource at the token endpoint, including on refresh; each token has one API audience.

API -> POST /oauth/token  grant_type=urn:ietf:params:oauth:grant-type:token-exchange
          subject_token=<user token the API received>
          subject_token_type=urn:ietf:params:oauth:token-type:access_token
          resource=https://shipping.example.com/api

4. Only a confidential client with that grant, of the application owning the subject token's API
   (or the client the token was issued to), can exchange it. The new token keeps the user as sub,
   names the caller in act, is limited to the caller's scopes for the target API, keeps the
   subject token's auth_time, amr and acr and never outlives the subject token.

API -> POST /oauth/introspect token=<token>   (client_secret_basic or client_secret_post)

5. active is true only for the token's client or the APIs of the caller's application, and only
   while the user is active and until the single sign-on session (sid) behind the token is signed
   out or revoked. Its expiry alone does not count, as in /oauth/userinfo and token exchange.
   When the caller is a client of an organization, the user must also still be in its application:
   whoever left it or was withdrawn is inactive at once. An internal client is not told of that
   here, but when it renews or exchanges the token.
```

## OpenID Connect logout

```
Client -> GET /oauth/logout
          ?id_token_hint=<id token from this client>
          &post_logout_redirect_uri=<exact registered post-logout URI>
          &state=<client state>

1. AuthCenter validates the ID token (issuer, signature, typ; it may be expired), takes the client
   from its audience (or from client_id) and checks the exact post_logout_redirect_uri.
2. If the ID token belongs to the signed-in user and, when it carries sid, to this session, the
   session ends immediately. Otherwise the browser goes to /logout?logout_id=... and the user
   confirms there (POST /oauth/logout/{logoutId}/confirm with the hosted CSRF token).
3. Ending the session revokes it, revokes every OAuth refresh token it authorized and queues a
   back-channel logout for each client that received tokens through it.
4. The browser returns to post_logout_redirect_uri?state=..., or to /login?signed_out=1.
```

An organization's application signs out only of itself:

```
2. With such an ID token, its grants in this session (refresh tokens and unredeemed codes) end at once.
   Without it nothing ends until the user answers.
3. The browser always goes to /logout?logout_id=..., which asks about the AuthCenter session:
   POST /oauth/logout/{logoutId}/confirm   ends it too, as above
   POST /oauth/logout/{logoutId}/keep      it goes on: coming back asks for no password or consent
4. Either answer returns to the application, or without post_logout_redirect_uri to /login?signed_out=1
   (confirm) or /portal (keep).
```

If the browser has no AuthCenter session there is nothing to ask: the grants of the session that the ID
token names end and the browser goes straight back. If AuthCenter does not answer for the host it goes
back to (`uncheckedHost`), with a good ID token too, the browser goes to `/logout` first, which names it: a
link to AuthCenter may have been written only to end there. A request takes one answer. Afterwards, or after
10 minutes, it is `INVALID_LOGOUT_REQUEST`; an answer that could not be carried out can be given again.

Back-channel logout tokens are posted as `logout_token` to the client's `BackchannelLogoutUri`.
They are JWTs with `typ: logout+jwt`, `iss`, `aud` (client ID), `iat`, `exp` (2 minutes), `jti`,
`sub`, `sid` and `events: {"http://schemas.openid.net/event/backchannel-logout": {}}`, and never a
nonce. Clients must validate them like ID tokens, reject replays by `jti` and end every local
session created from that `sid` until then. They must accept later sign-ins with the same `sid`: when
the user's access to one application changes, only that application's clients are notified and the
single sign-on session goes on. AuthCenter.Client does this at `/auth/backchannel-logout`.

They carry no `sid` when only an organization's application ends and the AuthCenter session goes on: the
person leaves it from the portal, or answers the page and there was no such ID token, or the application
is turned off, by its organization or with it. The client then ends every session of that `sub` opened
until `iat`, and no later one. The application that signs out with its ID token gets no notice: it
already knows.

## Enterprise federation from the hosted login

```
Client -> GET /oauth/authorize?...&idp=<provider id>        (or &domain_hint=contoso.com)
AuthCenter -> 302 /login?interaction_id=...
Hosted login:
  GET  /oauth/interactions/{id}/context        -> identityProvider / domainHint / federationAvailable
  POST /ui-api/session/federation/discover     -> { federated, provider }   (domain_hint or typed email)
  POST /ui-api/session/federation/start        -> { redirectUrl }           (bound to this browser)
Browser -> upstream IdP (OIDC code + PKCE + nonce, or signed SAML AuthnRequest)
IdP -> GET  /api/federation/oidc/callback?code&state      (OIDC)
    -> POST /api/federation/saml/acs  SAMLResponse+RelayState (SAML, HTTP-POST binding)
AuthCenter validates the upstream response, links or provisions the user, syncs mapped groups,
stores a single-use result for the starting browser and answers 303 /login?...&federation_result=H
Hosted login:
  POST /ui-api/session/federation/complete {handle: H}
     -> access policy + MFA gate of the application -> session cookie, requiresMfa, or an error
  POST /oauth/authorize/complete -> code for the client (as after a password sign-in)
```

1. `idp` must be an active provider of the client's application; `domain_hint` must be a domain.
   Both are optional hints; an existing single sign-on session still answers the client directly.
2. Home realm discovery for anonymous callers only matches email-domain rules. Group and profile
   conditions apply only when the browser is already signed in as that email's user.
3. The callback/ACS never create a session. The result can only be redeemed once, within five
   minutes, from the browser whose `__Host-AuthCenter.Browser` cookie started the sign-in, so an
   attacker cannot plant their own upstream sign-in in a victim's browser.
4. The redeemed sign-in goes through the same gate as a password: active access, the published
   access policy, the application's `RequireMfa` and the user's MFA. With `TrustUpstreamMfa`, an
   upstream MFA satisfies it (`amr` `fed mfa`, `acr` `urn:authcenter:acr:mfa`); otherwise the
   hosted login asks for AuthCenter's second factor (`amr` `fed otp mfa`).
5. Requests that need a fresh sign-in (`prompt=login`, `select_account`, `max_age`) ask the IdP to
   authenticate again (`prompt=login` / `ForceAuthn="true"`).
6. A direct sign-in (no authorization request) sends `applicationCode` and a local `returnUrl`;
   any other return URL is dropped.
7. An identity without a link yet is linked to the account of its verified address only with
   `AccountLinkingMode` `VerifiedEmail` and if somebody confirmed that account. Otherwise,
   `ACCOUNT_LINKING_REQUIRED`: a stranger may have created it, and the session of the provider would let its owner
   confirm the address with the stranger inside. The hosted login offers «¿Olvidaste tu contraseña?», also where the
   application takes no passwords. Its email makes the account its owner's (Email Confirmation, above) and the next
   sign-in links it. An account without a password gets the confirmation email instead of the one of recovery.
8. Deleting an account takes the email, the name and the picture out of its links and keeps the subject, so the same
   identity gets `USER_INACTIVE`: it neither opens the deleted account nor creates another one. Google,
   Microsoft, GitHub and Apple do the same, except that an identity unlinked before the deletion gets
   `EXTERNAL_ACCOUNT_LINK_REQUIRED`, as any unlinked one.

### Linking a provider from the portal

```
Portal (signed in) -> POST /api/auth/reauth/password {purpose: account.link-provider}
                   -> POST /ui-api/session/federation/start {providerId, applicationCode, returnUrl: "/portal#providers", link: true}
                      (X-AuthCenter-Reauthentication: proof)
Browser -> upstream IdP -> callback/ACS -> 303 /portal?federation_link=H#providers
Portal -> POST /ui-api/session/federation/link {handle: H} -> linked provider
```

The upstream identity is linked to the account that started the link: never by email, only from
the same browser, only while that account is still signed in there (`FEDERATION_LINK_USER_MISMATCH`)
and only if another account does not already use it (`FEDERATION_IDENTITY_IN_USE`). A link result
cannot be redeemed as a sign-in, nor a sign-in result as a link.

## OAuth client credentials

This grant is only for confidential service identities and does not represent a user. Register a
client with only `client_credentials` and machine scopes; `openid` and `offline_access` are not
valid here. Authenticate to `/oauth/token` with `Authorization: Basic base64(client_id:secret)`.
The returned token contains the linked application claim but no user, roles, permissions or
UserInfo subject.

## OAuth refresh and revocation

Send a refresh token only to `/oauth/token` with `grant_type=refresh_token`. Store it in a secure,
server-side or platform-protected location. Each successful use replaces it. To sign out or react
to suspected compromise, call `/oauth/revoke`; AuthCenter returns success even for an unknown token
and revokes the known token's entire family. Already-issued stateless access tokens remain valid
until their short expiration, so sensitive consumers should keep access-token lifetimes small.

## Migration and rollout

Migration `LinkOAuthClientsToApplicationsAndHardenRefreshFamilies` adds the required application
foreign key and refresh-family metadata. During rollout it maps existing clients by exact
application code or by a `<application-code>-`/`<application-code>_` client-id prefix, preferring
the longest matching application code. It aborts instead of guessing when any legacy client cannot
be mapped. Review client/application mappings before deployment and apply migrations using the
database deployment identity; the App Service runtime identity intentionally has no DDL rights.
