using System.Net;
using System.Net.Mail;
using System.Text.Encodings.Web;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Infrastructure.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services;

public class SmtpEmailService : IEmailService
{
    private readonly EmailSettings _settings;
    private readonly int _magicLinkMinutes;
    private readonly ILogger<SmtpEmailService> _logger;

    public SmtpEmailService(IOptions<EmailSettings> settings, IOptions<JwtSettings> jwtSettings, ILogger<SmtpEmailService> logger)
    {
        _settings = settings.Value;
        _magicLinkMinutes = jwtSettings.Value.MagicLinkTokenMinutes;
        _logger = logger;
    }

    public async Task SendPasswordResetAsync(string toEmail, string toName, string resetToken, string? callbackBaseUrl, CancellationToken ct = default)
    {
        var link = BuildTokenLink(callbackBaseUrl, toEmail, resetToken);
        var body = BuildActionEmailBody(toName, "Reset password", "Reset password", link);
        await SendAsync(toEmail, toName, "Reset password - AuthCenter", body, "Password reset", ct);
    }

    public Task SendPasswordResetAsync(string toEmail, string applicationName, string resetToken, string callbackBaseUrl, PasswordEmailReason reason, CancellationToken ct = default)
    {
        const string unasked = "El enlace de este mensaje vale 24 horas. Si no pediste nada, ignóralo: no cambia nada.";
        var (subject, label, details) = reason switch
        {
            PasswordEmailReason.SignInLinkRequested => ("Elige una contraseña para confirmar tu correo", "Elegir contraseña", new[]
            {
                $"Pediste un enlace para entrar en {applicationName}. Ya había una cuenta de AuthCenter con este correo, pero nadie lo había confirmado.",
                $"Elige una contraseña nueva y la cuenta será sólo tuya: si tenía otra, dejará de servir. Después vuelve a {applicationName} y pide otra vez el enlace para entrar.",
                unasked
            }),
            PasswordEmailReason.ConfirmationRequested => ("Elige una contraseña para confirmar tu correo", "Elegir contraseña", new[]
            {
                $"Pediste desde {applicationName} otro mensaje para confirmar tu correo.",
                "Elige una contraseña, la que ya escribiste u otra: así tu correo queda confirmado y la cuenta es sólo tuya, aunque alguien la hubiera creado antes con él.",
                unasked
            }),
            _ => ("Crea la contraseña de tu cuenta", "Crear contraseña", new[]
            {
                $"Pediste desde {applicationName} una contraseña para tu cuenta de AuthCenter, que todavía no tiene ninguna.",
                "El enlace de este mensaje vale 24 horas. Si no pediste nada, ignóralo: tu cuenta sigue igual."
            })
        };
        return SendNotificationAsync(toEmail, null, subject, details, BuildTokenLink(callbackBaseUrl, toEmail, resetToken), label, EmailLanguage.Spanish, "Password reset", ct);
    }

    public async Task SendEmailConfirmationAsync(string toEmail, string toName, string token, string? callbackBaseUrl, CancellationToken ct = default)
    {
        var link = BuildTokenLink(callbackBaseUrl, toEmail, token);
        var body = BuildActionEmailBody(toName, "Confirm your email", "Confirm email", link);
        await SendAsync(toEmail, toName, "Confirm email - AuthCenter", body, "Email confirmation", ct);
    }

    public async Task SendInvitationAsync(string toEmail, string toName, string applicationName, string token, string? callbackBaseUrl, CancellationToken ct = default)
    {
        var link = BuildTokenLink(callbackBaseUrl, toEmail, token);
        var body = BuildActionEmailBody(toName, $"You were invited to {applicationName}", "Accept invitation", link);
        await SendAsync(toEmail, toName, $"Invitation to {applicationName} - AuthCenter", body, "Invitation", ct);
    }

    public async Task SendEmailChangeConfirmationAsync(string toEmail, string toName, string token, string? callbackBaseUrl, CancellationToken ct = default)
    {
        var link = BuildTokenLink(callbackBaseUrl, toEmail, token);
        var body = BuildActionEmailBody(toName, "Confirm your new email address", "Confirm email change", link);
        await SendAsync(toEmail, toName, "Confirm email change - AuthCenter", body, "Email change confirmation", ct);
    }

    public async Task SendMagicLinkAsync(string toEmail, string toName, string token, string? callbackBaseUrl, CancellationToken ct = default)
    {
        var link = BuildTokenLink(callbackBaseUrl, toEmail, token);
        var safeLink = HtmlEncoder.Default.Encode(link);
        var (greeting, footer) = FixedText(EmailLanguage.Spanish);
        var lifetime = _magicLinkMinutes == 1 ? "1 minuto" : $"{_magicLinkMinutes} minutos";
        // The sign-in continues in the browser that asked for the link (see the hosted login).
        var body = $"""
        <html><body style="font-family:sans-serif;max-width:600px;margin:auto">
          <h2>Tu enlace para entrar</h2>
          <p>{greeting} <strong>{HtmlEncoder.Default.Encode(toName)}</strong>,</p>
          <p>Usa este enlace para entrar sin contraseña. Ábrelo en el mismo navegador donde lo pediste.</p>
          <p>El enlace vence en {lifetime} y sólo funciona una vez.</p>
          <p><a href="{safeLink}" style="background:#0066cc;color:white;padding:12px 20px;border-radius:4px;text-decoration:none">
            Entrar
          </a></p>
          <p>Si el botón no funciona, copia y pega esta dirección en tu navegador:</p>
          <p style="word-break:break-all;font-size:13px;color:#555">{safeLink}</p>
          <p>Si no fuiste tú, ignora este mensaje; nadie podrá entrar a tu cuenta sin este enlace.</p>
          <hr/><p style="color:#888;font-size:12px">{footer}</p>
        </body></html>
        """;
        await SendAsync(toEmail, toName, "Tu enlace para entrar - AuthCenter", body, "Magic link", ct);
    }

    public async Task SendMfaEmailOtpAsync(string toEmail, string toName, string code, CancellationToken ct = default)
    {
        var safeName = HtmlEncoder.Default.Encode(toName);
        var safeCode = HtmlEncoder.Default.Encode(code);
        var body = $"""
        <html><body style="font-family:sans-serif;max-width:600px;margin:auto">
          <h2>Your sign-in code</h2>
          <p>Hello <strong>{safeName}</strong>,</p>
          <p>Your one-time sign-in code (valid for a few minutes):</p>
          <p style="font-size:36px;letter-spacing:10px;font-weight:bold;font-family:monospace;color:#0066cc">{safeCode}</p>
          <p>If you didn't request this code, ignore this email.</p>
          <hr/><p style="color:#888;font-size:12px">AuthCenter - centralized identity service</p>
        </body></html>
        """;

        await SendAsync(toEmail, toName, "Your sign-in code - AuthCenter", body, "MFA Email OTP", ct);
    }

    public async Task SendSecurityNoticeAsync(string toEmail, string toName, string subject, string detail, CancellationToken ct = default)
    {
        var encoder = HtmlEncoder.Default;
        var body = $"""
        <html><body style="font-family:sans-serif;max-width:600px;margin:auto">
          <h2>{encoder.Encode(subject)}</h2>
          <p>Hello <strong>{encoder.Encode(toName)}</strong>,</p>
          <p>{encoder.Encode(detail)}</p>
          <p>If this was not you, sign in to your account portal, review your sessions and factors, and contact support.</p>
          <hr/><p style="color:#888;font-size:12px">AuthCenter - centralized identity service</p>
        </body></html>
        """;
        await SendAsync(toEmail, toName, $"{subject} - AuthCenter", body, "Security notice", ct);
    }

    public Task SendNotificationAsync(string toEmail, string? toName, string subject, string detail, string actionUrl, string actionLabel, EmailLanguage language, CancellationToken ct = default) =>
        SendNotificationAsync(toEmail, toName, subject, [detail], actionUrl, actionLabel, language, "Access governance", ct);

    /// <param name="details">Its paragraphs.</param>
    private async Task SendNotificationAsync(
        string toEmail, string? toName, string subject, string[] details, string actionUrl, string actionLabel, EmailLanguage language, string purpose, CancellationToken ct)
    {
        var encoder = HtmlEncoder.Default;
        var (greeting, footer) = FixedText(language);
        var name = toName is null ? "" : $" <strong>{encoder.Encode(toName)}</strong>";
        var safeLink = encoder.Encode(actionUrl);
        var paragraphs = string.Join("\n  ", details.Select(detail => $"<p>{encoder.Encode(detail)}</p>"));
        var body = $"""
        <html><body style="font-family:sans-serif;max-width:600px;margin:auto">
          <h2>{encoder.Encode(subject)}</h2>
          <p>{greeting}{name},</p>
          {paragraphs}
          <p><a href="{safeLink}" style="background:#0066cc;color:white;padding:12px 20px;border-radius:4px;text-decoration:none">
            {encoder.Encode(actionLabel)}
          </a></p>
          <p style="word-break:break-all;font-size:13px;color:#555">{safeLink}</p>
          <hr/><p style="color:#888;font-size:12px">{footer}</p>
        </body></html>
        """;
        await SendAsync(toEmail, toName, $"{subject} - AuthCenter", body, purpose, ct);
    }

    /// <summary>What the template says by itself, already safe as HTML.</summary>
    private static (string Greeting, string Footer) FixedText(EmailLanguage language) => language switch
    {
        EmailLanguage.Spanish => ("Hola", "AuthCenter - servicio centralizado de identidad"),
        _ => ("Hello", "AuthCenter - centralized identity service")
    };

    private async Task SendAsync(
        string toEmail,
        string? toName,
        string subject,
        string body,
        string purpose,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_settings.DevelopmentPickupDirectory))
        {
            // Development and tests only (enforced at startup): the message becomes a JSON file.
            Directory.CreateDirectory(_settings.DevelopmentPickupDirectory);
            var file = Path.Combine(_settings.DevelopmentPickupDirectory, $"{DateTime.UtcNow:yyyyMMddHHmmssfffffff}-{Guid.NewGuid():N}.json");
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new { to = toEmail, subject, purpose, html = body }), ct);
            return;
        }

        if (string.IsNullOrWhiteSpace(_settings.Host))
        {
            _logger.LogWarning(
                "Email SMTP not configured. {Purpose} email for {Email} was not sent.",
                purpose, toEmail);
            throw new InvalidOperationException("Email SMTP is not configured.");
        }

        using var message = new MailMessage
        {
            From = new MailAddress(_settings.FromAddress, _settings.FromName),
            Subject = subject,
            Body = body,
            IsBodyHtml = true
        };
        message.To.Add(new MailAddress(toEmail, toName));

        using var client = new SmtpClient(_settings.Host, _settings.Port)
        {
            EnableSsl = _settings.EnableSsl,
            Credentials = new NetworkCredential(_settings.UserName, _settings.Password),
            DeliveryMethod = SmtpDeliveryMethod.Network
        };

        try
        {
            await client.SendMailAsync(message, ct);
            _logger.LogInformation("{Purpose} email sent to {Email}", purpose, toEmail);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to send {Purpose} email to {Email}", purpose, toEmail);
            throw;
        }
    }

    private static string BuildTokenLink(string? callbackBaseUrl, string email, string token)
    {
        if (string.IsNullOrWhiteSpace(callbackBaseUrl))
            return $"token={Uri.EscapeDataString(token)}&email={Uri.EscapeDataString(email)}";

        var sep = callbackBaseUrl.Contains('?') ? "&" : "?";
        return $"{callbackBaseUrl}{sep}token={Uri.EscapeDataString(token)}&email={Uri.EscapeDataString(email)}";
    }

    private static string BuildActionEmailBody(string name, string title, string button, string link)
    {
        var encoder = HtmlEncoder.Default;
        var safeName = encoder.Encode(name);
        var safeTitle = encoder.Encode(title);
        var safeButton = encoder.Encode(button);
        var safeLink = encoder.Encode(link);

        return $"""
        <html><body style="font-family:sans-serif;max-width:600px;margin:auto">
          <h2>{safeTitle}</h2>
          <p>Hello <strong>{safeName}</strong>,</p>
          <p>Use the following link to continue (valid for 24 hours):</p>
          <p><a href="{safeLink}" style="background:#0066cc;color:white;padding:12px 20px;border-radius:4px;text-decoration:none">
            {safeButton}
          </a></p>
          <p>If the button doesn't work, copy and paste this URL into your browser:</p>
          <p style="word-break:break-all;font-size:13px;color:#555">{safeLink}</p>
          <hr/><p style="color:#888;font-size:12px">AuthCenter - centralized identity service</p>
        </body></html>
        """;
    }
}
