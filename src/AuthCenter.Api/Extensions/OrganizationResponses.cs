using AuthCenter.Contracts.Responses;
using Microsoft.AspNetCore.Mvc;

namespace AuthCenter.Api.Extensions;

/// <summary>One status and one body per error code, whether the authorization or the operation refused the request.</summary>
public static class OrganizationResponses
{
    public static ObjectResult Failure(string code, string message, IReadOnlyList<string>? details = null) =>
        new(ApiResponse.Fail(code, message, details is { Count: > 0 } ? details : null)) { StatusCode = StatusOf(code) };

    public static ObjectResult ReauthenticationRequired(string purpose) =>
        Failure("REAUTHENTICATION_REQUIRED", $"A recent single-use reauthentication proof for {purpose} is required.");

    private static int StatusOf(string code) => code switch
    {
        "ORGANIZATION_NOT_FOUND" or "ORGANIZATION_MEMBER_NOT_FOUND" or "APPLICATION_NOT_FOUND" or "DOMAIN_NOT_FOUND" or
            "INVITATION_NOT_FOUND" or "INVITATION_NOT_AVAILABLE" or "PERSON_NOT_FOUND" or "ROLE_NOT_FOUND" => StatusCodes.Status404NotFound,
        "INVITATION_EXPIRED" => StatusCodes.Status410Gone,
        "LOGIN_REQUIRED" => StatusCodes.Status401Unauthorized,
        "ORGANIZATION_SIGN_IN_REQUIRED" or "ORGANIZATION_PROVIDER_REQUIRED" or "ORGANIZATION_ROLE_REQUIRED" or "ORGANIZATION_CREATION_BLOCKED" or
            "ORGANIZATIONS_DISABLED" or "EMAIL_NOT_CONFIRMED" or "REAUTHENTICATION_REQUIRED" => StatusCodes.Status403Forbidden,
        "ORGANIZATION_SUSPENDED" or "ORGANIZATION_LIMIT_REACHED" or "TERMS_CHANGED" or
            "LAST_ORGANIZATION_ADMINISTRATOR" or "CONCURRENCY_CONFLICT" or "ORGANIZATION_STATE_INVALID" or
            "USER_NOT_ELIGIBLE" or "USER_ALREADY_ADMINISTRATOR" or "PANEL_ACCESS_WITHDRAWN" or
            "APPLICATION_LIMIT_REACHED" or "APPLICATION_TOTAL_LIMIT_REACHED" or "APPLICATION_WITHOUT_SECRET" or "APPLICATION_NOT_READY" or "APPLICATION_INACTIVE" or "DOMAIN_IN_USE" or
            "DOMAIN_ALREADY_ADDED" or "DOMAIN_LIMIT_REACHED" or "DOMAIN_RECORD_NOT_FOUND" or "DOMAIN_RECORD_NAME_REPEATED" or "DOMAIN_LOOKUP_FAILED" or "DOMAIN_UNAVAILABLE" or
            "SIGN_ON_NOT_AVAILABLE" or "SIGN_ON_NEEDS_DOMAIN" or "SIGN_ON_NOT_TESTED" or "SIGN_ON_NOT_CONFIGURED" or "SIGN_ON_IN_USE" or
            "ALREADY_INVITED" or "ALREADY_IN_APPLICATION" or "ALREADY_A_MEMBER" or "MEMBER_LIMIT_REACHED" or
            "INVITATION_LIMIT_REACHED" or "INVITATION_RECIPIENT_LIMIT" or "ROLE_EXISTS" or "ROLE_IN_USE" or "ROLE_LIMIT_REACHED" or
            "INVITATION_FOR_ANOTHER_ACCOUNT" or "ACCOUNT_EXISTS" or "ACCOUNT_NEEDS_RECOVERY" or "APPLICATION_TEST_LIMIT_REACHED" => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status400BadRequest
    };
}
