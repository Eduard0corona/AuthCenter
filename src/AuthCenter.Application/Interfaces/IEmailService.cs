using AuthCenter.Application.Models;

namespace AuthCenter.Application.Interfaces;

/// <summary>The emails of an account are in Spanish, as its pages are, and say how long what they carry lasts.</summary>
public interface IEmailService
{
    Task SendPasswordResetAsync(string toEmail, string toName, string resetToken, string? callbackBaseUrl, CancellationToken ct = default);

    /// <summary>
    /// The same link for whoever did not ask to replace a password, saying why it comes. It greets nobody: the
    /// name of the account may have been written by somebody else.
    /// </summary>
    Task SendPasswordResetAsync(string toEmail, string applicationName, string resetToken, string callbackBaseUrl, PasswordEmailReason reason, CancellationToken ct = default);

    Task SendEmailConfirmationAsync(string toEmail, string toName, string token, string? callbackBaseUrl, CancellationToken ct = default);
    Task SendInvitationAsync(string toEmail, string toName, string applicationName, string token, string? callbackBaseUrl, CancellationToken ct = default);
    Task SendEmailChangeConfirmationAsync(string toEmail, string toName, string token, string? callbackBaseUrl, CancellationToken ct = default);

    /// <param name="lifetime">Null if it is not known, as in what an earlier version queued.</param>
    Task SendMagicLinkAsync(string toEmail, string toName, string token, string? callbackBaseUrl, TimeSpan? lifetime, CancellationToken ct = default);

    /// <inheritdoc cref="SendMagicLinkAsync"/>
    Task SendMfaEmailOtpAsync(string toEmail, string toName, string code, TimeSpan? lifetime, CancellationToken ct = default);

    /// <summary>
    /// Tells the user about a security-relevant change to their account (no links, no secrets). The subject and
    /// the detail are in Spanish; what to do if it was not them is added to every one.
    /// </summary>
    Task SendSecurityNoticeAsync(string toEmail, string toName, string subject, string detail, CancellationToken ct = default);

    /// <summary>Tells the user something that waits for them (an access request to decide, a review) with a link to act on it.</summary>
    Task SendNotificationAsync(string toEmail, string toName, string subject, string detail, string actionUrl, string actionLabel, CancellationToken ct = default) =>
        SendNotificationAsync(toEmail, toName, subject, detail, actionUrl, actionLabel, EmailLanguage.English, ct);

    /// <summary>The same, with the greeting and the footer in the language the caller wrote the rest in.</summary>
    /// <param name="toName">Null to greet nobody by name, when AuthCenter does not know them or must not show that it does.</param>
    Task SendNotificationAsync(string toEmail, string? toName, string subject, string detail, string actionUrl, string actionLabel, EmailLanguage language, CancellationToken ct = default);
}
