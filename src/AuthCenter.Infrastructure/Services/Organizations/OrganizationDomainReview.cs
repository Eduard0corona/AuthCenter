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
/// Looks again, every week, for the record of each proven domain. After three misses in a row the domain
/// no longer counts as proven and the organization hears of it; its applications go on as they were.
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

    /// <summary>What whoever claims a check has for it, before another one may repeat it.</summary>
    private static readonly TimeSpan ClaimDuration = TimeSpan.FromHours(1);

    /// <summary>A check that is later than this was not made because the review was stopped, or had nobody to ask for.</summary>
    private static readonly TimeSpan Lateness = TimeSpan.FromDays(3);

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

        var (saved, loss) = await SaveAsync(db, listed, claim, answer, ct);
        if (loss is null)
            return saved;
        try
        {
            await NotifyAsync(scope.ServiceProvider.GetRequiredService<IEmailService>(), db, loss);
        }
        catch (Exception exception)
        {
            LogUntold(exception, listed);
        }
        return saved;
    }

    /// <summary>No other round looks at a domain that was lost: whoever reads the log has to tell.</summary>
    private void LogUntold(Exception exception, OrganizationDomain domain) =>
        logger.LogError(exception, "Organization {OrganizationId} may have lost the domain {DomainId} without anybody being told.", domain.OrganizationId, domain.Id);

    /// <summary>
    /// Takes the check for this instance by putting it off, unless it was done or taken since it was listed.
    /// The version stays as it is: whoever is changing the domain meanwhile has nothing to do with this.
    /// If nobody asked for a while, the silence of the DNS starts again: it is not known to be longer.
    /// </summary>
    /// <returns>Until when; it also tells this claim from any other. Null if it was not taken.</returns>
    private async Task<DateTime?> ClaimAsync(AuthCenterDbContext db, OrganizationDomain listed, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var until = now + ClaimDuration;
        var claimed = await db.OrganizationDomains
            .Where(domain => domain.Id == listed.Id && domain.NextCheckAt == listed.NextCheckAt)
            .ExecuteUpdateAsync(setters =>
            {
                setters.SetProperty(domain => domain.NextCheckAt, until);
                if (now - listed.NextCheckAt > Lateness)
                    setters.SetProperty(domain => domain.AnsweredAt, now - OrganizationDomains.CheckInterval);
            }, ct);
        return claimed == 1 ? until : null;
    }

    private sealed record Loss(
        DateTime At, Guid OrganizationId, string OrganizationName, string DomainName, bool IsCovered, bool BySilence,
        IReadOnlyList<string> Applications, IReadOnlyList<(string Email, string Name)> Administrators);

    private async Task<(bool Saved, Loss? Loss)> SaveAsync(AuthCenterDbContext db, OrganizationDomain listed, DateTime claim, DomainRecordResult answer, CancellationToken ct)
    {
        Loss? loss = null;
        try
        {
            return (await db.RunRetriableAsync(AttemptAsync), loss);
        }
        // It may have been saved, and only the answer lost.
        catch (Exception exception) when (loss is not null)
        {
            LogUntold(exception, listed);
            throw;
        }

        async Task<bool> AttemptAsync()
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await OrganizationLock.AcquireAsync(db, listed.OrganizationId, ct);
            var domain = await db.OrganizationDomains.Include(item => item.Organization).SingleOrDefaultAsync(item => item.Id == listed.Id, ct);
            // Made by the attempt before, of whose commit only the answer was lost: it has to be told.
            if (loss is not null && domain?.LostAt == loss.At)
                return true;

            loss = null;
            // Removed, suspended or checked by somebody else while the DNS answered: this says nothing of how it is now.
            if (domain is not { State: OrganizationDomainState.Verified, Organization.Status: OrganizationStatus.Active } || domain.NextCheckAt != claim)
                return false;

            var now = clock.UtcNow;
            Apply(domain, answer, now);
            if (domain.State == OrganizationDomainState.Lost)
            {
                loss = await LossOfAsync(db, domain, answer, now, ct);
                db.AddAudit("ORGANIZATION_DOMAIN_LOST", domain.OrganizationId, null, nameof(OrganizationDomain), domain.Id, new { domain.Name, applications = loss.Applications }, now);
            }
            await db.SaveChangesAsync(ct);
            // Not left half way when the service stops: what is made is told.
            await transaction.CommitAsync(CancellationToken.None);
            return true;
        }
    }

    private static void Apply(OrganizationDomain domain, DomainRecordResult answer, DateTime now)
    {
        if (answer != DomainRecordResult.NoAnswer)
            domain.AnsweredAt = now;
        else if (now < OrganizationDomains.SilenceCountsFrom(domain, domain.Organization))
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

    private static async Task<Loss> LossOfAsync(AuthCenterDbContext db, OrganizationDomain domain, DomainRecordResult answer, DateTime now, CancellationToken ct)
    {
        var administrators = await OrganizationMemberships.ActiveAdministrators(db).AsNoTracking()
            .Where(member => member.OrganizationId == domain.OrganizationId && member.User.Email != null)
            .Select(member => new { member.User.Email, member.User.FullName })
            .ToListAsync(ct);
        return new Loss(now, domain.OrganizationId, domain.Organization.Name, domain.Name,
            await OrganizationDomains.IsCoveredByAnotherAsync(db, domain, ct), answer == DomainRecordResult.NoAnswer,
            await OrganizationDomains.ApplicationsThatNeedAsync(db, domain, ct),
            administrators.Select(member => (member.Email!, member.FullName)).ToList());
    }

    /// <summary>The loss is already made: neither a failed email nor stopping the service undoes it, or leaves the others without theirs.</summary>
    private async Task NotifyAsync(IEmailService email, AuthCenterDbContext db, Loss loss)
    {
        var origin = oidc.Value.NormalizedPublicOrigin;
        var told = $"AuthCenter buscó tres veces seguidas el registro que demuestra que el dominio {loss.DomainName} es de la empresa «{loss.OrganizationName}» y no pudo encontrarlo, " +
            $"así que ya no cuenta como comprobado. {EffectOn(loss.Applications)} " +
            (loss.IsCovered ? "" : "Mientras tanto, el dominio no sirve para añadir direcciones ni para pasar aplicaciones a producción. ") +
            (loss.BySilence ? "El DNS del dominio no contesta. " : "");
        foreach (var (address, name) in loss.Administrators)
        {
            await SendAsync(address, name,
                loss.BySilence
                    ? "Para recuperarlo, revísalo con quien lo administra y después pulsa «Comprobar» en Dominios."
                    : "Para recuperarlo, vuelve a poner el registro y pulsa «Comprobar» en Dominios.",
                $"{origin}/empresas/{loss.OrganizationId}/dominios", "Abrir Dominios");
        }

        // There may be none while self-service is off. Whoever is both already has theirs.
        var administrator = options.Value.AdministratorEmail;
        if (!string.IsNullOrWhiteSpace(administrator) && !loss.Administrators.Any(member => string.Equals(member.Email, administrator, StringComparison.OrdinalIgnoreCase)))
        {
            // The panel of the organization is not open to them.
            await SendAsync(administrator, "administrador de AuthCenter",
                loss.BySilence
                    ? "Quien administra la empresa puede recuperarlo si lo revisa con quien lleva ese DNS y después pulsa «Comprobar» en Dominios."
                    : "Quien administra la empresa puede recuperarlo si vuelve a poner el registro y pulsa «Comprobar» en Dominios.",
                $"{origin}/admin-v2/organizations/{loss.OrganizationId}", "Ver la empresa");
        }

        async Task SendAsync(string address, string name, string whatToDo, string url, string label)
        {
            try
            {
                await email.SendNotificationAsync(address, name, $"El dominio {loss.DomainName} dejó de estar comprobado", told + whatToDo, url, label, EmailLanguage.Spanish, CancellationToken.None);
            }
            catch (Exception exception)
            {
                // A message that could not be saved would be tried again with each of the next ones.
                db.ChangeTracker.Clear();
                logger.LogError(exception, "Could not queue an email about a domain that organization {OrganizationId} lost.", loss.OrganizationId);
            }
        }
    }

    private static string EffectOn(IReadOnlyList<string> applications) => applications switch
    {
        [] => "Ninguna aplicación en producción depende de él: todo sigue funcionando igual.",
        [var name] => $"La aplicación «{name}», que está en producción, usa el dominio. Sigue igual que antes y nadie deja de poder entrar.",
        _ => $"Estas aplicaciones en producción usan el dominio: «{string.Join("», «", applications)}». Siguen igual que antes y nadie deja de poder entrar."
    };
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
