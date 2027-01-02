using AuthCenter.Contracts.Responses;
using AuthCenter.Domain.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AuthCenter.Api.Controllers;

[ApiController, Route("api/admin-metadata"), Authorize]
public sealed class AdminApiMetadataController(IHostEnvironment environment, IConfiguration configuration) : ControllerBase
{
    /// <summary>For the console alone: the people of the organizations have sessions too, and this names every permission.</summary>
    [HttpGet]
    public IActionResult Get() => User.HasClaim(DomainConstants.Claims.Applications, DomainConstants.SystemCodes.AuthCenter)
        ? Ok(Metadata())
        : StatusCode(StatusCodes.Status403Forbidden, ApiResponse<object>.Fail("FORBIDDEN", "Sign in to the administration console to do this."));

    private ApiResponse<object> Metadata() => ApiResponse<object>.Ok(new AdminApiMetadataDto
    {
        MaximumPageSize = 100,
        EnvironmentName = configuration["AdminConsole:EnvironmentName"] is { Length: > 0 } configured ? configured : environment.EnvironmentName,
        ErrorCodes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["VALIDATION_FAILED"] = "The request failed validation.", ["NOT_FOUND"] = "The resource does not exist.",
            ["FORBIDDEN"] = "The caller lacks permission.", ["REAUTHENTICATION_REQUIRED"] = "A single-use step-up proof is required.",
            ["CONCURRENCY_CONFLICT"] = "The resource changed after it was loaded.", ["IDEMPOTENCY_KEY_REQUIRED"] = "A valid idempotency key is required.",
            ["LAST_SUPER_ADMIN"] = "The operation would remove the last effective SuperAdmin.", ["SYSTEM_ROLE_ASSIGNMENT_FORBIDDEN"] = "The system role cannot be assigned by this caller.",
            ["SOD_CONFLICT"] = "The change would give a user two roles a separation of duties rule keeps apart.",
            ["SELF_APPROVAL_FORBIDDEN"] = "Nobody decides their own access request.", ["SELF_REVIEW_FORBIDDEN"] = "Nobody reviews their own access.",
            ["EXTERNAL_APPLICATION_READ_ONLY"] = "The application belongs to an organization, which alone can change it.",
            ["ORGANIZATION_NOT_FOUND"] = "The organization does not exist.", ["ORGANIZATION_STATE_INVALID"] = "The status of the organization does not allow the change.",
            ["USER_NOT_ELIGIBLE"] = "The person has no active account with a confirmed email.", ["USER_ALREADY_ADMINISTRATOR"] = "The person already administers the organization.",
            ["PANEL_ACCESS_WITHDRAWN"] = "The person's access to the organizations panel was withdrawn; restore it before appointing them.",
            ["APPLICATION_NOT_FOUND"] = "The application does not exist in the organization.", ["APPLICATION_LIMIT_REACHED"] = "The organization has as many active applications as it may.",
            ["APPLICATION_TOTAL_LIMIT_REACHED"] = "The organization has as many applications as it may, those that are off included.",
            ["APPLICATION_WITHOUT_SECRET"] = "An application in the browser has no secret to rotate.",
            ["APPLICATION_NOT_READY"] = "The application has addresses that production does not admit; the details name them.", ["APPLICATION_INACTIVE"] = "The application is off, and has to be activated first.",
            ["ADDRESS_NOT_IN_VERIFIED_DOMAIN"] = "New addresses in production must use HTTPS in a verified domain of the organization; the details name those that do not.",
            ["DOMAIN_IN_USE"] = "An application in production has addresses that no other verified domain covers.",
            ["DOMAIN_NOT_FOUND"] = "The domain does not exist in the organization.", ["DOMAIN_ALREADY_ADDED"] = "The organization already has the domain.",
            ["DOMAIN_LIMIT_REACHED"] = "The organization has as many domains as it may.", ["DOMAIN_RECORD_NOT_FOUND"] = "The DNS does not have the record that proves the domain.",
            ["DOMAIN_RECORD_NAME_REPEATED"] = "The record is in the DNS with the domain twice in its name; the details give the name that has to be typed at the provider.",
            ["DOMAIN_LOOKUP_FAILED"] = "The DNS did not answer; nothing is known about the record.", ["DOMAIN_UNAVAILABLE"] = "The domain cannot be verified in this organization at the moment.",
            ["SIGN_ON_NOT_AVAILABLE"] = "AuthCenter does not offer organizations to sign in with their own identity provider.",
            ["INVALID_SIGN_ON_CONNECTION"] = "The identity provider of the organization cannot be used as it was given; the message says why.",
            ["SIGN_ON_NOT_CONFIGURED"] = "The organization has no identity provider to test, turn on or change.", ["SIGN_ON_NEEDS_DOMAIN"] = "The organization needs a verified domain before turning its identity provider on.",
            ["SIGN_ON_NOT_TESTED"] = "The identity provider, as it is saved now, was not tested with success.", ["SIGN_ON_IN_USE"] = "The identity provider of the organization is on, and this is its last verified domain.",
            ["INVITATION_NOT_FOUND"] = "The organization does not have the invitation, or it was canceled or replaced.", ["ALREADY_INVITED"] = "The address has a pending invitation to the same; send it again instead.",
            ["ALREADY_IN_APPLICATION"] = "The person is already in the application.", ["ALREADY_A_MEMBER"] = "The person is already in the team of the organization.",
            ["ROLE_NOT_FOUND"] = "The application does not have the role, or it cannot be given.", ["EMAIL_DOMAIN_NOT_ALLOWED"] = "The application does not accept addresses of that domain.",
            ["MEMBER_LIMIT_REACHED"] = "The team has as many people as it may, those who are invited included.",
            ["INVITATION_LIMIT_REACHED"] = "The organization sent as many invitations as it may in 24 hours.", ["INVITATION_RECIPIENT_LIMIT"] = "The organization sent the address as many invitations as it may in 24 hours.",
            ["PERSON_NOT_FOUND"] = "The person is not in the application.", ["ROLE_EXISTS"] = "The application already has a role with that name.",
            ["ROLE_IN_USE"] = "Somebody has the role, or would get it by entering or by accepting an invitation.", ["ROLE_LIMIT_REACHED"] = "The application has as many roles as it may.",
            ["INTERNAL_ERROR"] = "An unexpected server error occurred; provide traceId to support."
        },
        StepUpPurposes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["admin.user.delete"] = "Delete a user", ["admin.mfa.reset"] = "Reset MFA", ["admin.super-admin.remove"] = "Remove privileged access",
            ["admin.oauth-client.rotate-secret"] = "Rotate an OAuth client secret", ["admin.access-policy.publish"] = "Publish an access policy",
            ["admin.federation.change"] = "Change federation configuration", ["admin.provisioning-token.rotate"] = "Rotate a provisioning token",
            ["admin.provisioning-token.revoke"] = "Revoke a provisioning token", ["admin.event-hook.rotate-secret"] = "Rotate an event hook signing secret",
            ["admin.organization.change"] = "Suspend, reactivate, reopen or staff an organization",
            ["organization.application.rotate-secret"] = "Rotate the secret of an organization's application", ["organization.application.deactivate"] = "Deactivate an organization's application",
            ["organization.application.promote"] = "Move an organization's application to production",
            ["organization.sign-on.change"] = "Change how an organization signs in with its own identity provider"
        },
        OperationPermissions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GET /api/provisioning-tokens"] = "AUTHCENTER_PROVISIONING_READ", ["POST /api/provisioning-tokens"] = "AUTHCENTER_PROVISIONING_WRITE",
            ["POST /api/provisioning-tokens/{id}/rotate"] = "AUTHCENTER_PROVISIONING_WRITE", ["DELETE /api/provisioning-tokens/{id}"] = "AUTHCENTER_PROVISIONING_WRITE",
            ["GET /api/event-hooks"] = "AUTHCENTER_EVENT_HOOKS_READ", ["POST /api/event-hooks"] = "AUTHCENTER_EVENT_HOOKS_WRITE", ["PUT /api/event-hooks/{id}"] = "AUTHCENTER_EVENT_HOOKS_WRITE",
            ["POST /api/event-hooks/{id}/rotate-secret"] = "AUTHCENTER_EVENT_HOOKS_WRITE", ["GET /api/event-hooks/event-types"] = "AUTHCENTER_EVENT_HOOKS_READ",
            ["GET /api/event-hooks/deliveries"] = "AUTHCENTER_EVENT_HOOKS_READ", ["POST /api/event-hooks/deliveries/{id}/replay"] = "AUTHCENTER_EVENT_HOOKS_WRITE",
            ["GET /api/lifecycle/profile-mappings"] = "AUTHCENTER_USERS_READ", ["PUT /api/lifecycle/profile-mappings/{id}"] = "AUTHCENTER_USERS_WRITE",
            ["GET /api/lifecycle/group-rules"] = "AUTHCENTER_GROUPS_READ", ["PUT /api/lifecycle/group-rules/{id}"] = "AUTHCENTER_GROUPS_WRITE",
            ["GET /api/federation/providers"] = "AUTHCENTER_FEDERATION_READ", ["POST /api/federation/providers"] = "AUTHCENTER_FEDERATION_WRITE",
            ["GET /api/federation/routing-rules"] = "AUTHCENTER_FEDERATION_READ", ["PUT /api/federation/routing-rules/{id}"] = "AUTHCENTER_FEDERATION_WRITE",
            ["GET /api/admin-dashboard"] = "AUTHCENTER_AUDIT_LOGS_READ", ["GET /api/audit-logs/export"] = "AUTHCENTER_AUDIT_LOGS_READ",
            ["GET /api/provisioning-tokens/{id}/diagnostics"] = "AUTHCENTER_PROVISIONING_READ", ["GET /api/provisioning-tokens/{id}/requests"] = "AUTHCENTER_PROVISIONING_READ",
            ["GET /api/saml/identity-provider"] = "AUTHCENTER_SAML_APPS_READ", ["GET /api/saml/service-providers"] = "AUTHCENTER_SAML_APPS_READ",
            ["POST /api/saml/service-providers"] = "AUTHCENTER_SAML_APPS_WRITE", ["PUT /api/saml/service-providers/{id}"] = "AUTHCENTER_SAML_APPS_WRITE",
            ["DELETE /api/saml/service-providers/{id}"] = "AUTHCENTER_SAML_APPS_WRITE", ["POST /api/saml/service-providers/parse-metadata"] = "AUTHCENTER_SAML_APPS_WRITE",
            ["GET /api/governance/applications/{id}"] = "AUTHCENTER_GOVERNANCE_READ", ["PUT /api/governance/applications/{id}"] = "AUTHCENTER_GOVERNANCE_WRITE",
            ["GET /api/governance/access-requests"] = "AUTHCENTER_GOVERNANCE_READ", ["POST /api/governance/access-requests/{id}/approve"] = "AUTHCENTER_GOVERNANCE_WRITE",
            ["POST /api/governance/access-requests/{id}/reject"] = "AUTHCENTER_GOVERNANCE_WRITE", ["GET /api/governance/access-reviews"] = "AUTHCENTER_GOVERNANCE_READ",
            ["POST /api/governance/access-reviews"] = "AUTHCENTER_GOVERNANCE_WRITE", ["POST /api/governance/access-reviews/{id}/items/{itemId}/decision"] = "AUTHCENTER_GOVERNANCE_WRITE",
            ["POST /api/governance/access-reviews/{id}/cancel"] = "AUTHCENTER_GOVERNANCE_WRITE", ["GET /api/governance/sod-rules"] = "AUTHCENTER_GOVERNANCE_READ",
            ["POST /api/governance/sod-rules"] = "AUTHCENTER_GOVERNANCE_WRITE", ["PUT /api/governance/sod-rules/{id}"] = "AUTHCENTER_GOVERNANCE_WRITE",
            ["DELETE /api/governance/sod-rules/{id}"] = "AUTHCENTER_GOVERNANCE_WRITE", ["GET /api/governance/sod-violations"] = "AUTHCENTER_GOVERNANCE_READ",
            ["GET /api/organization-administration"] = "AUTHCENTER_ORGANIZATIONS_READ", ["GET /api/organization-administration/{id}"] = "AUTHCENTER_ORGANIZATIONS_READ",
            ["POST /api/organization-administration/{id}/suspend"] = "AUTHCENTER_ORGANIZATIONS_WRITE", ["POST /api/organization-administration/{id}/reactivate"] = "AUTHCENTER_ORGANIZATIONS_WRITE",
            ["POST /api/organization-administration/{id}/reopen"] = "AUTHCENTER_ORGANIZATIONS_WRITE", ["POST /api/organization-administration/{id}/administrators"] = "AUTHCENTER_ORGANIZATIONS_WRITE"
        }
    });
}
