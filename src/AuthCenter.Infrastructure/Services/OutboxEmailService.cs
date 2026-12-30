using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;

namespace AuthCenter.Infrastructure.Services;

public sealed class OutboxEmailService : IEmailService
{
    internal const string MessageType = "email.v1";
    private readonly AuthCenterDbContext _db;
    private readonly IDataProtector _protector;

    public OutboxEmailService(AuthCenterDbContext db, IDataProtectionProvider protectionProvider)
    {
        _db = db;
        _protector = protectionProvider.CreateProtector("AuthCenter.Outbox.Email.v1");
    }

    public Task SendPasswordResetAsync(string toEmail, string toName, string resetToken, string? callbackBaseUrl, CancellationToken ct = default) =>
        EnqueueAsync(new EmailPayload("password-reset", toEmail, toName, resetToken, callbackBaseUrl, null), ct);

    public Task SendPasswordResetAsync(string toEmail, string applicationName, string resetToken, string callbackBaseUrl, PasswordEmailReason reason, CancellationToken ct = default) =>
        EnqueueAsync(new EmailPayload("password-reset", toEmail, null, resetToken, callbackBaseUrl, applicationName, Language: EmailLanguage.Spanish, PasswordReason: reason), ct);

    public Task SendEmailConfirmationAsync(string toEmail, string toName, string token, string? callbackBaseUrl, CancellationToken ct = default) =>
        EnqueueAsync(new EmailPayload("email-confirmation", toEmail, toName, token, callbackBaseUrl, null), ct);

    public Task SendInvitationAsync(string toEmail, string toName, string applicationName, string token, string? callbackBaseUrl, CancellationToken ct = default) =>
        EnqueueAsync(new EmailPayload("invitation", toEmail, toName, token, callbackBaseUrl, applicationName), ct);

    public Task SendEmailChangeConfirmationAsync(string toEmail, string toName, string token, string? callbackBaseUrl, CancellationToken ct = default) =>
        EnqueueAsync(new EmailPayload("email-change", toEmail, toName, token, callbackBaseUrl, null), ct);

    public Task SendMagicLinkAsync(string toEmail, string toName, string token, string? callbackBaseUrl, TimeSpan? lifetime, CancellationToken ct = default) =>
        EnqueueAsync(new EmailPayload("magic-link", toEmail, toName, token, callbackBaseUrl, null, Lifetime: lifetime), ct);

    public Task SendMfaEmailOtpAsync(string toEmail, string toName, string code, TimeSpan? lifetime, CancellationToken ct = default) =>
        EnqueueAsync(new EmailPayload("mfa-otp", toEmail, toName, code, null, null, Lifetime: lifetime), ct);

    // The subject travels in ApplicationName and the detail in Secret, keeping the payload shape stable.
    public Task SendSecurityNoticeAsync(string toEmail, string toName, string subject, string detail, CancellationToken ct = default) =>
        EnqueueAsync(new EmailPayload("security-notice", toEmail, toName, detail, null, subject), ct);

    public Task SendNotificationAsync(string toEmail, string? toName, string subject, string detail, string actionUrl, string actionLabel, EmailLanguage language, CancellationToken ct = default) =>
        EnqueueAsync(new EmailPayload("notification", toEmail, toName, detail, actionUrl, subject, actionLabel, language), ct);

    private async Task EnqueueAsync(EmailPayload payload, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        _db.OutboxMessages.Add(new OutboxMessage
        {
            Id = Guid.NewGuid(),
            Type = MessageType,
            ProtectedPayload = _protector.Protect(JsonSerializer.Serialize(payload)),
            CreatedAt = now,
            NextAttemptAt = now
        });
        await _db.SaveChangesAsync(ct);
    }

    internal sealed record EmailPayload(
        string Kind,
        string ToEmail,
        // A notification, and what is said to whoever may not have written it, have none.
        string? ToName,
        string Secret,
        string? ActionUrl,
        string? ApplicationName,
        string? ActionLabel = null,
        // Notifications queued before it existed have none, and are in English.
        EmailLanguage Language = EmailLanguage.English,
        // Whoever asked to replace their password has none.
        PasswordEmailReason? PasswordReason = null,
        // Only of a link or a code to sign in; those queued before it existed have none.
        TimeSpan? Lifetime = null);
}
