using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services;
using AuthCenter.Infrastructure.Settings;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AuthCenter.IntegrationTests;

/// <summary>What the template adds to a notification, in the language of the notification, from the caller to the HTML.</summary>
public sealed class NotificationEmailTests : IDisposable
{
    private readonly string _pickup = Path.Combine(Path.GetTempPath(), $"authcenter-mail-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_pickup))
            Directory.Delete(_pickup, recursive: true);
    }

    [Fact]
    public async Task ByDefault_TheHtmlIsTheEnglishOne_Unchanged()
    {
        await ((IEmailService)Sender()).SendNotificationAsync("ana@example.com", "Ana <b>", "Request & review", "Someone \"asked\"", "https://authcenter.test/portal?a=1&b=2", "Open <it>");

        var mail = Assert.Single(await SentAsync());
        Assert.Equal("Request & review - AuthCenter", mail.Subject);
        Assert.Equal(EnglishHtml, mail.Html);
    }

    private static readonly string EnglishHtml = """
        <html><body style="font-family:sans-serif;max-width:600px;margin:auto">
          <h2>Request &amp; review</h2>
          <p>Hello <strong>Ana &lt;b&gt;</strong>,</p>
          <p>Someone &quot;asked&quot;</p>
          <p><a href="https://authcenter.test/portal?a=1&amp;b=2" style="background:#0066cc;color:white;padding:12px 20px;border-radius:4px;text-decoration:none">
            Open &lt;it&gt;
          </a></p>
          <p style="word-break:break-all;font-size:13px;color:#555">https://authcenter.test/portal?a=1&amp;b=2</p>
          <hr/><p style="color:#888;font-size:12px">AuthCenter - centralized identity service</p>
        </body></html>
        """;

    [Fact]
    public async Task InSpanish_NothingOfTheTemplateIsInEnglish_AndNamesAreEncoded()
    {
        await Sender().SendNotificationAsync(
            "ana@example.com", "Ana <b>", "Nuevo administrador de <i>Acme</i>", "Se nombró a <script>", "https://authcenter.test/empresas/", "Abrir el panel", EmailLanguage.Spanish);

        AssertSpanish(Assert.Single(await SentAsync()).Html);
    }

    /// <summary>Why it came, which its reader may not know, and nothing in English around it.</summary>
    [Theory]
    [InlineData(PasswordEmailReason.SignInLinkRequested, "Pediste un enlace para entrar en Tienda &lt;b&gt;.")]
    [InlineData(PasswordEmailReason.ConfirmationRequested, "Pediste desde Tienda &lt;b&gt; otro mensaje para confirmar tu correo.")]
    [InlineData(PasswordEmailReason.FirstPassword, "Pediste desde Tienda &lt;b&gt; una contrase")]
    public async Task TheLinkToChooseAPassword_SaysWhyItCame(PasswordEmailReason reason, string why)
    {
        await Sender().SendPasswordResetAsync("ana@example.com", "Tienda <b>", "the/token", "https://authcenter.test/reset-password?application=TIENDA", reason);

        var (_, subject, html) = Assert.Single(await SentAsync());
        Assert.Contains("contraseña", subject);
        Assert.Contains($"<p>{why}", html);
        Assert.Contains("<p>Hola,</p>", html);
        Assert.Contains("https://authcenter.test/reset-password?application=TIENDA&amp;token=the%2Ftoken&amp;email=ana%40example.com", html);
        Assert.Contains("vale 24 horas", html);
        Assert.DoesNotContain("Hello", html);
        Assert.DoesNotContain("Reset", html);
        // Whoever did not ask is told that they can leave it, and nobody is sent to look for what is already gone.
        Assert.Contains("Si no pediste nada, ign", html);
        Assert.DoesNotContain("passkeys", html);
    }

    [RelationalFact]
    public async Task TheLanguage_TravelsThroughTheOutbox_AndEmailsQueuedWithoutItStayInEnglish()
    {
        var options = SqlServerHardeningTests.CreateOptions(SqlServerHardeningTests.BuildIsolatedConnectionString());
        var protection = new EphemeralDataProtectionProvider();
        await using var db = new AuthCenterDbContext(options);
        try
        {
            await db.Database.MigrateAsync();
            IEmailService outbox = new OutboxEmailService(db, protection);
            await outbox.SendNotificationAsync(
                "spanish@example.com", "Ana <b>", "Nuevo administrador de <i>Acme</i>", "Se nombró a <script>", "https://authcenter.test/empresas/", "Abrir el panel", EmailLanguage.Spanish);
            await outbox.SendNotificationAsync("default@example.com", "Ana <b>", "Request & review", "Someone \"asked\"", "https://authcenter.test/portal?a=1&b=2", "Open <it>");
            await outbox.SendNotificationAsync("nameless@example.com", null, "Acme te invita", "Abre el enlace", "https://authcenter.test/", "Ver", EmailLanguage.Spanish);
            // An account without a name is still somebody with a name to print.
            await outbox.SendNotificationAsync("empty@example.com", "", "Acme te invita", "Abre el enlace", "https://authcenter.test/", "Ver", EmailLanguage.Spanish);
            await outbox.SendPasswordResetAsync("password@example.com", "Tienda", "token", "https://authcenter.test/reset-password", PasswordEmailReason.FirstPassword);
            // As an earlier version queued it.
            var earlier = JsonSerializer.Serialize(new
            {
                Kind = "notification", ToEmail = "earlier@example.com", ToName = "Ana <b>", Secret = "Someone \"asked\"",
                ActionUrl = "https://authcenter.test/portal?a=1&b=2", ApplicationName = "Request & review", ActionLabel = "Open <it>"
            });
            db.OutboxMessages.Add(new OutboxMessage
            {
                Id = Guid.NewGuid(), Type = OutboxEmailService.MessageType, CreatedAt = DateTime.UtcNow, NextAttemptAt = DateTime.UtcNow,
                ProtectedPayload = protection.CreateProtector("AuthCenter.Outbox.Email.v1").Protect(earlier)
            });
            await db.SaveChangesAsync();

            var services = new ServiceCollection();
            services.AddScoped(_ => new AuthCenterDbContext(options));
            services.AddScoped(_ => Sender());
            services.AddHttpClient();
            await using var provider = services.BuildServiceProvider();
            using var dispatcher = new OutboxDispatcherService(
                provider.GetRequiredService<IServiceScopeFactory>(), protection, provider.GetRequiredService<IHttpClientFactory>(), NullLogger<OutboxDispatcherService>.Instance);
            await dispatcher.DispatchBatchAsync(CancellationToken.None);

            var sent = (await SentAsync()).ToDictionary(mail => mail.To, mail => mail.Html);
            Assert.Equal(6, sent.Count);
            Assert.Contains("Pediste desde Tienda", sent["password@example.com"]);
            Assert.Contains("<p>Hola,</p>", sent["nameless@example.com"]);
            Assert.DoesNotContain("nameless", sent["nameless@example.com"]);
            Assert.Contains("<p>Hola <strong></strong>,</p>", sent["empty@example.com"]);
            AssertSpanish(sent["spanish@example.com"]);
            Assert.Equal(EnglishHtml, sent["default@example.com"]);
            Assert.Equal(EnglishHtml, sent["earlier@example.com"]);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    private static void AssertSpanish(string html)
    {
        Assert.Contains("<p>Hola <strong>Ana &lt;b&gt;</strong>,</p>", html);
        Assert.Contains("AuthCenter - servicio centralizado de identidad", html);
        Assert.Contains("<h2>Nuevo administrador de &lt;i&gt;Acme&lt;/i&gt;</h2>", html);
        Assert.Contains("a &lt;script&gt;</p>", html);
        Assert.DoesNotContain("Hello", html);
        Assert.DoesNotContain("centralized identity service", html);
    }

    private SmtpEmailService Sender() =>
        new(Options.Create(new EmailSettings { DevelopmentPickupDirectory = _pickup }), Options.Create(new JwtSettings()), NullLogger<SmtpEmailService>.Instance);

    private async Task<List<(string To, string Subject, string Html)>> SentAsync()
    {
        var sent = new List<(string, string, string)>();
        foreach (var file in Directory.EnumerateFiles(_pickup))
        {
            var mail = JsonDocument.Parse(await File.ReadAllTextAsync(file)).RootElement;
            sent.Add((mail.GetProperty("to").GetString()!, mail.GetProperty("subject").GetString()!, mail.GetProperty("html").GetString()!));
        }
        return sent;
    }
}
