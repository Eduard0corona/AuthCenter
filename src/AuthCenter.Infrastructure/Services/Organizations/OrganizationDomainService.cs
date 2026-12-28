using System.Security.Cryptography;
using AuthCenter.Application.Common;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Requests.Organizations;
using AuthCenter.Contracts.Responses.Organizations;
using AuthCenter.Domain.Common;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using AuthCenter.Infrastructure.Persistence;
using AuthCenter.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services.Organizations;

public sealed class OrganizationDomainService(
    AuthCenterDbContext db,
    OrganizationChanges changes,
    IDomainRecords records,
    IDateTimeProvider clock,
    IOptions<OrganizationSettings> options) : IOrganizationDomainService
{
    private const string TokenCharacters = "abcdefghijklmnopqrstuvwxyz234567";
    private static readonly TimeSpan CheckInterval = TimeSpan.FromDays(7);

    private static readonly (string Code, string Message) NotFound = ("DOMAIN_NOT_FOUND", "Domain not found in this organization.");

    private readonly OrganizationSettings _settings = options.Value;

    public async Task<OrganizationDomainListDto> GetAsync(OrganizationAccess access, CancellationToken ct = default)
    {
        var domains = await DomainsOf(access).AsNoTracking().OrderBy(domain => domain.Name).ToListAsync(ct);
        return new OrganizationDomainListDto
        {
            Domains = domains.Select(ToDto).ToList(),
            CanAdd = access.Role == OrganizationMemberRole.Administrator
                && domains.Count < _settings.MaxDomains
                && await db.Organizations.AnyAsync(organization => organization.Id == access.OrganizationId && organization.Status == OrganizationStatus.Active, ct)
        };
    }

    public Task<OperationResult<OrganizationDomainDto>> AddAsync(OrganizationAccess access, AddOrganizationDomainRequest request, CancellationToken ct = default) =>
        changes.RunAsync(access, async () =>
        {
            var name = DomainNames.Normalize(request.Name)!;
            if (await DomainsOf(access).AnyAsync(domain => domain.Name == name, ct))
                return Failure("DOMAIN_ALREADY_ADDED", "The organization already has this domain.");
            if (await DomainsOf(access).CountAsync(ct) >= _settings.MaxDomains)
                return Failure("DOMAIN_LIMIT_REACHED", $"An organization can have at most {_settings.MaxDomains} domains.");

            var domain = new OrganizationDomain
            {
                Id = Guid.NewGuid(),
                OrganizationId = access.OrganizationId,
                Name = name,
                Token = RandomNumberGenerator.GetString(TokenCharacters, OrganizationDomain.TokenLength),
                CreatedAt = clock.UtcNow
            };
            db.OrganizationDomains.Add(domain);
            Audit("ORGANIZATION_DOMAIN_ADDED", access, domain, new { domain.Name });
            await db.SaveChangesAsync(ct);
            return OperationResult<OrganizationDomainDto>.Success(ToDto(domain));
        }, ct);

    public async Task<OperationResult<OrganizationDomainDto>> CheckAsync(OrganizationAccess access, Guid domainId, CancellationToken ct = default)
    {
        if (await DomainsOf(access).AsNoTracking().SingleOrDefaultAsync(domain => domain.Id == domainId, ct) is not { } asked)
            return Failure(NotFound.Code, NotFound.Message);

        // Before the change starts: it may take seconds, and nothing waits for it.
        switch (await records.FindTxtAsync(asked.RecordName, asked.RecordValue, ct))
        {
            case DomainRecordResult.Missing:
                return Failure("DOMAIN_RECORD_NOT_FOUND", $"The DNS does not have the TXT record of {asked.RecordName} with the value of this organization yet.");
            case DomainRecordResult.NoAnswer:
                return Failure("DOMAIN_LOOKUP_FAILED", "The DNS did not answer. Nothing changed; try again later.");
        }

        return await changes.RunAsync(access, async () =>
        {
            if (await DomainsOf(access).SingleOrDefaultAsync(domain => domain.Id == domainId, ct) is not { } domain)
                return Failure(NotFound.Code, NotFound.Message);

            var from = domain.State;
            var now = clock.UtcNow;
            if (from != OrganizationDomainState.Verified)
            {
                if (await IsHeldBySuspendedAsync(domain.Name, ct))
                    return Failure("DOMAIN_UNAVAILABLE", "This domain cannot be verified at the moment.");
                domain.VerifiedAt = now;
                domain.LostAt = null;
            }
            domain.FailedChecks = 0;
            domain.AnsweredAt = now;
            domain.NextCheckAt = now + CheckInterval;
            Audit("ORGANIZATION_DOMAIN_VERIFIED", access, domain, new { domain.Name, from = from.ToString() });
            await db.SaveChangesAsync(ct);
            return OperationResult<OrganizationDomainDto>.Success(ToDto(domain));
        }, ct);
    }

    public async Task<OperationResult> RemoveAsync(OrganizationAccess access, Guid domainId, CancellationToken ct = default)
    {
        var result = await changes.RunAsync(access, async () =>
        {
            if (await DomainsOf(access).SingleOrDefaultAsync(domain => domain.Id == domainId, ct) is not { } domain)
                return Failure(NotFound.Code, NotFound.Message);
            if (await ApplicationsThatNeedAsync(domain, ct) is { Count: > 0 } applications)
                return Failure("DOMAIN_IN_USE", $"Applications in production need this domain: {string.Join(", ", applications)}.");

            db.OrganizationDomains.Remove(domain);
            Audit("ORGANIZATION_DOMAIN_REMOVED", access, domain, new { domain.Name, from = domain.State.ToString() });
            await db.SaveChangesAsync(ct);
            return OperationResult<OrganizationDomainDto>.Success(ToDto(domain));
        }, ct);
        return result.IsSuccess ? OperationResult.Success() : OperationResult.Failure(result.ErrorCode, result.Message, result.Details);
    }

    private IQueryable<OrganizationDomain> DomainsOf(OrganizationAccess access) =>
        db.OrganizationDomains.Where(domain => domain.OrganizationId == access.OrganizationId);

    /// <summary>
    /// Whether a suspended organization proved this domain, one above it or one below it: it may not go
    /// on in another organization. Those it only added do not count, or adding a domain would block its owner.
    /// </summary>
    private Task<bool> IsHeldBySuspendedAsync(string name, CancellationToken ct)
    {
        var labels = name.Split('.');
        var itAndThoseAbove = labels.Select((_, index) => string.Join('.', labels[index..])).ToList();
        var below = $".{name}";
        return db.OrganizationDomains.AnyAsync(domain =>
            domain.Organization.Status == OrganizationStatus.Suspended && domain.VerifiedAt != null &&
            (itAndThoseAbove.Contains(domain.Name) || domain.Name.EndsWith(below)), ct);
    }

    /// <summary>
    /// The names of the applications in production with an address in this domain and in no other
    /// verified one. Those that are off count, because they can be turned on; and so does a domain that
    /// was lost, because it is the one to recover.
    /// </summary>
    private async Task<List<string>> ApplicationsThatNeedAsync(OrganizationDomain domain, CancellationToken ct)
    {
        // It never let anything into production.
        if (domain.State == OrganizationDomainState.Pending)
            return [];
        var others = (await db.OrganizationDomains.AsNoTracking().Where(item => item.OrganizationId == domain.OrganizationId && item.Id != domain.Id).ToListAsync(ct))
            .Where(item => item.State == OrganizationDomainState.Verified).Select(item => item.Name).ToList();
        var clients = await db.OAuthClients.AsNoTracking().Include(client => client.ApplicationSystem).ThenInclude(application => application.BrandingSettings)
            .Where(client => client.ApplicationSystem.OrganizationId == domain.OrganizationId)
            .OrderBy(client => client.ApplicationSystem.Name)
            .ToListAsync(ct);
        return clients
            .Where(client => !ExternalApplications.IsInTesting(client.ApplicationSystem) && ProductionRules.Addresses(client, client.ApplicationSystem.BrandingSettings)
                .Any(address => ProductionRules.DomainOf(address, [domain.Name]) is not null && ProductionRules.DomainOf(address, others) is null))
            .Select(client => client.ApplicationSystem.Name)
            .ToList();
    }

    private void Audit(string action, OrganizationAccess access, OrganizationDomain domain, object metadata) =>
        db.AddAudit(action, access.OrganizationId, access.UserId, nameof(OrganizationDomain), domain.Id, metadata, clock.UtcNow);

    private static OperationResult<OrganizationDomainDto> Failure(string code, string message) => OperationResult<OrganizationDomainDto>.Failure(code, message);

    private static OrganizationDomainDto ToDto(OrganizationDomain domain) => new()
    {
        Id = domain.Id,
        Name = domain.Name,
        RecordName = domain.RecordName,
        RecordValue = domain.RecordValue,
        State = domain.State.ToString(),
        VerifiedAt = domain.VerifiedAt,
        LostAt = domain.LostAt,
        FailedChecks = domain.FailedChecks,
        NextCheckAt = domain.NextCheckAt
    };
}
