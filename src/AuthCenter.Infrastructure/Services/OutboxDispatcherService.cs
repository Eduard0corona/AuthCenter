using System.Diagnostics;
using System.Text.Json;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AuthCenter.Infrastructure.Services;

/// <summary>
/// Sends what the outbox holds in three loops that never wait for each other: the emails, the sign-out
/// notices of AuthCenter's own applications and those of the organizations, whose servers may not answer.
/// </summary>
public sealed class OutboxDispatcherService : BackgroundService
{
    private const int BatchSize = 20;
    private const int OrganizationsAtOnce = 4;
    private static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(2);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IDataProtector _protector;
    private readonly IHttpClientFactory _httpClients;
    private readonly ILogger<OutboxDispatcherService> _logger;

    public OutboxDispatcherService(
        IServiceScopeFactory scopeFactory,
        IDataProtectionProvider protectionProvider,
        IHttpClientFactory httpClients,
        ILogger<OutboxDispatcherService> logger)
    {
        _scopeFactory = scopeFactory;
        _protector = protectionProvider.CreateProtector("AuthCenter.Outbox.Email.v1");
        _httpClients = httpClients;
        _logger = logger;
    }

    /// <summary>What an organization may take of a cycle: after it no other notice of its own starts.</summary>
    internal TimeSpan OrganizationTurn { get; init; } = TimeSpan.FromSeconds(10);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(
        RepeatAsync(DispatchEmailsAsync, stoppingToken),
        RepeatAsync(DispatchInternalNoticesAsync, stoppingToken),
        RepeatAsync(DispatchOrganizationNoticesAsync, stoppingToken));

    /// <summary>One cycle of each loop.</summary>
    internal Task DispatchBatchAsync(CancellationToken ct) => Task.WhenAll(
        DispatchEmailsAsync(ct),
        DispatchInternalNoticesAsync(ct),
        DispatchOrganizationNoticesAsync(ct));

    private async Task RepeatAsync(Func<CancellationToken, Task> dispatchAsync, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(ct))
            await LogFailureAsync(dispatchAsync, ct);
    }

    /// <summary>A failure ends this cycle, or this organization's turn, and nothing else.</summary>
    private async Task LogFailureAsync(Func<CancellationToken, Task> dispatchAsync, CancellationToken ct)
    {
        try
        {
            await dispatchAsync(ct);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // The service is stopping.
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Outbox dispatch cycle failed");
        }
    }

    private Task DispatchEmailsAsync(CancellationToken ct) => DispatchAsync(OutboxEmailService.MessageType, null, ct);

    /// <summary>With them, the notices of organizations that an earlier version queued with this type.</summary>
    private Task DispatchInternalNoticesAsync(CancellationToken ct) => DispatchAsync(BackchannelLogoutQueue.MessageType, null, ct);

    /// <summary>
    /// Every organization with something to send has one turn in each cycle, so none keeps out the others
    /// however much it has pending. The order is drawn, so that a restart does not favour the same ones.
    /// </summary>
    private async Task DispatchOrganizationNoticesAsync(CancellationToken ct)
    {
        string[] organizations;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
            if (!db.Database.IsRelational())
                return;
            await GiveUpLateNoticesAsync(db, ct);
            organizations = await Due(db, DateTime.UtcNow)
                .Where(message => message.Type.StartsWith(BackchannelLogoutQueue.OrganizationMessageTypePrefix))
                .Select(message => message.Type)
                .Distinct()
                .ToArrayAsync(ct);
        }

        Random.Shared.Shuffle(organizations);
        await Parallel.ForEachAsync(
            organizations,
            new ParallelOptions { MaxDegreeOfParallelism = OrganizationsAtOnce, CancellationToken = ct },
            async (organization, token) => await LogFailureAsync(turn => DispatchAsync(organization, OrganizationTurn, turn), token));
    }

    private async Task GiveUpLateNoticesAsync(AuthCenterDbContext db, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var givenUp = await db.OutboxMessages
            .Where(message => message.ProcessedAt == null &&
                message.Type.StartsWith(BackchannelLogoutQueue.OrganizationMessageTypePrefix) &&
                message.CreatedAt < now - BackchannelLogoutQueue.OrganizationNoticeLifetime)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(message => message.ProcessedAt, now)
                .SetProperty(message => message.LastError, message => message.LastError ?? "Given up 12 hours after it was created."), ct);
        if (givenUp > 0)
            _logger.LogWarning("Gave up {Count} sign-out notices of organizations that were not delivered in time", givenUp);
    }

    /// <summary>Sends the messages of one type that are due, one after the other, until its turn ends if it has one.</summary>
    private async Task DispatchAsync(string type, TimeSpan? turn, CancellationToken ct)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
        if (!db.Database.IsRelational())
            return;

        var started = Stopwatch.GetTimestamp();
        // By the time they are due, and not by their age: what failed goes behind what has not been tried.
        var ids = await Due(db, DateTime.UtcNow)
            .Where(message => message.Type == type)
            .OrderBy(message => message.NextAttemptAt)
            .Select(message => message.Id)
            .Take(BatchSize)
            .ToListAsync(ct);
        foreach (var id in ids)
        {
            if (Stopwatch.GetElapsedTime(started) >= turn)
                return;
            if (await ClaimAsync(db, id, ct) is { } message)
                await SendAsync(scope.ServiceProvider, db, message, ct);
        }
    }

    private static IQueryable<OutboxMessage> Due(AuthCenterDbContext db, DateTime now) => db.OutboxMessages
        .Where(message => message.ProcessedAt == null && message.NextAttemptAt <= now && (message.LockedUntil == null || message.LockedUntil < now));

    /// <summary>
    /// Takes the message for this instance, unless another one has it or has tried it since it was listed.
    /// The lock counts from now: those before it in the batch may have taken minutes.
    /// </summary>
    private static async Task<OutboxMessage?> ClaimAsync(AuthCenterDbContext db, Guid id, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var claimed = await Due(db, now)
            .Where(message => message.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(message => message.LockedUntil, now + LockDuration), ct);
        return claimed == 1 ? await db.OutboxMessages.SingleAsync(message => message.Id == id, ct) : null;
    }

    private async Task SendAsync(IServiceProvider services, AuthCenterDbContext db, OutboxMessage message, CancellationToken ct)
    {
        var isEmail = message.Type == OutboxEmailService.MessageType;
        try
        {
            if (isEmail)
                await SendEmailAsync(services, message, ct);
            else
                await DeliverBackchannelLogoutAsync(services, db, message, ct);
            message.ProcessedAt = DateTime.UtcNow;
            message.LockedUntil = null;
            message.LastError = null;
        }
        // Only stopping the service cancels a delivery. A timeout is a cancellation too, and a failed attempt.
        catch (Exception exception) when (!ct.IsCancellationRequested)
        {
            message.AttemptCount++;
            message.LockedUntil = null;
            message.NextAttemptAt = DateTime.UtcNow.AddMinutes(Math.Min(60, Math.Pow(2, Math.Min(message.AttemptCount, 5))));
            message.LastError = exception.Message.Length <= 2000 ? exception.Message : exception.Message[..2000];
            // A logout notification loses its purpose after a few hours of retries.
            if (!isEmail && message.AttemptCount >= BackchannelLogoutQueue.MaximumAttempts)
                message.ProcessedAt = DateTime.UtcNow;
            _logger.LogError(exception, "Failed to dispatch outbox message {OutboxMessageId}", message.Id);
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Posts an OpenID Connect back-channel logout token to the client's current registration. The
    /// token is minted now, so a retry is never rejected as expired by the client.
    /// </summary>
    private async Task DeliverBackchannelLogoutAsync(IServiceProvider services, AuthCenterDbContext db, OutboxMessage message, CancellationToken ct)
    {
        var payload = services.GetRequiredService<BackchannelLogoutQueue>().Read(message);
        var client = await db.OAuthClients.AsNoTracking().Include(item => item.ApplicationSystem).FirstOrDefaultAsync(item => item.ClientId == payload.ClientId, ct);
        if (client is null || !client.IsActive || string.IsNullOrWhiteSpace(client.BackchannelLogoutUri))
            return;

        var logoutToken = services.GetRequiredService<AuthCenter.Application.Interfaces.ITokenService>()
            .GenerateLogoutToken(client.ClientId, payload.UserId, payload.EndedSessionId);
        using var request = new HttpRequestMessage(HttpMethod.Post, client.BackchannelLogoutUri)
        {
            Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("logout_token", logoutToken)])
        };
        var httpClient = client.ApplicationSystem.OrganizationId is null ? BackchannelLogoutQueue.HttpClientName : BackchannelLogoutQueue.OrganizationHttpClientName;
        using var response = await _httpClients.CreateClient(httpClient).SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Back-channel logout to client '{client.ClientId}' returned HTTP {(int)response.StatusCode}.");
    }

    private Task SendEmailAsync(IServiceProvider services, OutboxMessage message, CancellationToken ct)
    {
        var payload = JsonSerializer.Deserialize<OutboxEmailService.EmailPayload>(_protector.Unprotect(message.ProtectedPayload))
            ?? throw new InvalidOperationException("Outbox email payload is empty.");
        var sender = services.GetRequiredService<SmtpEmailService>();
        var name = payload.ToName ?? string.Empty;
        return payload.Kind switch
        {
            "password-reset" when payload.PasswordReason is { } reason =>
                sender.SendPasswordResetAsync(payload.ToEmail, payload.ApplicationName ?? "AuthCenter", payload.Secret, payload.ActionUrl ?? string.Empty, reason, ct),
            "password-reset" => sender.SendPasswordResetAsync(payload.ToEmail, name, payload.Secret, payload.ActionUrl, ct),
            "email-confirmation" => sender.SendEmailConfirmationAsync(payload.ToEmail, name, payload.Secret, payload.ActionUrl, ct),
            "invitation" => sender.SendInvitationAsync(payload.ToEmail, name, payload.ApplicationName ?? string.Empty, payload.Secret, payload.ActionUrl, ct),
            "email-change" => sender.SendEmailChangeConfirmationAsync(payload.ToEmail, name, payload.Secret, payload.ActionUrl, ct),
            "magic-link" => sender.SendMagicLinkAsync(payload.ToEmail, name, payload.Secret, payload.ActionUrl, payload.Lifetime, ct),
            "mfa-otp" => sender.SendMfaEmailOtpAsync(payload.ToEmail, name, payload.Secret, payload.Lifetime, ct),
            "security-notice" => sender.SendSecurityNoticeAsync(payload.ToEmail, name, payload.ApplicationName ?? "Aviso de seguridad", payload.Secret, ct),
            "notification" => sender.SendNotificationAsync(payload.ToEmail, payload.ToName, payload.ApplicationName ?? "AuthCenter", payload.Secret, payload.ActionUrl ?? string.Empty, payload.ActionLabel ?? "Open AuthCenter", payload.Language, ct),
            _ => throw new InvalidOperationException($"Unsupported outbox email kind '{payload.Kind}'.")
        };
    }
}
