using AuthCenter.Domain.Enums;

namespace AuthCenter.Application.Models;

/// <summary>What the caller is in the organization of the request. Every query of the request filters by it.</summary>
public sealed record OrganizationAccess(Guid OrganizationId, Guid UserId, OrganizationMemberRole Role);

/// <summary>What an organization route asks of its caller, each level on top of the previous one.</summary>
public enum OrganizationAccessLevel
{
    /// <summary>A session of the organizations panel, in no particular organization.</summary>
    PanelSession,

    /// <summary>A member of the organization in the route, whatever the role.</summary>
    Member,

    /// <summary>An administrator of the organization in the route.</summary>
    Administrator
}
