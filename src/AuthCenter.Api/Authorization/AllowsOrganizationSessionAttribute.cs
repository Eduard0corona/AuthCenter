namespace AuthCenter.Api.Authorization;

/// <summary>
/// Endpoints that a session opened by an organization's provider may call. Without it they see nobody signed
/// in: whoever runs that provider can open a session as any of its people, so a new endpoint stays closed to
/// them until somebody puts this on it, and checks what it then lets them do.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AllowsOrganizationSessionAttribute : Attribute;
