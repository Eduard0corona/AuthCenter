namespace AuthCenter.Contracts.Requests.Organizations;

public sealed class SetPersonRolesRequest
{
    /// <summary>All the roles that the person will have in the application; none if it is empty. Required, so that leaving it out takes nothing away.</summary>
    public IReadOnlyList<Guid>? RoleIds { get; init; }

    /// <summary>Those that the person had where this was decided. If they are others now, nothing changes: an old page must not undo what somebody else did.</summary>
    public IReadOnlyList<Guid>? ExpectedRoleIds { get; init; }
}

public sealed class CreateOrganizationRoleRequest
{
    /// <summary>What the application receives in the claim "role". It does not change.</summary>
    public string Name { get; init; } = string.Empty;
}
