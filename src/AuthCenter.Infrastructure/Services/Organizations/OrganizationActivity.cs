using System.Buffers.Binary;
using System.Buffers.Text;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Application.Models;
using AuthCenter.Contracts.Responses.Organizations;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>
/// The closed list of what an organization sees of the audit trail: which events, whom each may name and
/// which of its fields. What is not here is not shown, whatever organization it carries.
/// </summary>
internal static class OrganizationActivity
{
    internal enum Naming
    {
        /// <summary>Of no one, or of no one that can be told.</summary>
        Nobody,
        /// <summary>Its administrator, whose name is not the organization's to know, or its own checks.</summary>
        AuthCenter,
        /// <summary>Is or was in the team: named while their account exists, and with their address while they are in it.</summary>
        Member,
        /// <summary>Of the application of the event: named with their address while they are in it, and without it if the organization withdrew them.</summary>
        Person
    }

    /// <param name="Actor">How to name whoever the event is of (<see cref="AuditLog.UserId"/>).</param>
    /// <param name="About">How to name whom it is about: the userId of its metadata or, without one, the same.</param>
    /// <param name="Detail">The one field of the metadata that is shown.</param>
    internal sealed record ShownEvent(string Kind, Naming Actor, Naming About = Naming.Nobody, string? Detail = null, bool Succeeded = true);

    internal static readonly IReadOnlyDictionary<string, ShownEvent> Shown = new Dictionary<string, ShownEvent>(StringComparer.Ordinal)
    {
        ["ORGANIZATION_CREATED"] = new("OrganizationCreated", Naming.Member),
        ["ORGANIZATION_CLOSED"] = new("OrganizationClosed", Naming.Member),
        ["ORGANIZATION_SUSPENDED"] = new("OrganizationSuspended", Naming.AuthCenter),
        ["ORGANIZATION_REACTIVATED"] = new("OrganizationReactivated", Naming.AuthCenter),
        ["ORGANIZATION_REOPENED"] = new("OrganizationReopened", Naming.AuthCenter),

        ["ORGANIZATION_ADMINISTRATOR_APPOINTED"] = new("AdministratorAppointed", Naming.AuthCenter, Naming.Member),
        ["ORGANIZATION_MEMBER_JOINED"] = new("MemberJoined", Naming.Member, Naming.Member, "role"),
        ["ORGANIZATION_MEMBER_ROLE_CHANGED"] = new("MemberRoleChanged", Naming.Member, Naming.Member, "to"),
        ["ORGANIZATION_MEMBER_REMOVED"] = new("MemberRemoved", Naming.Member, Naming.Member),

        ["ORGANIZATION_DOMAIN_ADDED"] = new("DomainAdded", Naming.Member, Detail: "Name"),
        ["ORGANIZATION_DOMAIN_VERIFIED"] = new("DomainVerified", Naming.Member, Detail: "Name"),
        ["ORGANIZATION_DOMAIN_LOST"] = new("DomainLost", Naming.AuthCenter, Detail: "Name"),
        ["ORGANIZATION_DOMAIN_REMOVED"] = new("DomainRemoved", Naming.Member, Detail: "Name"),

        ["ORGANIZATION_SIGN_ON_SAVED"] = new("SignOnSaved", Naming.Member),
        ["ORGANIZATION_SIGN_ON_DRAFT_DISCARDED"] = new("SignOnDraftDiscarded", Naming.Member),
        ["ORGANIZATION_SIGN_ON_TESTED"] = new("SignOnTested", Naming.Member),
        ["ORGANIZATION_SIGN_ON_ACTIVATED"] = new("SignOnActivated", Naming.Member),
        ["ORGANIZATION_SIGN_ON_CHANGED"] = new("SignOnChanged", Naming.Member),
        ["ORGANIZATION_SIGN_ON_DEACTIVATED"] = new("SignOnDeactivated", Naming.Member),

        ["ORGANIZATION_APPLICATION_CREATED"] = new("ApplicationCreated", Naming.Member),
        ["ORGANIZATION_APPLICATION_UPDATED"] = new("ApplicationUpdated", Naming.Member),
        ["ORGANIZATION_APPLICATION_CONNECTION_CHANGED"] = new("ApplicationConnectionChanged", Naming.Member),
        ["ORGANIZATION_APPLICATION_ACCESS_CHANGED"] = new("ApplicationAccessChanged", Naming.Member),
        ["ORGANIZATION_APPLICATION_APPEARANCE_CHANGED"] = new("ApplicationAppearanceChanged", Naming.Member),
        ["ORGANIZATION_APPLICATION_SECRET_ROTATED"] = new("ApplicationSecretRotated", Naming.Member),
        ["ORGANIZATION_APPLICATION_ACTIVATED"] = new("ApplicationActivated", Naming.Member),
        ["ORGANIZATION_APPLICATION_DEACTIVATED"] = new("ApplicationDeactivated", Naming.Member),
        ["ORGANIZATION_APPLICATION_PROMOTED"] = new("ApplicationPromoted", Naming.Member),

        // To whom is not told: the event does not have the address, so as not to outlive the invitation.
        ["ORGANIZATION_INVITATION_SENT"] = new("InvitationSent", Naming.Member, Detail: "role"),
        ["ORGANIZATION_INVITATION_CANCELED"] = new("InvitationCanceled", Naming.Member, Detail: "role"),
        ["ORGANIZATION_ROLE_CREATED"] = new("RoleCreated", Naming.Member, Detail: "role"),
        ["ORGANIZATION_ROLE_DELETED"] = new("RoleDeleted", Naming.Member, Detail: "role"),
        ["ORGANIZATION_PERSON_ROLES_CHANGED"] = new("PersonRolesChanged", Naming.Member, Naming.Person, "to"),
        ["ORGANIZATION_PERSON_REMOVED"] = new("PersonRemoved", Naming.Member, Naming.Person),

        // What a person does in an application names them only as that, even if they are in the team too.
        ["APPLICATION_JOINED"] = new("PersonJoined", Naming.Nobody, Naming.Person, "role"),
        ["APPLICATION_LEFT"] = new("PersonLeft", Naming.Nobody, Naming.Person),
        ["OAUTH_AUTHORIZATION_GRANTED"] = new("PersonEntered", Naming.Nobody, Naming.Person),
        // Neither why nor by whom: anybody can type the address of another.
        ["LOGIN_FAILED"] = new("SignInFailed", Naming.Nobody, Naming.Person, Succeeded: false),
        ["LOGIN_LOCKED_OUT"] = new("SignInFailed", Naming.Nobody, Naming.Person, Succeeded: false)
    };

    /// <summary>Somebody who was already in the application, or in the team, accepted an invitation, which is not joining nor changing their own role.</summary>
    internal const string InvitationAccepted = "InvitationAccepted";

    /// <summary>
    /// The events with something to do with an organization that are not shown to it. Signing out is not
    /// entering, and a consent alone is of somebody who is not in the application. That a person lacks a second
    /// factor is of their account: that one does not even carry the organization. And what its provider answers
    /// is not entering yet, which is what the organization is told.
    /// </summary>
    internal static readonly IReadOnlySet<string> Hidden = new HashSet<string>(StringComparer.Ordinal)
    {
        "APPLICATION_SIGNED_OUT", "OAUTH_CONSENT_REVOKED", "ORGANIZATION_SECOND_FACTOR_REQUIRED",
        "FEDERATION_LOGIN_STARTED", "FEDERATION_LOGIN_SUCCESS", "FEDERATION_LOGIN_FAILED", "FEDERATION_USER_JIT_PROVISIONED", "FEDERATION_IDENTITY_LINKED"
    };

    /// <summary>
    /// The organization that is told when this person fails to sign in to the application: its own, if they
    /// are in it now.
    /// </summary>
    public static Task<Guid?> ThatSeesFailuresOfAsync(AuthCenterDbContext db, Guid applicationSystemId, Guid userId, CancellationToken ct)
    {
        var people = ExternalApplications.People(db);
        return db.ApplicationSystems
            .Where(application => application.Id == applicationSystemId && application.OrganizationId != null &&
                people.Any(access => access.ApplicationSystemId == application.Id && access.UserId == userId))
            .Select(application => application.OrganizationId)
            .SingleOrDefaultAsync(ct);
    }

    /// <summary>
    /// The same by the address that somebody typed, for the failures that name nobody, and who is in the
    /// application with it. Again one query, whether there is an account or not.
    /// </summary>
    public static Task<FailureOf?> ThatSeesFailuresOfAsync(AuthCenterDbContext db, Guid applicationSystemId, string? normalizedEmail, CancellationToken ct) =>
        ExternalApplications.People(db)
            .Where(access => access.ApplicationSystemId == applicationSystemId && access.ApplicationSystem.OrganizationId != null && access.User.NormalizedEmail == normalizedEmail)
            .Select(access => new FailureOf(access.ApplicationSystem.OrganizationId!.Value, access.UserId))
            .SingleOrDefaultAsync(ct);

    internal sealed record FailureOf(Guid OrganizationId, Guid UserId);

    /// <summary>
    /// The place of an event in the list, which has an order even among those of one instant. It only says
    /// from where to go on, always in the list of whoever asks: one that was made up reaches nothing else.
    /// </summary>
    internal readonly record struct Position(DateTime At, Guid Id)
    {
        private const int Size = sizeof(long) + 16;

        public override string ToString()
        {
            Span<byte> bytes = stackalloc byte[Size];
            BinaryPrimitives.WriteInt64BigEndian(bytes, At.Ticks);
            Id.TryWriteBytes(bytes[sizeof(long)..]);
            return Base64Url.EncodeToString(bytes);
        }

        public static Position? Read(string text)
        {
            Span<byte> bytes = stackalloc byte[Size];
            // Longer ones do not fit, and whatever is not in its alphabet is refused.
            if (!Base64Url.IsValid(text, out var length) || length != Size || !Base64Url.TryDecodeFromChars(text, bytes, out _))
                return null;
            var ticks = BinaryPrimitives.ReadInt64BigEndian(bytes);
            return ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks
                ? null
                : new Position(new DateTime(ticks, DateTimeKind.Utc), new Guid(bytes[sizeof(long)..]));
        }
    }
}

public sealed class OrganizationActivityService(AuthCenterDbContext db) : IOrganizationActivityService
{
    private const int PageSize = 50;

    private static readonly string[] ShownActions = [.. OrganizationActivity.Shown.Keys];

    public async Task<OrganizationActivityDto?> GetAsync(OrganizationAccess access, Guid? applicationId, string? before, CancellationToken ct = default)
    {
        var applications = await db.ApplicationSystems.AsNoTracking()
            .Where(application => application.OrganizationId == access.OrganizationId)
            .Select(application => new Application(application.Id, application.Code, application.Name))
            .ToListAsync(ct);

        var events = db.AuditLogs.AsNoTracking().Where(audit => audit.OrganizationId == access.OrganizationId && ShownActions.Contains(audit.Action));
        var asked = applications.Find(application => application.Id == applicationId);
        if (applicationId is not null && asked is null)
            return null;
        if (!string.IsNullOrWhiteSpace(before))
        {
            if (OrganizationActivity.Position.Read(before) is not { } position)
                return new OrganizationActivityDto();
            var (at, last) = position;
            // The first condition says nothing new, but the index can go straight to it.
            events = events.Where(audit => audit.CreatedAt <= at && (audit.CreatedAt < at || audit.Id.CompareTo(last) < 0));
        }

        var newest = Newest(events);
        if (asked is not null)
        {
            // The changes of an application did not always carry its code. Apart, because one condition for both
            // reads every event of the organization, and each of these goes through its code, or through none.
            var entityId = asked.Id.ToString();
            newest = Newest(Newest(events.Where(audit => audit.ApplicationCode == asked.Code))
                .Concat(Newest(events.Where(audit => audit.ApplicationCode == null && audit.EntityName == nameof(ApplicationSystem) && audit.EntityId == entityId))));
        }
        var found = await newest.ToListAsync(ct);
        var page = found.Take(PageSize).Select(audit => Read(audit, applications)).ToList();
        var names = await FindNamesAsync(access.OrganizationId, page, ct);
        return new OrganizationActivityDto
        {
            Events = page.Select(item => ToDto(item, names)).ToList(),
            Before = found.Count > PageSize ? new OrganizationActivity.Position(page[^1].Audit.CreatedAt, page[^1].Audit.Id).ToString() : null
        };
    }

    /// <summary>One more than a page has, to know whether there are others.</summary>
    private static IQueryable<AuditLog> Newest(IQueryable<AuditLog> events) =>
        events.OrderByDescending(audit => audit.CreatedAt).ThenByDescending(audit => audit.Id).Take(PageSize + 1);

    private sealed record Application(Guid Id, string Code, string Name);

    /// <param name="AboutId">Whom it is about, when it is about somebody.</param>
    private sealed record Event(AuditLog Audit, OrganizationActivity.ShownEvent Shown, Application? Application, Guid? AboutId, string Kind, string? Detail);

    private static Event Read(AuditLog audit, List<Application> applications)
    {
        var shown = OrganizationActivity.Shown[audit.Action];
        var application = audit.ApplicationCode is { } code
            ? applications.Find(item => string.Equals(item.Code, code, StringComparison.OrdinalIgnoreCase))
            : audit.EntityName == nameof(ApplicationSystem) ? applications.Find(item => item.Id.ToString() == audit.EntityId) : null;
        using var metadata = JsonDocument.Parse(audit.MetadataJson ?? "{}");
        var fields = metadata.RootElement;
        var isAcceptance = audit.Action switch
        {
            "APPLICATION_JOINED" => fields.TryGetProperty("wasIn", out var wasIn) && wasIn.ValueKind == JsonValueKind.True,
            "ORGANIZATION_MEMBER_ROLE_CHANGED" => fields.TryGetProperty("invitationId", out _),
            _ => false
        };
        return new Event(
            audit, shown, application,
            fields.TryGetProperty("userId", out var userId) && userId.TryGetGuid(out var about) ? about : audit.UserId,
            isAcceptance ? OrganizationActivity.InvitationAccepted : shown.Kind,
            shown.Detail is { } field && fields.TryGetProperty(field, out var detail) ? Text(detail) : null);
    }

    private static string? Text(JsonElement field) => field.ValueKind switch
    {
        JsonValueKind.String => field.GetString(),
        JsonValueKind.Array when field.GetArrayLength() > 0 => string.Join(", ", field.EnumerateArray().Select(item => item.GetString())),
        _ => null
    };

    // --- Who -----------------------------------------------------------------------------------

    private sealed record Account(string Name, string? Email, DateTime? DeletedAt);

    /// <param name="Members">Who is in the team now.</param>
    /// <param name="Accesses">Who has a record of access, by application, and whether they are in: whoever left has none, and whoever the organization withdrew keeps it.</param>
    private sealed record Names(Dictionary<Guid, Account> Accounts, HashSet<Guid> Members, Dictionary<(Guid UserId, Guid ApplicationId), bool> Accesses);

    private async Task<Names> FindNamesAsync(Guid organizationId, List<Event> page, CancellationToken ct)
    {
        var people = page.Where(item => item.Shown.About == OrganizationActivity.Naming.Person && item.AboutId is not null && item.Application is not null).ToList();
        var (peopleIds, applicationIds) = (people.Select(item => item.AboutId!.Value).Distinct().ToList(), people.Select(item => item.Application!.Id).Distinct().ToList());
        var accesses = peopleIds.Count == 0
            ? []
            : await db.UserApplicationAccesses.Where(access => peopleIds.Contains(access.UserId) && applicationIds.Contains(access.ApplicationSystemId))
                .Select(access => new { access.UserId, access.ApplicationSystemId, access.IsActive }).ToListAsync(ct);

        var ids = page.SelectMany(item => new[] { item.Audit.UserId, item.AboutId }).OfType<Guid>().Distinct().ToList();
        var members = ids.Count == 0
            ? []
            : await db.OrganizationMembers.Where(member => member.OrganizationId == organizationId && ids.Contains(member.UserId)).Select(member => member.UserId).ToListAsync(ct);
        // The deleted ones too, for when they were; their name is never shown.
        var accounts = ids.Count == 0
            ? []
            : await db.Users.IgnoreQueryFilters().Where(user => ids.Contains(user.Id))
                .ToDictionaryAsync(user => user.Id, user => new Account(user.FullName, user.Email, user.DeletedAt), ct);
        return new Names(accounts, [.. members], accesses.ToDictionary(access => (access.UserId, access.ApplicationSystemId), access => access.IsActive));
    }

    private static OrganizationActivityEventDto ToDto(Event item, Names names)
    {
        var about = Name(item.Shown.About, item.AboutId, item, names);
        // In the team, whoever did it to themselves is told once.
        var isTheSame = item.Shown is { Actor: OrganizationActivity.Naming.Member, About: OrganizationActivity.Naming.Member } && item.AboutId == item.Audit.UserId;
        return new OrganizationActivityEventDto
        {
            Id = item.Audit.Id,
            At = item.Audit.CreatedAt,
            Kind = item.Kind,
            Succeeded = item.Shown.Succeeded,
            ApplicationName = item.Application?.Name,
            Actor = isTheSame ? null : Name(ActorOf(item, names), item.Audit.UserId, item, names),
            Person = about,
            Detail = item.Detail
        };
    }

    /// <summary>
    /// Whoever leaves the team because AuthCenter deleted their account was taken out by its administrator, who
    /// is not of the organization. Nobody can be taken out by the team once their account is deleted.
    /// </summary>
    private static OrganizationActivity.Naming ActorOf(Event item, Names names) =>
        item.Audit.Action == "ORGANIZATION_MEMBER_REMOVED" &&
        (item.Audit.UserId is null || (item.AboutId is { } id && names.Accounts.GetValueOrDefault(id)?.DeletedAt <= item.Audit.CreatedAt))
            ? OrganizationActivity.Naming.AuthCenter
            : item.Shown.Actor;

    private static ActivityPersonDto? Name(OrganizationActivity.Naming naming, Guid? userId, Event item, Names names)
    {
        switch (naming)
        {
            case OrganizationActivity.Naming.Nobody:
                return null;
            case OrganizationActivity.Naming.AuthCenter:
                return new ActivityPersonDto { Kind = ActivityPersonDto.AuthCenter };
        }
        var gone = new ActivityPersonDto { Kind = ActivityPersonDto.Gone };
        if (userId is not { } id || names.Accounts.GetValueOrDefault(id) is not { DeletedAt: null } account)
            return gone;
        var isIn = names.Members.Contains(id);
        if (naming == OrganizationActivity.Naming.Person && (item.Application is not { } application || !names.Accesses.TryGetValue((id, application.Id), out isIn)))
            return gone;
        // Whoever is out keeps their name in what they did. Their address may change, and is no longer the
        // organization's to know, not even as the name that a directory or a provider gave them.
        if (!isIn && account.Name.Contains('@'))
            return gone;
        return new ActivityPersonDto { Kind = ActivityPersonDto.Named, Name = account.Name, Email = isIn ? account.Email : null };
    }
}
