using System.Security.Cryptography;
using System.Text;
using System.Diagnostics;
using AuthCenter.Application.Telemetry;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AuthCenter.Infrastructure.Services;

public sealed class EventHookDispatcherService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes; private readonly IHttpClientFactory _clients; private readonly IDataProtector _protector; private readonly ILogger<EventHookDispatcherService> _logger;
    public EventHookDispatcherService(IServiceScopeFactory scopes, IHttpClientFactory clients, IDataProtectionProvider protection, ILogger<EventHookDispatcherService> logger) { _scopes = scopes; _clients = clients; _protector = protection.CreateProtector("AuthCenter.EventHookSecrets.v1"); _logger = logger; }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) { using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5)); while (await timer.WaitForNextTickAsync(stoppingToken)) try { await DispatchBatchAsync(stoppingToken); } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; } catch (Exception ex) { _logger.LogError(ex, "Event hook dispatch cycle failed"); } }
    internal async Task DispatchBatchAsync(CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope(); var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>(); if (!db.Database.IsRelational()) return; var now = DateTime.UtcNow;
        var ids = await db.EventHookDeliveries.AsNoTracking().Where(x => x.DeliveredAt == null && x.DeadLetteredAt == null && x.NextAttemptAt <= now && (x.LockedUntil == null || x.LockedUntil < now)).OrderBy(x => x.NextAttemptAt).Select(x => x.Id).Take(20).ToListAsync(ct);
        foreach (var id in ids)
        {
            now = DateTime.UtcNow; // Each delivery is locked from its own claim: the ones before it may have taken their whole time.
            var claimed = await db.EventHookDeliveries.Where(x => x.Id == id && x.DeliveredAt == null && x.DeadLetteredAt == null && x.NextAttemptAt <= now && (x.LockedUntil == null || x.LockedUntil < now)).ExecuteUpdateAsync(s => s.SetProperty(x => x.LockedUntil, now.AddMinutes(2)), ct); if (claimed != 1) continue;
            var delivery = await db.EventHookDeliveries.Include(x => x.EventHook).SingleAsync(x => x.Id == id, ct);
            using var activity = PlatformTelemetry.ActivitySource.StartActivity("event_hook.deliver", ActivityKind.Producer);
            var started = Stopwatch.GetTimestamp();
            var outcome = "delivered";
            try
            {
                if (!delivery.EventHook.IsActive || !delivery.EventHook.IsVerified) throw new InvalidOperationException("Event hook is inactive or unverified.");
                if (!await OutboundUrlSafety.IsPublicHttpsAsync(delivery.EventHook.Url, ct)) throw new InvalidOperationException("Event hook URL is not a public HTTPS destination.");
                var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
                var signature = SignatureHeader(delivery.EventHook, _protector, timestamp, delivery.PayloadJson, DateTime.UtcNow);
                using var request = new HttpRequestMessage(HttpMethod.Post, delivery.EventHook.Url) { Content = new StringContent(delivery.PayloadJson, Encoding.UTF8, "application/json") }; request.Headers.Add("X-AuthCenter-Event-Id", delivery.EventId.ToString()); request.Headers.Add("X-AuthCenter-Idempotency-Key", delivery.EventId.ToString()); request.Headers.Add("X-AuthCenter-Timestamp", timestamp); request.Headers.Add("X-AuthCenter-Signature", signature);
                using var response = await _clients.CreateClient("EventHooks").SendAsync(request, ct); if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Event hook returned HTTP {(int)response.StatusCode}."); delivery.DeliveredAt = DateTime.UtcNow; delivery.LockedUntil = null; delivery.LastError = null;
            }
            // Only stopping the service cancels a delivery. A timeout is a cancellation too, and a failed attempt.
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                delivery.AttemptCount++; delivery.LockedUntil = null; delivery.LastError = ex.Message.Length <= 2000 ? ex.Message : ex.Message[..2000]; if (delivery.AttemptCount >= 10) { delivery.DeadLetteredAt = DateTime.UtcNow; delivery.LastReplayIdempotencyKey = null; } else delivery.NextAttemptAt = DateTime.UtcNow.AddMinutes(Math.Min(60, Math.Pow(2, Math.Min(delivery.AttemptCount, 5)))); outcome = delivery.DeadLetteredAt.HasValue ? "dead_letter" : "retry"; activity?.SetStatus(ActivityStatusCode.Error, outcome); _logger.LogWarning(ex, "Event hook delivery {DeliveryId} failed on attempt {Attempt}", id, delivery.AttemptCount);
            }
            await db.SaveChangesAsync(ct);
            PlatformTelemetry.EventHookCompleted(outcome, delivery.AttemptCount, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    /// <summary>
    /// <c>v1=</c> HMAC-SHA256 signatures of <c>{timestamp}.{payload}</c>. After a rotation there is one
    /// per secret until the previous one expires (receivers accept any matching value), so rotating
    /// needs no downtime.
    /// </summary>
    internal static string SignatureHeader(Domain.Entities.EventHook hook, IDataProtector protector, string timestamp, string payload, DateTime now)
    {
        var secrets = new List<string> { hook.ProtectedSecret };
        if (hook.PreviousProtectedSecret is { } previous && hook.PreviousSecretExpiresAt > now)
            secrets.Add(previous);
        return string.Join(",", secrets.Select(protectedSecret => "v1=" + Sign(protector.Unprotect(protectedSecret), timestamp, payload)));
    }

    internal static string Sign(string secret, string timestamp, string payload) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}.{payload}"))).ToLowerInvariant();
}
