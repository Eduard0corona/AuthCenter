using AuthCenter.Domain.Enums;

namespace AuthCenter.Application.Models;

/// <summary>
/// The authentication behind an OAuth grant, reported in OIDC auth_time, amr, acr and sid. What is empty
/// is not reported: an organization's application is told only what it asked for.
/// </summary>
public sealed record TokenAuthentication(
    DateTime? AuthenticatedAt,
    IReadOnlyList<string> Methods,
    AuthenticationAssuranceLevel? Assurance,
    Guid? SessionId);
