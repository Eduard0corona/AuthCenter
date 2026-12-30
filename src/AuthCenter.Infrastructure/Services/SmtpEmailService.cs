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
    private readonly ILogger<SmtpEmailService> _logger;

    public SmtpEmailService(IOptions<EmailSettings> settings, ILogger<SmtpEmailService> logger)
    {
        _settings = settings.Value;
        _logger = logger;
    }

    public Task SendPasswordResetAsync(string toEmail, string toName, string resetToken, string? callbackBaseUrl, CancellationToken ct = default) =>
        SendNotificationAsync(toEmail, toName, "Cambia tu contraseña",
            ["Pediste cambiar la contraseña de tu cuenta de AuthCenter.", "El enlace vale 24 horas. Si no pediste nada, ignora este mensaje: tu contraseña sigue igual."],
            BuildTokenLink(callbackBaseUrl, toEmail, resetToken), "Cambiar contraseña", EmailLanguage.Spanish, "Password reset", ct);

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

    public Task SendEmailConfirmationAsync(string toEmail, string toName, string token, string? callbackBaseUrl, CancellationToken ct = default) =>
        SendNotificationAsync(toEmail, toName, "Confirma tu correo",
            ["Confirma que este correo es tuyo para usarlo en tu cuenta de AuthCenter.", "El enlace vale 24 horas. Si no creaste ninguna cuenta, ignora este mensaje."],
            BuildTokenLink(callbackBaseUrl, toEmail, token), "Confirmar correo", EmailLanguage.Spanish, "Email confirmation", ct);

    public Task SendInvitationAsync(string toEmail, string toName, string applicationName, string token, string? callbackBaseUrl, CancellationToken ct = default) =>
        SendNotificationAsync(toEmail, toName, $"Te invitaron a {applicationName}",
            [$"Te invitaron a usar {applicationName} con tu cuenta de AuthCenter.", "El enlace vale 24 horas. Si no esperabas la invitación, ignora este mensaje."],
            BuildTokenLink(callbackBaseUrl, toEmail, token), "Aceptar la invitación", EmailLanguage.Spanish, "Invitation", ct);

    public Task SendEmailChangeConfirmationAsync(string toEmail, string toName, string token, string? callbackBaseUrl, CancellationToken ct = default) =>
        SendNotificationAsync(toEmail, toName, "Confirma tu correo nuevo",
            ["Pediste usar este correo en tu cuenta de AuthCenter. Hasta que lo confirmes, la cuenta sigue con el de antes.", "El enlace vale 24 horas. Si no pediste nada, ignora este mensaje."],
            BuildTokenLink(callbackBaseUrl, toEmail, token), "Confirmar correo nuevo", EmailLanguage.Spanish, "Email change confirmation", ct);

    public Task SendMagicLinkAsync(string toEmail, string toName, string token, string? callbackBaseUrl, TimeSpan? lifetime, CancellationToken ct = default) =>
        SendNotificationAsync(toEmail, toName, "Tu enlace para entrar",
            ["Usa este enlace para entrar en tu cuenta.", $"El enlace vale {Minutes(lifetime)} y sirve una sola vez. Si no lo pediste, ignora este mensaje y no se lo pases a nadie."],
            BuildTokenLink(callbackBaseUrl, toEmail, token), "Entrar", EmailLanguage.Spanish, "Magic link", ct);

    public Task SendMfaEmailOtpAsync(string toEmail, string toName, string code, TimeSpan? lifetime, CancellationToken ct = default)
    {
        // A code to sign in ends with the sign-in, which began before it was asked for.
        var body = BuildBody("Tu código para entrar", toName, $"""
              <p>Escribe este código en la página que te lo pidió:</p>
              <p style="font-size:36px;letter-spacing:10px;font-weight:bold;font-family:monospace;color:#0066cc">{HtmlEncoder.Default.Encode(code)}</p>
              <p>Vale {Minutes(lifetime)}{(lifetime is null ? "" : " como mucho")}. Si no lo pediste, ignora este mensaje y no se lo digas a nadie.</p>
            """, EmailLanguage.Spanish);
        return SendAsync(toEmail, toName, "Tu código para entrar - AuthCenter", body, "MFA Email OTP", ct);
    }

    public Task SendSecurityNoticeAsync(string toEmail, string toName, string subject, string detail, CancellationToken ct = default)
    {
        var body = BuildBody(subject, toName, $"""
              <p>{HtmlEncoder.Default.Encode(detail)}</p>
              <p>Si no fuiste tú, entra en tu cuenta, revisa tus sesiones y tus métodos de acceso, y cambia tu contraseña.</p>
            """, EmailLanguage.Spanish);
        return SendAsync(toEmail, toName, $"{subject} - AuthCenter", body, "Security notice", ct);
    }

    public Task SendNotificationAsync(string toEmail, string? toName, string subject, string detail, string actionUrl, string actionLabel, EmailLanguage language, CancellationToken ct = default) =>
        SendNotificationAsync(toEmail, toName, subject, [detail], actionUrl, actionLabel, language, "Access governance", ct);

    /// <param name="details">Its paragraphs.</param>
    private async Task SendNotificationAsync(
        string toEmail, string? toName, string subject, string[] details, string actionUrl, string actionLabel, EmailLanguage language, string purpose, CancellationToken ct)
    {
        var encoder = HtmlEncoder.Default;
        var safeLink = encoder.Encode(actionUrl);
        var paragraphs = string.Join("\n  ", details.Select(detail => $"<p>{encoder.Encode(detail)}</p>"));
        var body = BuildBody(subject, toName, $"""
              {paragraphs}
              <p><a href="{safeLink}" style="background:#0066cc;color:white;padding:12px 20px;border-radius:4px;text-decoration:none">
                {encoder.Encode(actionLabel)}
              </a></p>
              <p style="word-break:break-all;font-size:13px;color:#555">{safeLink}</p>
            """, language);
        await SendAsync(toEmail, toName, $"{subject} - AuthCenter", body, purpose, ct);
    }

    /// <summary>The page around the content, which is already safe as HTML.</summary>
    private static string BuildBody(string title, string? toName, string content, EmailLanguage language)
    {
        var encoder = HtmlEncoder.Default;
        var (greeting, footer) = FixedText(language);
        var name = toName is null ? "" : $" <strong>{encoder.Encode(toName)}</strong>";
        return $"""
        <html><body style="font-family:sans-serif;max-width:600px;margin:auto">
          <h2>{encoder.Encode(title)}</h2>
          <p>{greeting}{name},</p>
        {content}
          <hr/><p style="color:#888;font-size:12px">{footer}</p>
        </body></html>
        """;
    }

    private static string Minutes(TimeSpan? lifetime) => (int?)lifetime?.TotalMinutes switch
    {
        null => "unos minutos",
        <= 1 => "1 minuto",
        var minutes => $"{minutes} minutos"
    };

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
}
