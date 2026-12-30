using System.Text.Json;
using AuthCenter.Infrastructure.Services;
using AuthCenter.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AuthCenter.UnitTests.Services;

public sealed class SmtpEmailServiceTests : IDisposable
{
    private readonly string _pickup = Path.Combine(Path.GetTempPath(), $"authcenter-mail-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_pickup))
            Directory.Delete(_pickup, recursive: true);
    }

    [Theory]
    [InlineData(1, "1 minuto")]
    [InlineData(15, "15 minutos")]
    [InlineData(30, "30 minutos")]
    public async Task TheSignInLink_SaysHowLongItReallyLasts(int minutes, string lifetime)
    {
        var (_, html) = await SendMagicLinkAsync(new JwtSettings { MagicLinkTokenMinutes = minutes });

        Assert.Contains($"<p>El enlace vence en {lifetime} y sólo funciona una vez.</p>", html);
        Assert.DoesNotContain("24", html);
    }

    [Fact]
    public async Task TheSignInLink_IsInSpanish_AndKeepsItsLinkAndEncoding()
    {
        var (subject, html) = await SendMagicLinkAsync(new JwtSettings());

        Assert.Equal("Tu enlace para entrar - AuthCenter", subject);
        Assert.Contains("<p>Hola <strong>Ana &lt;b&gt;</strong>,</p>", html);
        Assert.Contains("href=\"https://authcenter.test/magic-link?application=TIENDA&amp;token=the%2Ftoken&amp;email=ana%40example.com\"", html);
        Assert.Contains("AuthCenter - servicio centralizado de identidad", html);
        foreach (var english in new[] { "Hello", "Sign in", "Use the following", "valid for", "If the button", "centralized identity service" })
            Assert.DoesNotContain(english, html);
    }

    private async Task<(string Subject, string Html)> SendMagicLinkAsync(JwtSettings jwt)
    {
        var service = new SmtpEmailService(
            Options.Create(new EmailSettings { DevelopmentPickupDirectory = _pickup }), Options.Create(jwt), NullLogger<SmtpEmailService>.Instance);
        await service.SendMagicLinkAsync("ana@example.com", "Ana <b>", "the/token", "https://authcenter.test/magic-link?application=TIENDA");

        var mail = JsonDocument.Parse(await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(_pickup)))).RootElement;
        // What other code and the end-to-end tests select this email by.
        Assert.Equal("Magic link", mail.GetProperty("purpose").GetString());
        return (mail.GetProperty("subject").GetString()!, mail.GetProperty("html").GetString()!);
    }
}
