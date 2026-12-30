using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Services;
using AuthCenter.Infrastructure.Services.Organizations;
using AuthCenter.Infrastructure.Settings;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static AuthCenter.IntegrationTests.ExternalApplicationSteps;
using static AuthCenter.IntegrationTests.ExternalApplicationTestData;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// The domains that were proven, as the weeks pass. The review has a clock of its own, which the tests
/// move; whoever uses the panel meanwhile does it today.
/// </summary>
public sealed class OrganizationDomainReviewTests(OrganizationProductionHosts hosts) : IClassFixture<OrganizationProductionHosts>
{
    private const string Lost = "ORGANIZATION_DOMAIN_LOST";
    private static readonly TimeSpan Day = TimeSpan.FromDays(1);
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);

    private readonly TestClock _clock = new();

    private sealed class TestClock : IDateTimeProvider
    {
        public DateTime UtcNow { get; set; } = DateTime.UtcNow;
    }

    private sealed class ErrorLog : ILogger<OrganizationDomainReview>
    {
        private readonly ConcurrentQueue<string> _errors = new();

        public IReadOnlyList<string> Errors => [.. _errors];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
                _errors.Enqueue(formatter(state, exception));
        }
    }

    /// <summary>An organization, whoever administers it and their session in the panel.</summary>
    private sealed record Panel(WebApplicationFactory<Program> Factory, HttpClient Client, OrganizationPerson Administrator, Guid Organization) : IDisposable
    {
        public string Route => $"/api/organizations/{Organization}";
        public void Dispose() => Client.Dispose();
    }

    // --- Three misses in a row -----------------------------------------------------------------

    [RelationalFact]
    public async Task ThreeMissesInARow_LoseTheDomain()
    {
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        var untouched = Json(domain);
        _clock.UtcNow = domain.NextCheckAt!.Value.AddTicks(-1);
        Assert.Equal((0, untouched), (await RunAsync(), Json(await DomainAsync(domain))));

        // Found in between, it starts again.
        foreach (var (answer, misses) in new[]
        {
            (DomainRecordResult.Missing, 1), (DomainRecordResult.Missing, 2), (DomainRecordResult.Found, 0), (DomainRecordResult.Missing, 1), (DomainRecordResult.Missing, 2)
        })
        {
            var checkedDomain = await NextAsync(domain, answer);
            Assert.Equal((OrganizationDomainState.Verified, misses, _clock.UtcNow, _clock.UtcNow + Week),
                (checkedDomain.State, checkedDomain.FailedChecks, checkedDomain.AnsweredAt!.Value, checkedDomain.NextCheckAt!.Value));
            Assert.Equal(0, await RunAsync());
        }
        Assert.DoesNotContain(Lost, (await AuditAsync(panel)).Select(audit => audit.Action));

        var lost = await NextAsync(domain, DomainRecordResult.Missing);

        Assert.Equal((OrganizationDomainState.Lost, 3, _clock.UtcNow, null), (lost.State, lost.FailedChecks, lost.LostAt, lost.NextCheckAt));
        Assert.Equal(domain.VerifiedAt, lost.VerifiedAt);
        var audited = Assert.Single(await AuditAsync(panel), audit => audit.Action == Lost);
        Assert.Equal((null, nameof(OrganizationDomain), domain.Id.ToString(), _clock.UtcNow), (audited.UserId, audited.EntityName, audited.EntityId, audited.CreatedAt));
        Assert.Contains($"\"{domain.Name}\"", audited.MetadataJson);
        Assert.DoesNotContain(domain.Token, audited.MetadataJson);
        // Whether the name was mistyped is only looked for when somebody is there to correct it.
        Assert.All(hosts.Records.Asked.Where(name => name.Contains(domain.Name)), name => Assert.Equal(domain.RecordName, name));
        // It no longer counts, and nothing looks for it.
        _clock.UtcNow += 10 * Week;
        Assert.Equal((0, Json(lost)), (await RunAsync(), Json(await DomainAsync(domain))));
    }

    /// <summary>The first time it is looked for is a week after it was proven, and then every week.</summary>
    [RelationalFact]
    public async Task ARecordThatIsRemoved_LosesTheDomain_In21Days()
    {
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);

        await PassAsync(TimeSpan.FromDays(20) + TimeSpan.FromHours(23), domain);
        Assert.Equal((OrganizationDomainState.Verified, 2), await StateAsync(domain));
        await PassAsync(TimeSpan.FromHours(2), domain);

        Assert.Equal((OrganizationDomainState.Lost, 3), await StateAsync(domain));
    }

    // --- What is told --------------------------------------------------------------------------

    [RelationalFact]
    public async Task Loss_IsToldOnce()
    {
        var (other, reader, inactive, withdrawn) = (await PersonAsync(), await PersonAsync(), await PersonAsync(), await PersonAsync());
        using var panel = await PanelAsync((other, OrganizationMemberRole.Administrator), (reader, OrganizationMemberRole.Reader),
            (inactive, OrganizationMemberRole.Administrator), (withdrawn, OrganizationMemberRole.Administrator));
        await SetPanelAccessAsync(hosts.SqlServer, withdrawn, active: false);
        await InDatabaseAsync(hosts.SqlServer, async db =>
        {
            (await db.Users.SingleAsync(user => user.Id == inactive.Id)).IsActive = false;
            return await db.SaveChangesAsync();
        });
        var domain = await VerifiedAsync(panel);
        var elsewhere = await VerifiedAsync(panel);
        await PromotedAsync(panel, await RegisterAsync(panel, "Tienda", $"https://{domain.Name}"));
        await PromotedAsync(panel, await RegisterAsync(panel, "Blog", $"https://blog.{domain.Name}"));
        await PromotedAsync(panel, await RegisterAsync(panel, "Otra", $"https://{elsewhere.Name}"));
        await RegisterAsync(panel, "En pruebas", $"https://{domain.Name}");
        hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);

        await PassAsync(3 * Week, domain, elsewhere);
        await PassAsync(3 * Week, domain, elsewhere);

        var organization = await NameAsync(panel);
        var mails = await LossMailsAsync(domain);
        Assert.Equal(new[] { panel.Administrator.Email, other.Email, ApplicationJoinHosts.AdministratorEmail }.Order(), mails.Select(mail => mail.ToEmail).Order());
        Assert.All(mails, mail => Assert.Equal(($"El dominio {domain.Name} dejó de estar comprobado", EmailLanguage.Spanish), (mail.ApplicationName, mail.Language)));
        var told = $"AuthCenter buscó el registro que demuestra que el dominio {domain.Name} es de la empresa «{organization}» y no pudo encontrarlo, así que ya no cuenta como comprobado. " +
            "Estas aplicaciones en producción usan el dominio: «Blog», «Tienda». Siguen igual que antes y nadie deja de poder entrar. " +
            "Mientras tanto, el dominio no sirve para añadir direcciones ni para pasar aplicaciones a producción. ";
        Assert.All(mails.Where(mail => mail.ToEmail != ApplicationJoinHosts.AdministratorEmail), mail => Assert.Equal(
            (told + "Para recuperarlo, vuelve a poner el registro y pulsa «Comprobar» en Dominios.", $"{HttpsAuthCenterFactory.Authority}/empresas/{panel.Organization}/dominios"),
            (mail.Secret, mail.ActionUrl)));
        // They have no access to the panel of the organization.
        var administrator = mails.Single(mail => mail.ToEmail == ApplicationJoinHosts.AdministratorEmail);
        Assert.Equal(
            (told + "Quien administra la empresa puede recuperarlo si vuelve a poner el registro y pulsa «Comprobar» en Dominios.", $"{HttpsAuthCenterFactory.Authority}/admin-v2/organizations/{panel.Organization}"),
            (administrator.Secret, administrator.ActionUrl));
        Assert.Contains("[\"Blog\",\"Tienda\"]", Assert.Single(await AuditAsync(panel), audit => audit.Action == Lost).MetadataJson);
    }

    // --- The first miss ------------------------------------------------------------------------

    [RelationalFact]
    public async Task FirstMiss_TellsTheAdministratorsOnce()
    {
        var (other, reader) = (await PersonAsync(), await PersonAsync());
        using var panel = await PanelAsync((other, OrganizationMemberRole.Administrator), (reader, OrganizationMemberRole.Reader));
        var domain = await VerifiedAsync(panel);

        var missed = await NextAsync(domain, DomainRecordResult.Missing);

        var mails = await FirstMissMailsAsync(domain);
        Assert.Equal(new[] { panel.Administrator.Email, other.Email }.Order(), mails.Select(mail => mail.ToEmail).Order());
        var organization = await NameAsync(panel);
        var losesOn = _clock.UtcNow + 2 * Week;
        Assert.Equal(losesOn, await LosesOnAsync(missed));
        Assert.All(mails, mail => Assert.Equal(
            ($"AuthCenter comprueba cada semana que {domain.Name} es de {organization}, y esta vez no encontró el registro. No ha cambiado nada: tus aplicaciones siguen igual. " +
                $"Si sigue sin aparecer, el {Written(losesOn)} dejará de contar como comprobado y no podrás añadir direcciones suyas.",
                $"{HttpsAuthCenterFactory.Authority}/empresas/{panel.Organization}/dominios", EmailLanguage.Spanish),
            (mail.Secret, mail.ActionUrl, mail.Language)));

        await NextAsync(domain, DomainRecordResult.Missing);
        Assert.Equal((2, 0), ((await FirstMissMailsAsync(domain)).Count, (await LossMailsAsync(domain)).Count));

        // Found again, and missed again: it is another one.
        await NextAsync(domain, DomainRecordResult.Found);
        await NextAsync(domain, DomainRecordResult.Missing);
        Assert.Equal(4, (await FirstMissMailsAsync(domain)).Count);

        await NextAsync(domain, DomainRecordResult.Missing);
        await NextAsync(domain, DomainRecordResult.Missing);
        Assert.Equal((4, 3), ((await FirstMissMailsAsync(domain)).Count, (await LossMailsAsync(domain)).Count));

        static string Written(DateTime date) => date.ToString("d 'de' MMMM 'de' yyyy", System.Globalization.CultureInfo.GetCultureInfo("es"));
    }

    [RelationalFact]
    public async Task FirstMiss_ByASilence_SaysSo()
    {
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        hosts.Records.Answer(domain.RecordName, DomainRecordResult.NoAnswer);

        await PassAsync(30 * Day - TimeSpan.FromHours(1), domain);
        Assert.Empty(await FirstMissMailsAsync(domain));
        await PassAsync(TimeSpan.FromHours(2), domain);

        var mail = Assert.Single(await FirstMissMailsAsync(domain));
        Assert.Contains("y el DNS del dominio lleva un mes sin contestar. No ha cambiado nada", mail.Secret);
        Assert.Contains("Si sigue sin contestar, el ", mail.Secret);
    }

    [RelationalFact]
    public async Task FirstMiss_OfADomainThatAnotherOneCovers_TakesNoAddressesAway()
    {
        using var panel = await PanelAsync();
        var above = await VerifiedAsync(panel);
        var domain = await VerifiedAsync(panel, $"tienda.{above.Name}");

        await SetAsync(above, item => item.NextCheckAt += Day);
        await NextAsync(domain, DomainRecordResult.Missing);

        Assert.EndsWith(" dejará de contar como comprobado.", Assert.Single(await FirstMissMailsAsync(domain)).Secret);
    }

    /// <summary>What was counted is kept, whatever happens to the email, and is not told again.</summary>
    [RelationalFact]
    public async Task FirstMiss_WithoutEmail_IsStillCounted()
    {
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Scoped<IEmailService>(_ => throw new InvalidOperationException("Unavailable.")))));
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);
        _clock.UtcNow = domain.NextCheckAt!.Value;
        var log = new ErrorLog();

        Assert.Equal(1, await RunAsync(Review(host, logger: log)));

        Assert.Equal((OrganizationDomainState.Verified, 1), await StateAsync(domain));
        Assert.Equal([$"Organization {panel.Organization} was not told that the check of the domain {domain.Id} failed."], log.Errors);
    }

    [RelationalFact]
    public async Task FirstMiss_WhoseCommitGetsNoAnswer_IsToldOnce()
    {
        var lost = new LostCommit();
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(lost))));
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);
        lost.Next = db => db.ChangeTracker.Entries<OrganizationDomain>().Any(entry => entry.Entity.FailedChecks == 1);

        await PassAsync(Week, Review(host), domain);

        Assert.Null(lost.Next);
        Assert.Equal((OrganizationDomainState.Verified, 1), await StateAsync(domain));
        Assert.Single(await FirstMissMailsAsync(domain));
    }

    [RelationalFact]
    public async Task Loss_OfADomainThatAnotherOneCovers_NamesNoApplication()
    {
        using var panel = await PanelAsync();
        var above = await VerifiedAsync(panel);
        var domain = await VerifiedAsync(panel, $"tienda.{above.Name}");
        await PromotedAsync(panel, await RegisterAsync(panel, "Tienda", $"https://{domain.Name}"));
        hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);

        await PassAsync(3 * Week, domain, above);

        Assert.Equal((OrganizationDomainState.Lost, 3), await StateAsync(domain));
        var mails = await LossMailsAsync(domain);
        Assert.Equal(2, mails.Count);
        Assert.All(mails, mail => Assert.Contains("Ninguna aplicación en producción depende de él: todo sigue funcionando igual.", mail.Secret));
        Assert.All(mails, mail => Assert.DoesNotContain("«Tienda»", mail.Secret));
        // Its addresses are still in a proven domain, so it takes nothing away either.
        Assert.All(mails, mail => Assert.DoesNotContain("no sirve para añadir direcciones", mail.Secret));

        // Without the one above, it does, and one below it covers nothing of it.
        await VerifiedAsync(panel, $"blog.{above.Name}");
        hosts.Records.Answer(above.RecordName, DomainRecordResult.Missing);
        await PassAsync(3 * Week, above);
        Assert.All(await LossMailsAsync(above), mail => Assert.Contains("La aplicación «Tienda», que está en producción, usa el dominio. Sigue igual que antes y nadie deja de poder entrar. " +
            "Mientras tanto, el dominio no sirve para añadir direcciones ni para pasar aplicaciones a producción. ", mail.Secret));
    }

    /// <summary>Nobody hears twice of the same, and there may be nobody else to tell.</summary>
    [RelationalFact]
    public async Task Loss_IsToldOnce_ToWhoeverIsBoth()
    {
        using var panel = await PanelAsync();
        foreach (var address in new[] { panel.Administrator.Email.ToUpperInvariant(), "" })
        {
            var domain = await VerifiedAsync(panel);
            hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);

            await PassAsync(3 * Week, Review(administratorEmail: address), domain);

            Assert.Equal([panel.Administrator.Email], (await LossMailsAsync(domain)).Select(mail => mail.ToEmail));
        }
    }

    [RelationalFact]
    public async Task Loss_AFailedEmail_DoesNotStopTheOthers()
    {
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddScoped<OutboxEmailService>();
            services.Replace(ServiceDescriptor.Scoped(provider =>
            {
                var email = DispatchProxy.Create<IEmailService, OrganizationAdministrationTests.FirstCannotBeSaved>();
                var proxy = (OrganizationAdministrationTests.FirstCannotBeSaved)(object)email;
                proxy.Database = provider.GetRequiredService<AuthCenterDbContext>();
                proxy.Outbox = provider.GetRequiredService<OutboxEmailService>();
                return email;
            }));
        }));
        using var panel = await PanelAsync((await PersonAsync(), OrganizationMemberRole.Administrator));
        var domain = await VerifiedAsync(panel);
        await SetAsync(domain, item => item.FailedChecks = 2);
        hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);

        await PassAsync(Week, Review(host), domain);

        Assert.Equal((OrganizationDomainState.Lost, 3), await StateAsync(domain));
        Assert.Equal(2, (await LossMailsAsync(domain)).Select(mail => mail.ToEmail).Distinct().Count());
    }

    /// <summary>The loss is repeated and finds itself made: it is still the one that has to tell.</summary>
    [RelationalFact]
    public async Task Loss_WhoseCommitGetsNoAnswer_IsToldOnce()
    {
        var lost = new LostCommit();
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(lost))));
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);
        lost.Next = db => db.ChangeTracker.Entries<OrganizationDomain>().Any(entry => entry.Entity.LostAt is not null);

        await PassAsync(3 * Week, Review(host), domain);

        Assert.Null(lost.Next);
        Assert.Equal((OrganizationDomainState.Lost, 3), await StateAsync(domain));
        Assert.Single(await AuditAsync(panel), audit => audit.Action == Lost);
        Assert.Equal(2, (await LossMailsAsync(domain)).Count);
    }

    /// <summary>The domain is not verified any more, so no other round looks at it: only the log can say that nobody heard.</summary>
    [RelationalFact]
    public async Task Loss_ThatCouldNotBeTold_IsLogged()
    {
        await using var withoutEmail = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.Replace(ServiceDescriptor.Scoped<IEmailService>(_ => throw new InvalidOperationException("Unavailable.")))));
        // The answer to the commit is lost, and the database with it.
        var down = new DownAfterALoss();
        await using var withoutDatabase = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(down))));
        foreach (var host in new[] { withoutEmail, withoutDatabase })
        {
            using var panel = await PanelAsync();
            var domain = await VerifiedAsync(panel);
            await SetAsync(domain, item => item.FailedChecks = 2);
            hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);
            _clock.UtcNow = domain.NextCheckAt!.Value;
            var log = new ErrorLog();

            await RunAsync(Review(host, logger: log));

            Assert.Equal((OrganizationDomainState.Lost, 3), await StateAsync(domain));
            Assert.Empty(await LossMailsAsync(domain));
            Assert.Equal($"Organization {panel.Organization} may have lost the domain {domain.Id} without anybody being told.", log.Errors[0]);
        }
    }

    /// <summary>Nothing was lost, so there is nothing to tell.</summary>
    [RelationalFact]
    public async Task Loss_ThatIsNotSaved_IsNotLoggedAsOne()
    {
        var beforeSaving = new BeforeSavingADomain();
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(beforeSaving))));
        foreach (var isStopping in new[] { false, true })
        {
            using var panel = await PanelAsync();
            var domain = await VerifiedAsync(panel);
            await SetAsync(domain, item => item.FailedChecks = 2);
            hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);
            _clock.UtcNow = domain.NextCheckAt!.Value;
            var log = new ErrorLog();
            using var stopping = new CancellationTokenSource();
            beforeSaving.Next = () =>
            {
                if (!isStopping)
                    throw new InvalidOperationException("Unavailable.");
                stopping.Cancel();
                return Task.FromCanceled(stopping.Token);
            };

            var reviewing = Review(host, logger: log).RunDueAsync(stopping.Token);
            if (isStopping)
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reviewing);
            else
                Assert.Equal(0, await reviewing);

            Assert.Null(beforeSaving.Next);
            Assert.Equal((OrganizationDomainState.Verified, 2), await StateAsync(domain));
            Assert.Equal(isStopping ? [] : [$"The check of the domain {domain.Id} failed."], log.Errors);
        }
    }

    /// <summary>From the commit of a loss on, nothing works.</summary>
    private sealed class DownAfterALoss : DbTransactionInterceptor
    {
        private bool _down;

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            _down = eventData.Context!.ChangeTracker.Entries<OrganizationDomain>().Any(entry => entry.Entity.LostAt is not null);
            // Not one of the faults after which EF Core tries again.
            return _down ? throw new InvalidOperationException("The answer to the commit was lost.") : Task.CompletedTask;
        }
    }

    [RelationalFact]
    public async Task Loss_CutsNothing()
    {
        using var panel = await PanelAsync();
        // The address that these steps return to is of this domain.
        var domain = await VerifiedAsync(panel, "example.test");
        var app = await RegisterAsync(panel, "Tienda", "https://app.example.test");
        await PromotedAsync(panel, app);
        using var inside = await SignedInAsync(await PersonAsync(), app);
        var tokens = await EnterAndExchangeAsync(inside, app);
        var before = await StoredAsync(app);
        hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);

        await PassAsync(3 * Week, domain);

        Assert.Equal((OrganizationDomainState.Lost, 3), await StateAsync(domain));
        Assert.Equal(before, await StoredAsync(app));
        Assert.Equal(HttpStatusCode.OK, (await RefreshAsync(app, tokens)).StatusCode);
        await ExchangeNextAsync(inside, app);
        using var newcomer = await SignedInAsync(await PersonAsync(), app);
        await EnterAndExchangeAsync(newcomer, app);
        // What it no longer does is let anything new in.
        var refused = await panel.Client.PutAsJsonAsync($"{panel.Route}/applications/{app.Id}/connection", new { redirectUris = new[] { RedirectUri, "https://app.example.test/new" } });
        Assert.Equal("ADDRESS_NOT_IN_VERIFIED_DOMAIN", await ErrorCodeAsync(refused));
    }

    // --- When the DNS does not answer ----------------------------------------------------------

    [RelationalFact]
    public async Task NoAnswer_IsNotAMiss()
    {
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        var answered = (await NextAsync(domain, DomainRecordResult.Missing)).AnsweredAt!.Value;

        // A week later nobody answers, nor any day after.
        for (var day = 7; day < 30; day++)
        {
            var silent = await NextAsync(domain, DomainRecordResult.NoAnswer);
            Assert.Equal((answered.AddDays(day), OrganizationDomainState.Verified, 1, answered, _clock.UtcNow + Day),
                (_clock.UtcNow, silent.State, silent.FailedChecks, silent.AnsweredAt!.Value, silent.NextCheckAt!.Value));
        }

        // After 30 days, each time is a miss, and like the others it is a week from the next.
        var counted = await NextAsync(domain, DomainRecordResult.NoAnswer);
        Assert.Equal((answered.AddDays(30), 2, answered, _clock.UtcNow + Week), (_clock.UtcNow, counted.FailedChecks, counted.AnsweredAt!.Value, counted.NextCheckAt!.Value));

        // One answer starts the 30 days again, and only finding it starts the misses again.
        var found = await NextAsync(domain, DomainRecordResult.Found);
        Assert.Equal((0, _clock.UtcNow), (found.FailedChecks, found.AnsweredAt!.Value));
        var again = await NextAsync(domain, DomainRecordResult.NoAnswer);
        Assert.Equal((0, _clock.UtcNow + Day), (again.FailedChecks, again.NextCheckAt!.Value));
    }

    [RelationalFact]
    public async Task ASilenceThatDoesNotEnd_LosesTheDomain()
    {
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        hosts.Records.Answer(domain.RecordName, DomainRecordResult.NoAnswer);

        await PassAsync(30 * Day + 2 * Week - TimeSpan.FromHours(1), domain);
        Assert.Equal((OrganizationDomainState.Verified, 2), await StateAsync(domain));
        Assert.Empty(await LossMailsAsync(domain));
        await PassAsync(TimeSpan.FromHours(2), domain);

        Assert.Equal((OrganizationDomainState.Lost, 3), await StateAsync(domain));
        // Putting the record back, which may be there, would not help.
        var mails = await LossMailsAsync(domain);
        Assert.Equal(2, mails.Count);
        Assert.All(mails, mail => Assert.DoesNotContain("vuelve a poner el registro", mail.Secret));
        Assert.EndsWith("El DNS del dominio no contesta. Para recuperarlo, revísalo con quien lo administra y después pulsa «Comprobar» en Dominios.",
            mails.Single(mail => mail.ToEmail == panel.Administrator.Email).Secret);
        Assert.EndsWith("El DNS del dominio no contesta. Quien administra la empresa puede recuperarlo si lo revisa con quien lleva ese DNS y después pulsa «Comprobar» en Dominios.",
            mails.Single(mail => mail.ToEmail == ApplicationJoinHosts.AdministratorEmail).Secret);
    }

    /// <summary>The time in which AuthCenter asked nobody is no silence of the DNS: it starts again, as after one answer.</summary>
    [RelationalFact]
    public async Task NoAnswer_AfterTheReviewWasStopped_StartsTheSilenceAgain()
    {
        foreach (var interrupted in new[] { false, true })
        {
            using var panel = await PanelAsync();
            var domain = await VerifiedAsync(panel);
            await NextAsync(domain, DomainRecordResult.Missing);
            _clock.UtcNow = (await DomainAsync(domain)).NextCheckAt!.Value + 40 * Day;
            if (interrupted)
            {
                // The first round stops too, and leaves the check for an hour later.
                await RunInterruptedAsync(domain);
                _clock.UtcNow += TimeSpan.FromHours(1);
            }
            hosts.Records.Answer(domain.RecordName, DomainRecordResult.NoAnswer);

            Assert.Equal(1, await RunAsync());

            var silent = await DomainAsync(domain);
            Assert.Equal((OrganizationDomainState.Verified, 1, _clock.UtcNow + Day), (silent.State, silent.FailedChecks, silent.NextCheckAt!.Value));
            // The first silence comes a week after an answer.
            await PassAsync(22 * Day - TimeSpan.FromHours(2), domain);
            Assert.Equal((OrganizationDomainState.Verified, 1), await StateAsync(domain));
            await PassAsync(Day + TimeSpan.FromHours(2), domain);
            Assert.Equal((OrganizationDomainState.Verified, 2), await StateAsync(domain));
        }
    }

    [RelationalFact]
    public async Task NoAnswer_InACheckThatIsLittleLate_StillCounts()
    {
        foreach (var (late, misses) in new[] { (3 * Day, 1), (3 * Day + TimeSpan.FromSeconds(1), 0) })
        {
            using var panel = await PanelAsync();
            var domain = await VerifiedAsync(panel);
            hosts.Records.Answer(domain.RecordName, DomainRecordResult.NoAnswer);
            await PassAsync(29 * Day, domain);
            Assert.Equal(30 * Day, (await DomainAsync(domain)).NextCheckAt - domain.AnsweredAt);

            _clock.UtcNow = (await DomainAsync(domain)).NextCheckAt!.Value + late;
            Assert.Equal(1, await RunAsync());

            Assert.Equal((OrganizationDomainState.Verified, misses), await StateAsync(domain));
        }
    }

    /// <summary>The DNS of AuthCenter is down: everybody waits for tomorrow, five at a time and fifty in each round.</summary>
    [RelationalFact]
    public async Task WhenNobodyAnswers_ARoundEndsInTime_AndNobodyLosesAnything()
    {
        using var panel = await PanelAsync();
        var (asking, most) = (0, 0);
        var domains = await SeedAsync(panel, 60, async ct =>
        {
            var now = Interlocked.Increment(ref asking);
            InterlockedMax(ref most, now);
            await Task.Delay(50, ct);
            Interlocked.Decrement(ref asking);
            return DomainRecordResult.NoAnswer;
        });

        Assert.Equal(50, await RunAsync());

        // With 9 seconds each, as long as they may take, it is a minute and a half: less than from one round to the next.
        Assert.Equal(5, most);
        // Those that waited longest went first.
        Assert.Equal(domains.Take(50).Select(domain => domain.Id).Order(), (await DomainsAsync(panel)).Where(domain => domain.NextCheckAt == _clock.UtcNow + Day).Select(domain => domain.Id).Order());
        Assert.Equal(10, await RunAsync());
        Assert.All(await DomainsAsync(panel), domain => Assert.Equal((OrganizationDomainState.Verified, 0, _clock.UtcNow + Day), (domain.State, domain.FailedChecks, domain.NextCheckAt!.Value)));
        Assert.Empty(await AuditAsync(panel));
    }

    // --- When it will be lost ------------------------------------------------------------------

    /// <summary>
    /// What the panel says before each check, during it and after it, against what happens. Each round
    /// comes some minutes after the check is due, as they do.
    /// </summary>
    [RelationalFact]
    public async Task LosesOn_SaysTheDay()
    {
        const DomainRecordResult Missing = DomainRecordResult.Missing, NoAnswer = DomainRecordResult.NoAnswer;
        // What the DNS says each time; the last, from then on.
        foreach (var answers in new DomainRecordResult[][] { [Missing], [Missing, NoAnswer], [Missing, Missing, NoAnswer], [NoAnswer], [Missing, NoAnswer, NoAnswer, NoAnswer, Missing] })
        {
            using var panel = await PanelAsync();
            var domain = await VerifiedAsync(panel);
            var told = new List<DateTime?>();
            for (var check = 0; (await StateAsync(domain)).State == OrganizationDomainState.Verified; check++)
            {
                var answer = answers[Math.Min(check, answers.Length - 1)];
                _clock.UtcNow = (await DomainAsync(domain)).NextCheckAt!.Value.AddMinutes(14);
                hosts.Records.Answer(domain.RecordName, async _ => { told.Add(await LosesOnAsync(domain)); return answer; });
                // Nothing that was said before the DNS changed what it says for the last time could know.
                if (check < answers.Length)
                    told.Clear();
                told.Add(await LosesOnAsync(domain));
                Assert.Equal(1, await RunAsync());
                if (check < answers.Length)
                    told.Clear();
                told.Add(await LosesOnAsync(domain));
            }

            var lostAt = (await DomainAsync(domain)).LostAt!.Value;
            var days = told.OfType<DateTime>().ToList();
            Assert.NotEmpty(days);
            Assert.All(days, day => Assert.InRange(day, lostAt - Day, lostAt + TimeSpan.FromHours(1)));
            // It does not go back, except for the hour that a check may take.
            Assert.All(days.Zip(days.Skip(1)), pair => Assert.True(pair.Second >= pair.First - TimeSpan.FromHours(1), $"{pair.First:O} then {pair.Second:O}"));
        }
    }

    /// <summary>The review was stopped, for less or more than what starts a silence again, and stops again in its first round.</summary>
    [RelationalFact]
    public async Task LosesOn_SaysTheDay_WhenTheReviewWasStopped()
    {
        foreach (var (silentDays, stoppedDays) in new[] { (0, 2), (0, 10), (1, 2), (10, 2), (10, 10), (24, 2), (24, 10) })
        {
            using var panel = await PanelAsync();
            var domain = await VerifiedAsync(panel);
            await NextAsync(domain, DomainRecordResult.Missing);
            // It starts a week after the answer: with 24 days it has counted once.
            for (var day = 0; day < silentDays; day++)
                await NextAsync(domain, DomainRecordResult.NoAnswer);
            _clock.UtcNow = (await DomainAsync(domain)).NextCheckAt!.Value + stoppedDays * Day;

            var told = new List<DateTime?> { await LosesOnAsync(domain) };
            await RunInterruptedAsync(domain, async () => told.Add(await LosesOnAsync(domain)));
            told.Add(await LosesOnAsync(domain));
            _clock.UtcNow += TimeSpan.FromHours(1);
            told.Add(await LosesOnAsync(domain));

            hosts.Records.Answer(domain.RecordName, silentDays == 0 ? DomainRecordResult.Missing : DomainRecordResult.NoAnswer);
            await PassAsync(60 * Day, domain);
            var lostAt = (await DomainAsync(domain)).LostAt!.Value;
            Assert.All(told, day => Assert.True(day >= lostAt - Day && day <= lostAt + TimeSpan.FromHours(1), $"{silentDays} silent, {stoppedDays} stopped: {day:O}, lost at {lostAt:O}"));
        }
    }

    /// <summary>
    /// What the panel says before the first round after the organization comes back, during it and after it.
    /// The round comes on time or late, and may stop before the answer.
    /// </summary>
    [RelationalFact]
    public async Task LosesOn_SaysTheDay_WhenTheOrganizationComesBack()
    {
        foreach (var stopped in new[] { TimeSpan.FromHours(1), Week + 21 * Day, Week + 22 * Day, 372 * Day })
        foreach (var late in new[] { TimeSpan.FromMinutes(14), 2 * Day, 10 * Day, 40 * Day })
        foreach (var answer in new[] { DomainRecordResult.Missing, DomainRecordResult.NoAnswer })
        foreach (var interrupted in new[] { false, true })
        {
            using var panel = await PanelAsync();
            var domain = await VerifiedAsync(panel);
            await NextAsync(domain, DomainRecordResult.Missing);
            await NextAsync(domain, DomainRecordResult.Missing);
            await StoppedAsync(panel, stopped);
            var isLong = stopped > Week + 21 * Day;

            // Nothing that is said before the DNS answers could know what it will say: the first check may lose the domain.
            await AssertBeforeAsync();
            _clock.UtcNow += late;
            await AssertBeforeAsync();
            if (interrupted)
            {
                await RunInterruptedAsync(domain, AssertBeforeAsync);
                await AssertBeforeAsync();
                _clock.UtcNow += TimeSpan.FromHours(1);
                await AssertBeforeAsync();
            }
            var told = new List<DateTime?>();
            hosts.Records.Answer(domain.RecordName, async _ => { await AssertBeforeAsync(); return answer; });
            Assert.Equal(1, await RunAsync());
            told.Add(await LosesOnAsync(domain));
            hosts.Records.Answer(domain.RecordName, async _ => { told.Add(await LosesOnAsync(domain)); return answer; });
            while ((await StateAsync(domain)).State == OrganizationDomainState.Verified)
            {
                _clock.UtcNow = (await DomainAsync(domain)).NextCheckAt!.Value.AddMinutes(14);
                told.Add(await LosesOnAsync(domain));
                Assert.Equal(1, await RunAsync());
                told.Add(await LosesOnAsync(domain));
            }

            var lostAt = (await DomainAsync(domain)).LostAt!.Value;
            Assert.Equal(isLong && answer == DomainRecordResult.Missing, told is [null]);
            Assert.All(told.OfType<DateTime>(), day => Assert.True(day >= lostAt - Day && day <= lostAt + TimeSpan.FromHours(1),
                $"{stopped} stopped, {late} late, {answer}, interrupted {interrupted}: {day:O}, lost at {lostAt:O}"));

            async Task AssertBeforeAsync() => Assert.Equal(isLong ? _clock.UtcNow : null, await LosesOnAsync(domain));
        }
    }

    [RelationalFact]
    public async Task LosesOn_WhileNobodyChecks_IsNotInThePast()
    {
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        var missed = await NextAsync(domain, DomainRecordResult.Missing);
        var organization = new Organization { Status = OrganizationStatus.Active };
        Assert.Equal(missed.AnsweredAt + 2 * Week, OrganizationDomains.LosesOn(missed, organization, _clock.UtcNow));

        // The review is stopped: two more are needed from when it starts again.
        _clock.UtcNow += 5 * Week;
        Assert.Equal(_clock.UtcNow + Week, OrganizationDomains.LosesOn(missed, organization, _clock.UtcNow));

        // Nothing is lost while the organization is not active.
        organization.Status = OrganizationStatus.Suspended;
        Assert.Null(OrganizationDomains.LosesOn(missed, organization, _clock.UtcNow));
    }

    /// <summary>With no zone, the panel would read them in the time of its own computer.</summary>
    [RelationalFact]
    public async Task EveryDateOfADomainAndOfProduction_SaysThatItIsUtc()
    {
        using var panel = await PanelAsync();
        var missed = await VerifiedAsync(panel);
        var lost = await VerifiedAsync(panel);
        var app = await RegisterAsync(panel, "Tienda", $"https://{missed.Name}");
        await PromotedAsync(panel, app);
        await SetAsync(missed, item => item.FailedChecks = 1);
        await SetAsync(lost, item => (item.LostAt, item.NextCheckAt) = (DateTime.UtcNow, null));

        var listed = (await DataAsync(await panel.Client.GetAsync($"{panel.Route}/domains"))).GetProperty("domains").EnumerateArray().ToDictionary(item => item.GetProperty("id").GetGuid());
        var stored = await DomainAsync(missed);
        AssertUtc(stored.VerifiedAt, listed[missed.Id], "verifiedAt");
        AssertUtc(stored.NextCheckAt, listed[missed.Id], "nextCheckAt");
        AssertUtc(stored.AnsweredAt + 2 * Week, listed[missed.Id], "losesOn");
        AssertUtc((await DomainAsync(lost)).LostAt, listed[lost.Id], "lostAt");
        AssertUtc(stored.VerifiedAt, await DataAsync(await panel.Client.PostAsync($"{panel.Route}/domains/{missed.Id}/check", null)), "verifiedAt");

        var production = await InDatabaseAsync(hosts.SqlServer, db => db.ApplicationSystems.Where(item => item.Id == app.Id).Select(item => item.ProductionAt).SingleAsync());
        AssertUtc(production, await DataAsync(await panel.Client.GetAsync($"{panel.Route}/applications/{app.Id}")), "productionAt");

        static void AssertUtc(DateTime? expected, JsonElement item, string property)
        {
            var text = item.GetProperty(property).GetString()!;
            Assert.EndsWith("Z", text);
            Assert.Equal(expected, DateTimeOffset.Parse(text, CultureInfo.InvariantCulture).UtcDateTime);
        }
    }

    // --- Several at the same time --------------------------------------------------------------

    [RelationalFact]
    public async Task TwoInstances_CheckOnce()
    {
        using var panel = await PanelAsync();
        var asked = 0;
        await SeedAsync(panel, 20, async ct =>
        {
            Interlocked.Increment(ref asked);
            await Task.Delay(20, ct);
            return DomainRecordResult.Missing;
        });
        await using var another = hosts.SqlServer.WithWebHostBuilder(_ => { });
        _ = another.Services;

        var reviewed = await Task.WhenAll(RunAsync(), RunAsync(Review(another)));

        Assert.Equal((20, 20), (reviewed.Sum(), asked));
        Assert.All(await DomainsAsync(panel), domain => Assert.Equal((1, _clock.UtcNow + Week), (domain.FailedChecks, domain.NextCheckAt!.Value)));
    }

    /// <summary>An instance that stops in the middle delays the check by an hour; it neither loses it nor blocks the way out.</summary>
    [RelationalFact]
    public async Task AnInstanceThatStops_LeavesTheCheckToAnother()
    {
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        _clock.UtcNow = domain.NextCheckAt!.Value;

        await RunInterruptedAsync(domain);

        hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);
        _clock.UtcNow += TimeSpan.FromMinutes(59);
        Assert.Equal((0, 0), (await RunAsync(), (await DomainAsync(domain)).FailedChecks));
        _clock.UtcNow += TimeSpan.FromMinutes(1);
        Assert.Equal((1, 1), (await RunAsync(), (await DomainAsync(domain)).FailedChecks));
    }

    [RelationalFact]
    public async Task ASlowCheck_DoesNotCountAgain_WhatAnotherCounted()
    {
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        var (asked, answer) = Hold(domain);
        _clock.UtcNow = domain.NextCheckAt!.Value;
        var slow = RunAsync();
        await asked.WaitAsync(TimeSpan.FromSeconds(30));

        hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);
        _clock.UtcNow += TimeSpan.FromHours(1);
        Assert.Equal(1, await RunAsync());
        var counted = Json(await DomainAsync(domain));
        answer.SetResult(DomainRecordResult.Missing);

        Assert.Equal((0, counted), (await slow, Json(await DomainAsync(domain))));
    }

    /// <summary>What was asked before must not undo, or be written on, what happened while the DNS answered.</summary>
    [RelationalFact]
    public async Task WhatChangesDuringTheLookup_Counts()
    {
        foreach (var change in new[] { "checked", "removed", "added again", "suspended", "lost and recovered" })
        {
            using var panel = await PanelAsync();
            var domain = await VerifiedAsync(panel);
            await SetAsync(domain, item => item.FailedChecks = 2);
            var (asked, answer) = Hold(domain);
            _clock.UtcNow = domain.NextCheckAt!.Value;
            var reviewing = RunAsync();
            await asked.WaitAsync(TimeSpan.FromSeconds(30));

            // The organization is not blocked meanwhile.
            hosts.Records.Answer(domain.RecordName, null);
            switch (change)
            {
                case "checked":
                    await CheckedAsync(panel, domain);
                    break;
                case "removed" or "added again":
                    Assert.Equal(HttpStatusCode.OK, (await panel.Client.DeleteAsync($"{panel.Route}/domains/{domain.Id}")).StatusCode);
                    if (change == "added again")
                        await VerifiedAsync(panel, domain.Name);
                    break;
                case "suspended":
                    await SetStatusAsync(hosts.SqlServer, panel.Organization, OrganizationStatus.Suspended);
                    break;
                default:
                    await SetAsync(domain, item => (item.LostAt, item.NextCheckAt) = (_clock.UtcNow, null));
                    await CheckedAsync(panel, domain);
                    break;
            }
            var before = Json(await DomainsAsync(panel));
            answer.SetResult(DomainRecordResult.Missing);

            Assert.True(await reviewing == 0, change);
            Assert.True(before == Json(await DomainsAsync(panel)), change);
            Assert.DoesNotContain(Lost, (await AuditAsync(panel)).Select(audit => audit.Action));
            Assert.Empty(await LossMailsAsync(domain));
        }
    }

    /// <summary>With both at the same instant, the domain that the panel found is proven afterwards, and nobody gets an error.</summary>
    [RelationalFact]
    public async Task APanelCheck_AtTheSameTime_Wins()
    {
        using var panel = await PanelAsync();
        for (var round = 0; round < 10; round++)
        {
            var domain = await VerifiedAsync(panel);
            await SetAsync(domain, item => item.FailedChecks = 2);
            _clock.UtcNow = domain.NextCheckAt!.Value;
            // The review looked before the record was back.
            var review = Review(records: new TestDomainRecords());

            var reviewing = RunAsync(review);
            var checking = CheckedAsync(panel, domain);
            await Task.WhenAll(reviewing, checking);

            Assert.Equal((OrganizationDomainState.Verified, 0), await StateAsync(domain));
            Assert.Equal(HttpStatusCode.OK, (await panel.Client.DeleteAsync($"{panel.Route}/domains/{domain.Id}")).StatusCode);
        }
    }

    /// <summary>Whoever pressed the button hears nothing of a review that starts right before their change is saved.</summary>
    [RelationalFact]
    public async Task APanelCheck_WhileTheReviewTakesTheDomain_GetsNoError()
    {
        var beforeSaving = new BeforeSavingADomain();
        await using var host = hosts.SqlServer.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<AuthCenterDbContext>(options => options.AddInterceptors(beforeSaving))));
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        await SetAsync(domain, item => item.FailedChecks = 2);
        _clock.UtcNow = domain.NextCheckAt!.Value;
        using var client = await PanelClientAsync(host, panel.Administrator);
        var reviewing = Task.FromResult(0);
        var released = new TaskCompletionSource<DomainRecordResult>();
        beforeSaving.Next = async () =>
        {
            var (asked, answer) = Hold(domain);
            released = answer;
            reviewing = RunAsync();
            await asked.WaitAsync(TimeSpan.FromSeconds(30));
        };

        await DataAsync(await client.PostAsync($"{panel.Route}/domains/{domain.Id}/check", null));
        released.SetResult(DomainRecordResult.Missing);

        Assert.Null(beforeSaving.Next);
        Assert.Equal(0, await reviewing);
        Assert.Equal((OrganizationDomainState.Verified, 0), await StateAsync(domain));
    }

    private sealed class BeforeSavingADomain : SaveChangesInterceptor
    {
        public Func<Task>? Next { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Next is { } next && eventData.Context!.ChangeTracker.Entries<OrganizationDomain>().Any(entry => entry.State == EntityState.Modified))
            {
                Next = null;
                await next();
            }
            return result;
        }
    }

    /// <summary>Either it was in production before the loss, which names it, or it stays in testing.</summary>
    [RelationalFact]
    public async Task PromotingWhileTheDomainIsLost_IsBeforeOrAfter()
    {
        const int Rounds = 10;
        using var panel = await PanelAsync();
        var outcomes = new HashSet<string?>();
        for (var round = 0; round < Rounds; round++)
        {
            var domain = await VerifiedAsync(panel);
            var app = await RegisterAsync(panel, $"Tienda {round}", $"https://{domain.Name}");
            await SetAsync(domain, item => item.FailedChecks = 2);
            hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);
            _clock.UtcNow = domain.NextCheckAt!.Value;
            await panel.Client.AddReauthenticationProofAsync(panel.Administrator.Password, "organization.application.promote");
            Task<HttpResponseMessage>? promotion = null;
            Task<int>? review = null;
            Task Promote() => promotion = panel.Client.PostAsJsonAsync($"{panel.Route}/applications/{app.Id}/promote", new { connectionVersion = 0, version = 0 });
            Task Lose() => review = RunAsync();

            var (first, second) = round % 2 == 0 ? ((Func<Task>)Promote, (Func<Task>)Lose) : (Lose, Promote);
            // All of the head start in the last two, so that each order happens on any computer.
            await Task.WhenAny(first(), Task.Delay(round < Rounds - 2 ? TimeSpan.FromMilliseconds(round / 2 * 10) : Timeout.InfiniteTimeSpan));
            await second();

            Assert.Equal(1, await review!);
            var refusal = await ErrorCodeAsync(await promotion!);
            outcomes.Add(refusal);
            var inProduction = await InDatabaseAsync(hosts.SqlServer, db => db.ApplicationSystems.AnyAsync(item => item.Id == app.Id && item.ProductionAt != null));
            Assert.Equal((OrganizationDomainState.Lost, refusal is null), ((await StateAsync(domain)).State, inProduction));
            Assert.All(await LossMailsAsync(domain), mail => Assert.Equal(inProduction, mail.Secret.Contains($"«Tienda {round}»")));
            await panel.Client.AddReauthenticationProofAsync(panel.Administrator.Password, "organization.application.deactivate");
            await DataAsync(await panel.Client.PostAsync($"{panel.Route}/applications/{app.Id}/deactivate", null));
        }
        Assert.Equal([null, "APPLICATION_NOT_READY"], outcomes.Order());
    }

    // --- Suspended, failing and recovered ------------------------------------------------------

    [RelationalFact]
    public async Task SuspendedOrganization_IsNotChecked()
    {
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        var before = Json(domain);
        hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);
        foreach (var change in new[] { OrganizationStatusChange.Closure, OrganizationStatusChange.Suspension })
        {
            await ChangeAsync(panel, change);
            _clock.UtcNow = domain.NextCheckAt!.Value + 5 * Week;
            Assert.Equal((0, before), (await RunAsync(), Json(await DomainAsync(domain))));
        }
        Assert.Empty(await FirstMissMailsAsync(domain));

        await ChangeAsync(panel, OrganizationStatusChange.Reactivation);

        Assert.Equal(1, await RunAsync());
        Assert.Equal((OrganizationDomainState.Lost, 3), await StateAsync(domain));
    }

    /// <summary>
    /// The three weeks of misses that lose a domain pass while nobody asks too. Until the check is so late,
    /// coming back starts again; after that, the first one decides. Here it was due a week after the stop.
    /// </summary>
    [RelationalFact]
    public async Task ComingBack_StartsAgain_ByHowLongItWasStopped()
    {
        foreach (var (stop, back) in new[] { (OrganizationStatusChange.Suspension, OrganizationStatusChange.Reactivation), (OrganizationStatusChange.Closure, OrganizationStatusChange.Reopening) })
        foreach (var (stopped, misses) in new[] { (TimeSpan.FromHours(1), 0), (Week + 21 * Day, 0), (Week + 21 * Day + TimeSpan.FromTicks(1), 2), (372 * Day, 2) })
        {
            using var panel = await PanelAsync();
            var (missed, found) = (await VerifiedAsync(panel), await VerifiedAsync(panel));
            hosts.Records.Answer(missed.RecordName, DomainRecordResult.Missing);
            await PassAsync(2 * Week, missed, found);
            Assert.Equal(((OrganizationDomainState.Verified, 2), (OrganizationDomainState.Verified, 0)), (await StateAsync(missed), await StateAsync(found)));
            foreach (var domain in new[] { missed, found })
                await SetAsync(domain, item => item.NextCheckAt = _clock.UtcNow + Week);

            await StoppedAsync(panel, stopped, stop, back);

            foreach (var domain in new[] { missed, found })
            {
                var again = await DomainAsync(domain);
                Assert.Equal((OrganizationDomainState.Verified, misses, domain.VerifiedAt), (again.State, again.FailedChecks, again.VerifiedAt));
                Assert.True(again.NextCheckAt <= _clock.UtcNow);
            }
            // Both are asked for in the next round.
            hosts.Records.Answer(found.RecordName, DomainRecordResult.Found);
            Assert.Equal(2, await RunAsync());
            Assert.Equal(misses == 0 ? (OrganizationDomainState.Verified, 1) : (OrganizationDomainState.Lost, 3), await StateAsync(missed));
            Assert.Equal((OrganizationDomainState.Verified, 0), await StateAsync(found));
            Assert.Equal(_clock.UtcNow + Week, (await DomainAsync(found)).NextCheckAt);
            Assert.Equal(misses == 0 ? 0 : 2, (await LossMailsAsync(missed)).Count);
        }
    }

    /// <summary>Suspending a closed one does not shorten the time in which nobody asked.</summary>
    [RelationalFact]
    public async Task ComingBack_CountsTheWholeStop_WhateverTheChangesInIt()
    {
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);
        await ChangeAsync(panel, OrganizationStatusChange.Closure);
        _clock.UtcNow += 60 * Day;

        await StoppedAsync(panel, Day);
        Assert.Equal((OrganizationDomainState.Verified, 2), await StateAsync(domain));
        // Nor does stopping again before anybody asked.
        await StoppedAsync(panel, Day);

        Assert.Equal((OrganizationDomainState.Verified, 2), await StateAsync(domain));
        Assert.Equal(1, await RunAsync());
        Assert.Equal((OrganizationDomainState.Lost, 3), await StateAsync(domain));
    }

    /// <summary>What does not count as proven has nothing to start again.</summary>
    [RelationalFact]
    public async Task ComingBack_LeavesPendingAndLostDomainsAsTheyWere()
    {
        foreach (var stopped in new[] { Day, 100 * Day })
        {
            using var panel = await PanelAsync();
            await DataAsync(await panel.Client.PostAsJsonAsync($"{panel.Route}/domains", new { name = $"{Guid.NewGuid():N}.example" }));
            var lost = await VerifiedAsync(panel);
            await SetAsync(lost, item => (item.LostAt, item.NextCheckAt, item.FailedChecks) = (_clock.UtcNow, null, 3));
            var before = Json(await DomainsAsync(panel));

            await StoppedAsync(panel, stopped);

            Assert.Equal((0, before), (await RunAsync(), Json(await DomainsAsync(panel))));
        }
    }

    /// <summary>While it was stopped nobody asked, so a silence counts from the return: it does not lose what the first miss would.</summary>
    [RelationalFact]
    public async Task NoAnswer_InTheFirstRoundAfterComingBack_LosesNothing()
    {
        foreach (var (stopped, misses, state) in new[] { (20 * Day, 0, OrganizationDomainState.Verified), (180 * Day, 2, OrganizationDomainState.Lost) })
        {
            using var panel = await PanelAsync();
            var domain = await VerifiedAsync(panel);
            await StoppedAsync(panel, stopped);
            var back = _clock.UtcNow;
            hosts.Records.Answer(domain.RecordName, DomainRecordResult.NoAnswer);

            Assert.Equal(1, await RunAsync());

            Assert.Equal((OrganizationDomainState.Verified, misses), await StateAsync(domain));
            Assert.Equal(back + Day, (await DomainAsync(domain)).NextCheckAt);
            await PassAsync(30 * Day - TimeSpan.FromHours(1), domain);
            Assert.Equal((OrganizationDomainState.Verified, misses), await StateAsync(domain));
            await PassAsync(TimeSpan.FromHours(1), domain);
            Assert.Equal((state, misses + 1), await StateAsync(domain));
        }
    }

    /// <summary>It asked before the organization stopped, and hears the answer after it came back.</summary>
    [RelationalFact]
    public async Task ACheckFromBeforeTheStop_DoesNotCountAfterComingBack()
    {
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        var (asked, answer) = Hold(domain);
        _clock.UtcNow = domain.NextCheckAt!.Value;
        var reviewing = RunAsync();
        await asked.WaitAsync(TimeSpan.FromSeconds(30));

        await StoppedAsync(panel, TimeSpan.FromMinutes(1));
        answer.SetResult(DomainRecordResult.Missing);

        Assert.Equal(0, await reviewing);
        Assert.Equal((OrganizationDomainState.Verified, 0), await StateAsync(domain));
        Assert.Equal(_clock.UtcNow, (await DomainAsync(domain)).NextCheckAt);
    }

    [RelationalFact]
    public async Task OneDomainThatThrows_DoesNotStopTheRest()
    {
        using var panel = await PanelAsync();
        // The first ones, so that everything else is after them. A timeout is a cancellation too.
        var failing = await SeedAsync(panel, 6, _ => throw new TaskCanceledException("Too slow."));
        var log = new ErrorLog();
        var domain = await VerifiedAsync(panel);
        hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);
        _clock.UtcNow = domain.NextCheckAt!.Value;

        Assert.Equal(1, await RunAsync(Review(logger: log)));

        Assert.Equal((OrganizationDomainState.Verified, 1), await StateAsync(domain));
        Assert.Equal(failing.Select(item => $"The check of the domain {item.Id} failed.").Order(), log.Errors.Order());
        // Nothing is known of the others, which are looked for again in an hour.
        Assert.All((await DomainsAsync(panel)).Where(item => item.Id != domain.Id),
            item => Assert.Equal((OrganizationDomainState.Verified, 0, _clock.UtcNow.AddHours(1)), (item.State, item.FailedChecks, item.NextCheckAt!.Value)));
        failing.ForEach(item => hosts.Records.Answer(item.RecordName, DomainRecordResult.Found));
        _clock.UtcNow += TimeSpan.FromHours(1);
        Assert.Equal(6, await RunAsync());
    }

    [RelationalFact]
    public async Task Check_FromThePanel_RecoversTheDomain()
    {
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        hosts.Records.Answer(domain.RecordName, DomainRecordResult.Missing);
        await PassAsync(3 * Week, domain);
        Assert.Equal((OrganizationDomainState.Lost, 3), await StateAsync(domain));

        hosts.Records.Answer(domain.RecordName, null);
        await CheckedAsync(panel, domain);

        var recovered = await DomainAsync(domain);
        Assert.Equal((OrganizationDomainState.Verified, null, 0), (recovered.State, recovered.LostAt, recovered.FailedChecks));
        // And it is looked for again, with three chances again.
        var missed = await NextAsync(domain, DomainRecordResult.Missing);
        Assert.Equal((OrganizationDomainState.Verified, 1), (missed.State, missed.FailedChecks));
    }

    // --- The service ---------------------------------------------------------------------------

    [RelationalFact]
    public async Task TheService_RepeatsTheRounds_AfterAFailure_AndStopsAtOnce()
    {
        using var panel = await PanelAsync();
        var domain = await VerifiedAsync(panel);
        var rounds = 0;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hosts.Records.Answer(domain.RecordName, async ct =>
        {
            asked.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return DomainRecordResult.Found;
        });
        _clock.UtcNow = domain.NextCheckAt!.Value;
        var failingOnce = new FailingOnceScopes(hosts.SqlServer.Services.GetRequiredService<IServiceScopeFactory>(), () => Interlocked.Increment(ref rounds));
        using var service = new OrganizationDomainReviewService(
            ActivatorUtilities.CreateInstance<OrganizationDomainReview>(hosts.SqlServer.Services, failingOnce, _clock), NullLogger<OrganizationDomainReviewService>.Instance)
        {
            Interval = TimeSpan.FromMilliseconds(20)
        };

        await service.StartAsync(CancellationToken.None);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // One round lasts as long as it needs: the next does not start.
        var during = rounds;
        await Task.Delay(200);
        Assert.Equal(during, rounds);
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(service.ExecuteTask!.IsCompleted);
    }

    /// <summary>The database is not there the first time.</summary>
    private sealed class FailingOnceScopes(IServiceScopeFactory scopes, Func<int> used) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => used() == 1 ? throw new InvalidOperationException("Unavailable.") : scopes.CreateScope();
    }

    [Fact]
    public void TheService_RunsInTheHost()
    {
        Assert.Contains(hosts.InMemory.Services.GetServices<IHostedService>(), service => service is OrganizationDomainReviewService);
    }

    // --- Time ----------------------------------------------------------------------------------

    private OrganizationDomainReview Review(WebApplicationFactory<Program>? host = null, IDomainRecords? records = null, string administratorEmail = ApplicationJoinHosts.AdministratorEmail,
        ILogger<OrganizationDomainReview>? logger = null) =>
        ActivatorUtilities.CreateInstance<OrganizationDomainReview>((host ?? hosts.SqlServer).Services, _clock, records ?? hosts.Records, logger ?? NullLogger<OrganizationDomainReview>.Instance,
            Options.Create(new OrganizationSettings { AdministratorEmail = administratorEmail }), Options.Create(new OidcSettings { PublicOrigin = HttpsAuthCenterFactory.Authority }));

    private Task<int> RunAsync(OrganizationDomainReview? review = null) => (review ?? Review()).RunDueAsync(CancellationToken.None);

    /// <summary>A round that stops while the DNS answers about the domain, after doing this.</summary>
    private async Task RunInterruptedAsync(OrganizationDomain domain, Func<Task>? meanwhile = null)
    {
        var (asked, _) = Hold(domain);
        using var stopping = new CancellationTokenSource();
        var reviewing = Review().RunDueAsync(stopping.Token);
        await asked.WaitAsync(TimeSpan.FromSeconds(30));
        if (meanwhile is not null)
            await meanwhile();
        await stopping.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reviewing.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    /// <summary>Goes to the next check of the domain, in which the DNS says this.</summary>
    private async Task<OrganizationDomain> NextAsync(OrganizationDomain domain, DomainRecordResult answer)
    {
        hosts.Records.Answer(domain.RecordName, answer);
        _clock.UtcNow = (await DomainAsync(domain)).NextCheckAt!.Value;
        Assert.Equal(1, await RunAsync());
        return await DomainAsync(domain);
    }

    /// <summary>Lets the time pass, with a round whenever one of these domains is due.</summary>
    private Task PassAsync(TimeSpan time, params OrganizationDomain[] domains) => PassAsync(time, Review(), domains);

    private async Task PassAsync(TimeSpan time, OrganizationDomainReview review, params OrganizationDomain[] domains)
    {
        var end = _clock.UtcNow + time;
        while (true)
        {
            var next = (await Task.WhenAll(domains.Select(DomainAsync))).Min(domain => domain.NextCheckAt);
            if (next is null || next > end)
                break;
            _clock.UtcNow = next.Value;
            Assert.InRange(await RunAsync(review), 1, domains.Length);
        }
        _clock.UtcNow = end;
    }

    /// <summary>The organization stops now, and comes back after this time.</summary>
    private async Task StoppedAsync(
        Panel panel, TimeSpan time, OrganizationStatusChange stop = OrganizationStatusChange.Suspension, OrganizationStatusChange back = OrganizationStatusChange.Reactivation)
    {
        await ChangeAsync(panel, stop);
        _clock.UtcNow += time;
        await ChangeAsync(panel, back);
    }

    private async Task ChangeAsync(Panel panel, OrganizationStatusChange change)
    {
        await using var scope = panel.Factory.Services.CreateAsyncScope();
        var changes = ActivatorUtilities.CreateInstance<OrganizationStatusChanges>(scope.ServiceProvider, _clock);
        Assert.True((await changes.ApplyAsync(panel.Organization, change, null, "Test", null, CancellationToken.None)).IsSuccess);
    }

    /// <summary>The DNS says nothing about the domain until the test does, or whoever asks gives up.</summary>
    private (Task Asked, TaskCompletionSource<DomainRecordResult> Answer) Hold(OrganizationDomain domain)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<DomainRecordResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        hosts.Records.Answer(domain.RecordName, ct =>
        {
            asked.TrySetResult();
            return answer.Task.WaitAsync(ct);
        });
        return (asked.Task, answer);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        for (var seen = Volatile.Read(ref target); seen < value; seen = Volatile.Read(ref target))
            Interlocked.CompareExchange(ref target, value, seen);
    }

    // --- Requests ------------------------------------------------------------------------------

    private Task<OrganizationPerson> PersonAsync() => CreatePersonAsync(hosts.SqlServer);

    /// <summary>An organization, in a database where no other has anything to check.</summary>
    private async Task<Panel> PanelAsync(params (OrganizationPerson Person, OrganizationMemberRole Role)[] members)
    {
        await InDatabaseAsync(hosts.SqlServer, db => db.OrganizationDomains.ExecuteUpdateAsync(setters => setters.SetProperty(domain => domain.NextCheckAt, (DateTime?)null)));
        var administrator = await PersonAsync();
        var organization = await CreateOrganizationAsync(hosts.SqlServer, administrator, members);
        return new Panel(hosts.SqlServer, await PanelClientAsync(hosts.SqlServer, administrator), administrator, organization);
    }

    /// <summary>A domain that the organization added and proved in its panel, today. The review starts there.</summary>
    private async Task<OrganizationDomain> VerifiedAsync(Panel panel, string? name = null)
    {
        var added = await DataAsync(await panel.Client.PostAsJsonAsync($"{panel.Route}/domains", new { name = name ?? $"{Guid.NewGuid():N}.example" }));
        var domain = await InDatabaseAsync(panel.Factory, db => db.OrganizationDomains.AsNoTracking().SingleAsync(item => item.Id == added.GetProperty("id").GetGuid()));
        hosts.Records.Publish(domain.RecordName, domain.RecordValue);
        await CheckedAsync(panel, domain);
        domain = await DomainAsync(domain);
        _clock.UtcNow = domain.AnsweredAt!.Value;
        return domain;
    }

    private static async Task CheckedAsync(Panel panel, OrganizationDomain domain) => await DataAsync(await panel.Client.PostAsync($"{panel.Route}/domains/{domain.Id}/check", null));

    /// <summary>Verified domains that are already due, from the one that waited longest, of which the DNS says this.</summary>
    private Task<List<OrganizationDomain>> SeedAsync(Panel panel, int count, Func<CancellationToken, Task<DomainRecordResult>> answer) => InDatabaseAsync(panel.Factory, async db =>
    {
        var now = _clock.UtcNow;
        var domains = Enumerable.Range(0, count).Select(number => new OrganizationDomain
        {
            Id = Guid.NewGuid(), OrganizationId = panel.Organization, Name = $"{Guid.NewGuid():N}.example", Token = Guid.NewGuid().ToString("N"),
            CreatedAt = now - Week, VerifiedAt = now - Week, AnsweredAt = now - Week, NextCheckAt = now.AddMinutes(number - count)
        }).ToList();
        domains.ForEach(domain => hosts.Records.Answer(domain.RecordName, answer));
        db.OrganizationDomains.AddRange(domains);
        await db.SaveChangesAsync();
        return domains;
    });

    /// <summary>An application in testing, open to whoever has an account.</summary>
    private static async Task<ExternalApp> RegisterAsync(Panel panel, string name, string url)
    {
        var (application, secret) = await RegisterApplicationAsync(panel.Client, panel.Organization, name, url: url);
        var id = application.GetProperty("id").GetGuid();
        var code = await InDatabaseAsync(panel.Factory, db => db.ApplicationSystems.Where(item => item.Id == id).Select(item => item.Code).SingleAsync());
        var app = new ExternalApp(id, code, application.GetProperty("clientId").GetString()!, secret, panel.Factory);
        await ConfigureAsync(app, settings => settings.RegistrationMode = ApplicationRegistrationMode.Open);
        return app;
    }

    private static async Task PromotedAsync(Panel panel, ExternalApp app)
    {
        await panel.Client.AddReauthenticationProofAsync(panel.Administrator.Password, "organization.application.promote");
        await DataAsync(await panel.Client.PostAsJsonAsync($"{panel.Route}/applications/{app.Id}/promote", new { connectionVersion = 0, version = 0 }));
    }

    // --- Data ----------------------------------------------------------------------------------

    private static string Json(object item) => JsonSerializer.Serialize(item);

    private Task<OrganizationDomain> DomainAsync(OrganizationDomain domain) =>
        InDatabaseAsync(hosts.SqlServer, db => db.OrganizationDomains.AsNoTracking().SingleAsync(item => item.Id == domain.Id));

    private Task<List<OrganizationDomain>> DomainsAsync(Panel panel) =>
        InDatabaseAsync(hosts.SqlServer, db => db.OrganizationDomains.AsNoTracking().Where(item => item.OrganizationId == panel.Organization).OrderBy(item => item.Name).ToListAsync());

    private async Task<(OrganizationDomainState State, int FailedChecks)> StateAsync(OrganizationDomain domain)
    {
        var stored = await DomainAsync(domain);
        return (stored.State, stored.FailedChecks);
    }

    /// <summary>What the panel says now of when it will be lost, which is something if it has misses.</summary>
    private async Task<DateTime?> LosesOnAsync(OrganizationDomain domain)
    {
        var stored = await InDatabaseAsync(hosts.SqlServer, db => db.OrganizationDomains.AsNoTracking().Include(item => item.Organization).SingleAsync(item => item.Id == domain.Id));
        var losesOn = OrganizationDomains.LosesOn(stored, stored.Organization, _clock.UtcNow);
        Assert.Equal(stored is { State: OrganizationDomainState.Verified, FailedChecks: > 0 }, losesOn is not null);
        return losesOn;
    }

    private Task SetAsync(OrganizationDomain domain, Action<OrganizationDomain> change) => InDatabaseAsync(hosts.SqlServer, async db =>
    {
        change(await db.OrganizationDomains.SingleAsync(item => item.Id == domain.Id));
        return await db.SaveChangesAsync();
    });

    private static Task<string> StoredAsync(ExternalApp app) => InDatabaseAsync(app.Host, async db => Json(new
    {
        Application = await db.ApplicationSystems.AsNoTracking().SingleAsync(item => item.Id == app.Id),
        Client = await db.OAuthClients.AsNoTracking().SingleAsync(item => item.ApplicationSystemId == app.Id)
    }));

    private static Task<string> NameAsync(Panel panel) => InDatabaseAsync(panel.Factory, db => db.Organizations.Where(item => item.Id == panel.Organization).Select(item => item.Name).SingleAsync());

    private static Task<List<AuditLog>> AuditAsync(Panel panel) =>
        InDatabaseAsync(panel.Factory, db => db.AuditLogs.AsNoTracking().Where(item => item.OrganizationId == panel.Organization).ToListAsync());

    private async Task<IReadOnlyList<OutboxMail>> FirstMissMailsAsync(OrganizationDomain domain)
    {
        await using var scope = hosts.SqlServer.Services.CreateAsyncScope();
        return (await OutboxMail.ReadAsync(scope.ServiceProvider)).Where(mail => mail.ApplicationName == $"No encontramos el registro de {domain.Name}").ToList();
    }

    /// <summary>What was queued about the loss of the domain.</summary>
    private async Task<IReadOnlyList<OutboxMail>> LossMailsAsync(OrganizationDomain domain)
    {
        await using var scope = hosts.SqlServer.Services.CreateAsyncScope();
        return (await OutboxMail.ReadAsync(scope.ServiceProvider)).Where(mail => mail.ApplicationName == $"El dominio {domain.Name} dejó de estar comprobado").ToList();
    }
}
