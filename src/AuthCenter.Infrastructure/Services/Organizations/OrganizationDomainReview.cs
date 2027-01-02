using System.Globalization;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>
/// Looks again, every week, for the record of each proven domain. The organization hears of the first miss,
/// in time to put the record back. After three in a row the domain no longer counts as proven and it hears
/// of that too; its applications go on as they were.
/// Safe with several instances: each check is claimed by one.
/// </summary>
public sealed class OrganizationDomainReview(
    IServiceScopeFactory scopeFactory,
    IDomainRecords records,
    IDateTimeProvider clock,
    IOptions<OrganizationSettings> options,
    IOptions<OidcSettings> oidc,
    ILogger<OrganizationDomainReview> logger)
{
    // With no answer to any of them, at most 9 seconds each, a round takes a minute and a half.
    private const int BatchSize = 50;
    private const int AtOnce = 5;

    private static readonly CultureInfo Spanish = CultureInfo.GetCultureInfo("es");

    /// <summary>What whoever claims a check has for it, before another one may repeat it.</summary>
    private static readonly TimeSpan ClaimDuration = TimeSpan.FromHours(1);

    /// <summary>One round over the domains that are due, those that waited longest first.</summary>
    /// <returns>How many got a result.</returns>
    public async Task<int> RunDueAsync(CancellationToken ct)
    {
        List<OrganizationDomain> due;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
            if (!db.Database.IsRelational())
                return 0;
            var now = clock.UtcNow;
            due = await db.OrganizationDomains.AsNoTracking()
                .Where(domain => domain.VerifiedAt != null && domain.LostAt == null && domain.NextCheckAt <= now && domain.Organization.Status == OrganizationStatus.Active)
                .OrderBy(domain => domain.NextCheckAt)
                .Take(BatchSize)
                .ToListAsync(ct);
        }

        var reviewed = 0;
        await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = ct }, async (domain, token) =>
        {
            try
            {
                if (await ReviewAsync(domain, token))
                    Interlocked.Increment(ref reviewed);
            }
            // Only stopping the service cancels a check. A timeout is a cancellation too, and a failure of this domain alone.
            catch (Exception exception) when (!ct.IsCancellationRequested)
            {
                logger.LogError(exception, "The check of the domain {DomainId} failed.", domain.Id);
            }
        });
        return reviewed;
    }

    private async Task<bool> ReviewAsync(OrganizationDomain listed, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuthCenterDbContext>();
        if (await ClaimAsync(db, listed, ct) is not { } claim)
            return false;

        // With nothing open in the database: it may take seconds.
        var answer = await records.FindTxtAsync(listed.RecordName, listed.RecordValue, ct);

        var (saved, news) = await SaveAsync(db, listed, claim, answer, ct);
        if (news is null)
            return saved;
        try
        {
            await NotifyAsync(scope.ServiceProvider.GetRequiredService<IEmailService>(), db, news);
        }
        catch (Exception exception)
        {
            LogUntold(exception, listed, news);
        }
        return saved;
    }

    /// <summary>No other round tells of the same: whoever reads the log has to.</summary>
    private void LogUntold(Exception exception, OrganizationDomain domain, News news)
    {
        if (news.LosesOn is null)
            logger.LogError(exception, "Organization {OrganizationId} may have lost the domain {DomainId} without anybody being told.", domain.OrganizationId, domain.Id);
        else
            logger.LogError(exception, "Organization {OrganizationId} was not told that the check of the domain {DomainId} failed.", domain.OrganizationId, domain.Id);
    }

    /// <summary>
    /// Takes the check for this instance by putting it off, unless it was done or taken since it was listed.
    /// The version stays as it is: whoever is changing the domain meanwhile has nothing to do with this.
    /// What it notes of the last answer leaves out the time in which nobody asked.
    /// </summary>
    /// <returns>Until when; it also tells this claim from any other. Null if it was not taken.</returns>
    private async Task<DateTime?> ClaimAsync(AuthCenterDbContext db, OrganizationDomain listed, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var until = now + ClaimDuration;
        var answeredAt = OrganizationDomains.AnsweredAtIfAsked(listed, now);
        var claimed = await db.OrganizationDomains
            .Where(domain => domain.Id == listed.Id && domain.NextCheckAt == listed.NextCheckAt)
            .ExecuteUpdateAsync(setters => setters.SetProperty(domain => domain.NextCheckAt, until).SetProperty(domain => domain.AnsweredAt, answeredAt), ct);
        return claimed == 1 ? until : null;
    }

    /// <param name="LosesOn">When it will be lost if nothing changes, for a first miss. Null if it is lost.</param>
    private sealed record News(
        DateTime At, DateTime? LosesOn, Guid OrganizationId, string OrganizationName, string DomainName, bool IsCovered, bool BySilence,
        SignInEffect SignIn, IReadOnlyList<string> Applications, IReadOnlyList<(string Email, string Name)> Administrators);

    /// <summary>What the loss does to the people of the domain when they sign in with the provider of the organization.</summary>
    private enum SignInEffect
    {
        None,
        NotOffered,

        /// <summary>And they had to.</summary>
        NotRequired
    }

    private async Task<(bool Saved, News? News)> SaveAsync(AuthCenterDbContext db, OrganizationDomain listed, DateTime claim, DomainRecordResult answer, CancellationToken ct)
    {
        News? news = null;
        var isSent = false;
        try
        {
            return (await db.RunRetriableAsync(AttemptAsync), news);
        }
        // It may have been saved, and only the answer lost.
        catch (Exception exception) when (isSent)
        {
            LogUntold(exception, listed, news!);
            throw;
        }

        async Task<bool> AttemptAsync()
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await OrganizationLock.AcquireAsync(db, listed.OrganizationId, ct);
            var domain = await db.OrganizationDomains.Include(item => item.Organization).SingleOrDefaultAsync(item => item.Id == listed.Id, ct);
            // Made by the attempt before, of whose commit only the answer was lost: it has to be told.
            if (news is not null && domain is not null && IsMade(domain, news))
                return true;

            (news, isSent) = (null, false);
            // Removed, suspended or checked by somebody else while the DNS answered: this says nothing of how it is now.
            if (domain is not { State: OrganizationDomainState.Verified, Organization.Status: OrganizationStatus.Active } || domain.NextCheckAt != claim)
                return false;

            var (now, missesBefore) = (clock.UtcNow, domain.FailedChecks);
            Apply(domain, answer, now);
            if (domain.State == OrganizationDomainState.Lost || (missesBefore, domain.FailedChecks) == (0, 1))
                news = await NewsOfAsync(db, domain, answer, now, ct);
            if (domain.State == OrganizationDomainState.Lost)
                db.AddAudit("ORGANIZATION_DOMAIN_LOST", domain.OrganizationId, null, nameof(OrganizationDomain), domain.Id, new { domain.Name, applications = news!.Applications }, now);
            await db.SaveChangesAsync(ct);
            isSent = news is not null;
            // Not left half way when the service stops: what is made is told.
            await transaction.CommitAsync(CancellationToken.None);
            return true;
        }
    }

    private static bool IsMade(OrganizationDomain domain, News news) => news.LosesOn is null
        ? domain.LostAt == news.At
        : domain.FailedChecks == 1 && domain.NextCheckAt == news.At + OrganizationDomains.CheckInterval;

    private static void Apply(OrganizationDomain domain, DomainRecordResult answer, DateTime now)
    {
        if (answer != DomainRecordResult.NoAnswer)
            domain.AnsweredAt = now;
        else if (now < OrganizationDomains.SilenceCountsFrom(domain.AnsweredAt!.Value, domain.Organization))
        {
            domain.NextCheckAt = now + OrganizationDomains.RetryInterval;
            return;
        }

        domain.FailedChecks = answer == DomainRecordResult.Found ? 0 : domain.FailedChecks + 1;
        if (domain.FailedChecks < OrganizationDomains.MissesToLose)
            domain.NextCheckAt = now + OrganizationDomains.CheckInterval;
        else
            (domain.LostAt, domain.NextCheckAt) = (now, null);
    }

    private async Task<News> NewsOfAsync(AuthCenterDbContext db, OrganizationDomain domain, DomainRecordResult answer, DateTime now, CancellationToken ct)
    {
        var administrators = await OrganizationMemberships.ActiveAdministrators(db).AsNoTracking()
            .Where(member => member.OrganizationId == domain.OrganizationId && member.User.Email != null)
            .Select(member => new { member.User.Email, member.User.FullName })
            .ToListAsync(ct);
        var isCovered = await OrganizationDomains.IsCoveredByAnotherAsync(db, domain, ct);
        var signIn = isCovered || await OrganizationSignOnRules.LiveAsync(db, options.Value, domain.OrganizationId, ct) is null
            ? SignInEffect.None
            : await db.OrganizationSignOns.AnyAsync(signOn => signOn.OrganizationId == domain.OrganizationId && signOn.IsRequired, ct) ? SignInEffect.NotRequired : SignInEffect.NotOffered;
        return new News(now, OrganizationDomains.LosesOn(domain, domain.Organization, now), domain.OrganizationId, domain.Organization.Name, domain.Name,
            isCovered, answer == DomainRecordResult.NoAnswer, signIn,
            await OrganizationDomains.ApplicationsThatNeedAsync(db, domain, ct),
            administrators.Select(member => (member.Email!, member.FullName)).ToList());
    }

    /// <summary>It is already made: neither a failed email nor stopping the service undoes it, or leaves the others without theirs.</summary>
    private async Task NotifyAsync(IEmailService email, AuthCenterDbContext db, News news)
    {
        var origin = oidc.Value.NormalizedPublicOrigin;
        if (news.LosesOn is { } losesOn)
        {
            var warning = $"AuthCenter comprueba cada semana que {news.DomainName} es de {news.OrganizationName}, " +
                (news.BySilence ? "y el DNS del dominio lleva un mes sin contestar. " : "y esta vez no encontró el registro. ") +
                "No ha cambiado nada: tus aplicaciones siguen igual. " +
                $"Si sigue sin {(news.BySilence ? "contestar" : "aparecer")}, el {losesOn.ToString("d 'de' MMMM 'de' yyyy", Spanish)} dejará de contar como comprobado" +
                (news.IsCovered ? "." : " y no podrás añadir direcciones suyas.");
            foreach (var (address, name) in news.Administrators)
                await SendAsync(address, name, $"No encontramos el registro de {news.DomainName}", warning, $"{origin}/empresas/{news.OrganizationId}/dominios", "Abrir Dominios");
            return;
        }

        var subject = $"El dominio {news.DomainName} dejó de estar comprobado";
        var told = $"AuthCenter buscó el registro que demuestra que el dominio {news.DomainName} es de la empresa «{news.OrganizationName}» y no pudo encontrarlo, " +
            $"así que ya no cuenta como comprobado. {AboutApplications(news.Applications, news.SignIn)} " +
            AboutSignIn(news.DomainName, news.SignIn) +
            (news.IsCovered ? "" : "Mientras tanto, el dominio no sirve para añadir direcciones ni para pasar aplicaciones a producción. ") +
            (news.BySilence ? "El DNS del dominio no contesta. " : "");
        foreach (var (address, name) in news.Administrators)
        {
            await SendAsync(address, name, subject, told +
                (news.BySilence
                    ? "Para recuperarlo, revísalo con quien lo administra y después pulsa «Comprobar» en Dominios."
                    : "Para recuperarlo, vuelve a poner el registro y pulsa «Comprobar» en Dominios."),
                $"{origin}/empresas/{news.OrganizationId}/dominios", "Abrir Dominios");
        }

        // There may be none while self-service is off. Whoever is both already has theirs.
        var administrator = options.Value.AdministratorEmail;
        if (!string.IsNullOrWhiteSpace(administrator) && !news.Administrators.Any(member => string.Equals(member.Email, administrator, StringComparison.OrdinalIgnoreCase)))
        {
            // The panel of the organization is not open to them.
            await SendAsync(administrator, "administrador de AuthCenter", subject, told +
                (news.BySilence
                    ? "Quien administra la empresa puede recuperarlo si lo revisa con quien lleva ese DNS y después pulsa «Comprobar» en Dominios."
                    : "Quien administra la empresa puede recuperarlo si vuelve a poner el registro y pulsa «Comprobar» en Dominios."),
                $"{origin}/admin-v2/organizations/{news.OrganizationId}", "Ver la empresa");
        }

        async Task SendAsync(string address, string name, string subject, string detail, string url, string label)
        {
            try
            {
                await email.SendNotificationAsync(address, name, subject, detail, url, label, EmailLanguage.Spanish, CancellationToken.None);
            }
            catch (Exception exception)
            {
                // A message that could not be saved would be tried again with each of the next ones.
                db.ChangeTracker.Clear();
                logger.LogError(exception, "Could not queue an email about a domain of organization {OrganizationId}.", news.OrganizationId);
            }
        }
    }

    /// <summary>That nobody is left outside is only said when nobody is: whoever entered with the provider may have no other way yet.</summary>
    private static string AboutApplications(IReadOnlyList<string> applications, SignInEffect signIn) => applications switch
    {
        [] => $"Ninguna aplicación en producción depende de él{(signIn == SignInEffect.None ? ": todo sigue funcionando igual" : "")}.",
        [var name] => $"La aplicación «{name}», que está en producción, usa el dominio. Sigue igual que antes{(signIn == SignInEffect.None ? " y nadie deja de poder entrar" : "")}.",
        _ => $"Estas aplicaciones en producción usan el dominio: «{string.Join("», «", applications)}». Siguen igual que antes{(signIn == SignInEffect.None ? " y nadie deja de poder entrar" : "")}."
    };

    private static string AboutSignIn(string domain, SignInEffect signIn) => signIn == SignInEffect.None
        ? ""
        : $"Las personas con correo de {domain} dejan de entrar con el inicio de sesión de la empresa{(signIn == SignInEffect.NotRequired ? ", que ya no se les exige," : "")} y vuelven a entrar de la forma normal. ";
}

/// <summary>Repeats <see cref="OrganizationDomainReview"/>, one round after the other.</summary>
public sealed class OrganizationDomainReviewService(OrganizationDomainReview review, ILogger<OrganizationDomainReviewService> logger) : BackgroundService
{
    internal TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (await review.RunDueAsync(stoppingToken) is > 0 and var reviewed)
                    logger.LogInformation("Checked again {Count} domains of organizations", reviewed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "The review of the domains of organizations failed");
            }
        }
    }
}
