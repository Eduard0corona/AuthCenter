using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services.Organizations;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services;

/// <summary>
/// OpenID Connect RP-Initiated Logout 1.0. A request carrying an ID token that belongs to the
/// browser's current session signs out at once; any other request must be confirmed by the user
/// on the hosted logout page. The post-logout redirect URI must be registered for the client.
/// An organization's application signs out only of itself, at once or with the answer, and the page
/// always asks about AuthCenter: one organization must not sign people out of the others. The page also
/// says where the browser goes next when AuthCenter does not answer for it, with a session or without.
/// </summary>
public sealed class EndSessionService : IEndSessionService
{
    private const string PendingPrefix = "oidc_logout";
    private const int PendingMinutes = 10;
    private const string SignedOutPage = "/login?signed_out=1";
    private const string PortalPage = "/portal";

    private readonly AuthCenterDbContext _db;
    private readonly ITokenService _tokens;
    private readonly ITransientStateStore _transientState;
    private readonly ISingleSignOnSessionService _sessions;
    private readonly IDateTimeProvider _clock;

    public EndSessionService(
        AuthCenterDbContext db,
        ITokenService tokens,
        ITransientStateStore transientState,
        ISingleSignOnSessionService sessions,
        IDateTimeProvider clock)
    {
        _db = db;
        _tokens = tokens;
        _transientState = transientState;
        _sessions = sessions;
        _clock = clock;
    }

    public async Task<OperationResult<EndSessionResult>> BeginAsync(EndSessionRequest request, EndSessionCaller caller, CancellationToken ct = default)
    {
        IdTokenHint? hint = null;
        if (!string.IsNullOrWhiteSpace(request.IdTokenHint))
        {
            hint = _tokens.ReadIdTokenHint(request.IdTokenHint);
            if (hint is null)
                return Failure("INVALID_REQUEST", "id_token_hint was not issued by this server.");
        }

        if (hint is not null && !string.IsNullOrWhiteSpace(request.ClientId) && !string.Equals(hint.ClientId, request.ClientId, StringComparison.Ordinal))
            return Failure("INVALID_REQUEST", "client_id does not match the id_token_hint audience.");

        var clientId = hint?.ClientId ?? (string.IsNullOrWhiteSpace(request.ClientId) ? null : request.ClientId);
        var client = clientId is null
            ? null
            : await _db.OAuthClients.AsNoTracking().Include(item => item.ApplicationSystem)
                .FirstOrDefaultAsync(item => item.ClientId == clientId && item.IsActive, ct);
        if (clientId is not null && client is null)
            return Failure("INVALID_CLIENT", "Unknown or inactive client.");

        var redirectUrl = SignedOutPage;
        string? uncheckedHost = null;
        if (!string.IsNullOrWhiteSpace(request.PostLogoutRedirectUri))
        {
            if (client is null)
                return Failure("INVALID_REQUEST", "post_logout_redirect_uri requires id_token_hint or client_id.");
            var registered = JsonSerializer.Deserialize<List<string>>(client.PostLogoutRedirectUrisJson) ?? [];
            if (!registered.Contains(request.PostLogoutRedirectUri, StringComparer.Ordinal))
                return Failure("INVALID_REQUEST", "post_logout_redirect_uri is not registered for this client.");
            redirectUrl = string.IsNullOrEmpty(request.State)
                ? request.PostLogoutRedirectUri
                : $"{request.PostLogoutRedirectUri}{(request.PostLogoutRedirectUri.Contains('?') ? '&' : '?')}state={Uri.EscapeDataString(request.State)}";
            if (client.ApplicationSystem.OrganizationId is { } owner)
                uncheckedHost = UncheckedDestinations.HostOf(client.ApplicationSystem, request.PostLogoutRedirectUri, await OrganizationDomains.VerifiedAsync(_db, owner, ct));
        }

        var organizationId = client?.ApplicationSystem.OrganizationId;
        Guid? hintUserId = Guid.TryParse(hint?.Subject, out var subject) ? subject : null;
        if (!await HasActiveSessionAsync(caller, ct))
        {
            if (organizationId is not null)
                await EndNamedSessionAsync(client!.Id, hintUserId, hint?.SessionId, ct);
            // Also with a good ID token: whoever has the application has some of their own to put in a link.
            return OperationResult<EndSessionResult>.Success(uncheckedHost is null
                ? new EndSessionResult { RedirectUrl = redirectUrl }
                : await AskAsync(isSignedOut: hintUserId is not null && hint?.SessionId is not null));
        }

        // The ID token must belong to the signed-in user and, when it names one, to this session;
        // otherwise a third party could sign the user out, so the user is asked first.
        var hintMatchesSession = hint is not null &&
            string.Equals(hint.Subject, caller.UserId!.Value.ToString(), StringComparison.OrdinalIgnoreCase) &&
            (hint.SessionId is null || hint.SessionId == caller.SessionId);
        if (hintMatchesSession && organizationId is null)
        {
            var ended = await _sessions.EndSessionAsync(caller.UserId!.Value, caller.SessionId!.Value, "rp_initiated_logout", ct);
            // Still open: the page asks, and its answer tries again, instead of saying that it closed.
            if (ended.ErrorCode != VersionedUpdates.ConflictCode)
                return OperationResult<EndSessionResult>.Success(new EndSessionResult { RedirectUrl = redirectUrl, SessionEnded = true });
        }

        if (hintMatchesSession && organizationId is not null)
            await _sessions.EndClientAsync(caller.UserId!.Value, [caller.SessionId!.Value], client!.Id, notify: false, ct);

        return OperationResult<EndSessionResult>.Success(await AskAsync(hintMatchesSession));

        async Task<EndSessionResult> AskAsync(bool isSignedOut)
        {
            var logoutId = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            var now = _clock.UtcNow;
            var pending = new PendingLogout(client?.ClientId, client?.DisplayName, client?.ApplicationSystem.Name, redirectUrl, HashBinding(caller.BrowserBinding), now,
                organizationId is null ? null : new ExternalLogout(
                    client!.Id, await _db.Organizations.Where(organization => organization.Id == organizationId).Select(organization => organization.Name).SingleAsync(ct),
                    isSignedOut, hintUserId, hint?.SessionId, uncheckedHost));
            await _transientState.SetAsync(PendingPrefix, logoutId, JsonSerializer.Serialize(pending), now.AddMinutes(PendingMinutes), ct);
            return new EndSessionResult { RedirectUrl = $"/logout?logout_id={logoutId}", LogoutId = logoutId };
        }
    }

    public async Task<OperationResult<EndSessionContext>> GetPendingAsync(string logoutId, string? browserBinding, CancellationToken ct = default)
    {
        var pending = await FindAsync(logoutId, browserBinding, ct);
        if (pending is null)
            return OperationResult<EndSessionContext>.Failure("INVALID_LOGOUT_REQUEST", "The sign-out request expired or was opened in another browser.");
        return OperationResult<EndSessionContext>.Success(new EndSessionContext
        {
            ClientDisplayName = pending.ClientDisplayName,
            ApplicationName = pending.ApplicationName,
            OrganizationName = pending.External?.OrganizationName,
            SignedOutOfApplication = pending.External?.IsSignedOut ?? false,
            UncheckedHost = pending.External?.UncheckedHost,
            ExpiresAt = pending.CreatedAt.AddMinutes(PendingMinutes)
        });
    }

    public async Task<OperationResult<EndSessionResult>> ConfirmAsync(string logoutId, EndSessionCaller caller, CancellationToken ct = default)
    {
        var pending = await FindAsync(logoutId, caller.BrowserBinding, ct);
        if (pending is null)
            return Failure("INVALID_LOGOUT_REQUEST", "The sign-out request expired or was opened in another browser.");
        return await AnswerAsync(logoutId, pending, async () =>
        {
            var isSignedIn = await HasActiveSessionAsync(caller, ct);
            // The session first: it tells every application, this one too, that it ended.
            var ended = isSignedIn ? await _sessions.EndSessionAsync(caller.UserId!.Value, caller.SessionId!.Value, "rp_initiated_logout", ct) : null;
            await SignOutOfApplicationAsync(pending, isSignedIn ? caller : null, ct);
            return ended?.ErrorCode == VersionedUpdates.ConflictCode
                ? Failure(ended.ErrorCode, ended.Message)
                : OperationResult<EndSessionResult>.Success(new EndSessionResult { RedirectUrl = pending.RedirectUrl, SessionEnded = ended?.IsSuccess ?? false });
        }, ct);
    }

    public async Task<OperationResult<EndSessionResult>> KeepAsync(string logoutId, EndSessionCaller caller, CancellationToken ct = default)
    {
        var pending = await FindAsync(logoutId, caller.BrowserBinding, ct);
        if (pending?.External is null)
            return Failure("INVALID_LOGOUT_REQUEST", "The sign-out request expired, was opened in another browser or has no such answer.");
        return await AnswerAsync(logoutId, pending, async () =>
        {
            await SignOutOfApplicationAsync(pending, await HasActiveSessionAsync(caller, ct) ? caller : null, ct);
            return OperationResult<EndSessionResult>.Success(new EndSessionResult { RedirectUrl = pending.RedirectUrl == SignedOutPage ? PortalPage : pending.RedirectUrl });
        }, ct);
    }

    /// <summary>Spends the request, which takes one answer. If the answer could not be carried out it may be given again, for as long as it could before.</summary>
    private async Task<OperationResult<EndSessionResult>> AnswerAsync(
        string logoutId, PendingLogout pending, Func<Task<OperationResult<EndSessionResult>>> work, CancellationToken ct)
    {
        if (await _transientState.TakeAsync(PendingPrefix, logoutId, ct) is not { } stored)
            return Failure("INVALID_LOGOUT_REQUEST", "The sign-out request expired or was already used.");

        var isDone = false;
        try
        {
            var result = await work();
            isDone = result.IsSuccess;
            return result;
        }
        finally
        {
            // Also when it was the browser that gave up waiting.
            if (!isDone)
                await _transientState.SetAsync(PendingPrefix, logoutId, stored, pending.CreatedAt.AddMinutes(PendingMinutes), CancellationToken.None);
        }
    }

    /// <summary>Whichever the answer, an organization's application that was not signed out yet is now.</summary>
    /// <param name="caller">Null if the browser has no session any more.</param>
    private async Task SignOutOfApplicationAsync(PendingLogout pending, EndSessionCaller? caller, CancellationToken ct)
    {
        if (pending.External is not { IsSignedOut: false } external)
            return;
        if (caller is null)
        {
            await EndNamedSessionAsync(external.OAuthClientId, external.HintUserId, external.HintSessionId, ct);
            return;
        }

        // The application may have entered with an earlier session of this same person: nobody else's is ended.
        var sessions = new[] { caller.SessionId, external.HintSessionId }.OfType<Guid>().Distinct().ToList();
        await _sessions.EndClientAsync(caller.UserId!.Value, sessions, external.OAuthClientId, notify: true, ct);
    }

    /// <summary>
    /// Without a session in the browser there is nobody to ask, and what the application's own ID token
    /// names is its own to end: it may be signed in for longer than the browser.
    /// </summary>
    private async Task EndNamedSessionAsync(Guid oauthClientId, Guid? userId, Guid? sessionId, CancellationToken ct)
    {
        if (userId is { } person && sessionId is { } named)
            await _sessions.EndClientAsync(person, [named], oauthClientId, notify: false, ct);
    }

    /// <summary>The request, if it is still pending and this browser made it.</summary>
    private async Task<PendingLogout?> FindAsync(string logoutId, string? browserBinding, CancellationToken ct) =>
        Read(await _transientState.GetAsync(PendingPrefix, logoutId, ct)) is { } pending && BindingMatches(pending.BindingHash, browserBinding) ? pending : null;

    private async Task<bool> HasActiveSessionAsync(EndSessionCaller caller, CancellationToken ct)
    {
        if (caller.UserId is not { } userId || caller.SessionId is not { } sessionId)
            return false;
        var now = _clock.UtcNow;
        return await _db.RefreshTokens.AsNoTracking().AnyAsync(
            token => token.Id == sessionId && token.UserId == userId && token.OAuthClientId == null && token.RevokedAt == null && token.ExpiresAt > now,
            ct);
    }

    private static PendingLogout? Read(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        try { return JsonSerializer.Deserialize<PendingLogout>(value); }
        catch (JsonException) { return null; }
    }

    private static string? HashBinding(string? binding) =>
        string.IsNullOrWhiteSpace(binding) ? null : Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(binding)));

    private static bool BindingMatches(string? storedHash, string? binding) =>
        storedHash is null ||
        (HashBinding(binding) is { } presented &&
         CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(storedHash), Encoding.UTF8.GetBytes(presented)));

    private static OperationResult<EndSessionResult> Failure(string code, string message) =>
        OperationResult<EndSessionResult>.Failure(code, message);

    private sealed record PendingLogout(
        string? ClientId,
        string? ClientDisplayName,
        string? ApplicationName,
        string RedirectUrl,
        string? BindingHash,
        DateTime CreatedAt,
        ExternalLogout? External);

    /// <param name="IsSignedOut">The ID token proved it, so the application was signed out when it asked.</param>
    /// <param name="HintUserId">The person that its ID token names, who may not be the one in the browser.</param>
    /// <param name="HintSessionId">The session that it names, which may not be the browser's.</param>
    private sealed record ExternalLogout(Guid OAuthClientId, string OrganizationName, bool IsSignedOut, Guid? HintUserId, Guid? HintSessionId, string? UncheckedHost);
}
