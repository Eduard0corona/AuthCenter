using System.Text.Json;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>The one shape every audit event of an organization has.</summary>
internal static class OrganizationAudit
{
    /// <summary>Adds the event; the caller saves it in the transaction of what it records.</summary>
    public static void AddAudit(
        this AuthCenterDbContext db, string action, Guid organizationId, Guid? actorId, string entityName, Guid entityId, object metadata, DateTime now,
        string? applicationCode = null) =>
        db.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            Action = action,
            OrganizationId = organizationId,
            UserId = actorId,
            ApplicationCode = applicationCode,
            EntityName = entityName,
            EntityId = entityId.ToString(),
            MetadataJson = JsonSerializer.Serialize(metadata),
            CreatedAt = now
        });
}
