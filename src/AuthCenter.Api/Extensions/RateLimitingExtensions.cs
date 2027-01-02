using AuthCenter.Api.Services;

namespace AuthCenter.Api.Extensions;

/// <summary>
/// Rate-limit policies. Each policy is a set of fixed-window rules, each counted per IP address,
/// per account (the email in the request body), per OAuth client or per signed-in person, so an
/// attacker cannot avoid a limit by rotating addresses and a busy server-side client is not throttled
/// as one IP.
/// </summary>
public static class RateLimitingExtensions
{
    public const string Login = "auth-login";
    public const string Register = "auth-register";
    public const string InvitationDescribe = "auth-invitation-describe";
    public const string InvitationRegister = "auth-invitation-register";
    public const string InvitationAccept = "auth-invitation-accept";
    public const string Refresh = "auth-refresh";
    public const string ForgotPassword = "auth-forgot-password";
    public const string Google = "auth-google";
    public const string Microsoft = "auth-microsoft";
    public const string GitHub = "auth-github";
    public const string Apple = "auth-apple";
    public const string ResetPassword = "auth-reset-password";
    public const string ConfirmEmail = "auth-confirm-email";
    public const string ResendEmailConfirmation = "auth-resend-email-confirmation";
    public const string ChangePassword = "auth-change-password";
    public const string EmailChangeRequest = "auth-email-change-request";
    public const string MfaVerify = "auth-mfa-verify";
    public const string ForcedChangePassword = "auth-forced-change-password";
    public const string MagicLinkRequest = "auth-magic-link-request";
    public const string MagicLinkVerify = "auth-magic-link-verify";
    public const string SendMfaEmailOtp = "auth-send-mfa-email-otp";
    public const string MfaEmailOtpEnable = "auth-mfa-email-otp-enable";
    public const string OAuthToken = "oauth-token";
    public const string FederationDiscover = "federation-discover";
    public const string FederationStart = "federation-start";
    public const string FederationComplete = "federation-complete";
    public const string FederationCallback = "federation-callback";
    public const string OAuthAuthorize = "oauth-authorize";
    public const string SamlIdentityProvider = "saml-idp";
    public const string OrganizationCreate = "organization-create";
    public const string OrganizationApplicationCreate = "organization-application-create";
    public const string OrganizationApplicationChange = "organization-application-change";
    public const string OrganizationPeopleChange = "organization-people-change";
    public const string OrganizationDomainChange = "organization-domain-change";
    public const string OrganizationSignOnChange = "organization-sign-on-change";
    public const string OrganizationSignOnStop = "organization-sign-on-stop";
    public const string OrganizationInvitation = "organization-invitation";
    public const string OrganizationActivity = "organization-activity";

    private static RateLimitRule PerIp(int permits, TimeSpan window) => new(RateLimitDimension.Ip, permits, window);
    private static RateLimitRule PerAccount(int permits, TimeSpan window) => new(RateLimitDimension.Account, permits, window);

    internal static readonly IReadOnlyDictionary<string, IReadOnlyList<RateLimitRule>> DefaultRules =
        new Dictionary<string, IReadOnlyList<RateLimitRule>>(StringComparer.Ordinal)
        {
            // Per account the budget is generous: it stops distributed guessing without letting a
            // stranger lock a user out as easily as a tight limit would.
            [Login] = [PerIp(5, TimeSpan.FromMinutes(1)), PerAccount(20, TimeSpan.FromMinutes(15))],
            // SAML requests arrive as browser navigations from service providers: generous, but bounded per address.
            [SamlIdentityProvider] = [PerIp(60, TimeSpan.FromMinutes(1))],
            [Register] = [PerIp(3, TimeSpan.FromMinutes(1)), PerAccount(3, TimeSpan.FromHours(1))],
            // It changes nothing, and a whole office can open its invitations from one address.
            [InvitationDescribe] = [PerIp(30, TimeSpan.FromMinutes(1))],
            // Those of Register, whose account is not in the request.
            [InvitationRegister] = [PerIp(3, TimeSpan.FromMinutes(1))],
            // Whoever accepts is signed in, so that office does not wait for each other.
            [InvitationAccept] = [new(RateLimitDimension.Person, 3, TimeSpan.FromMinutes(1))],
            [Refresh] = [PerIp(10, TimeSpan.FromMinutes(1))],
            // Per account these stop mail bombing a victim from many addresses.
            [ForgotPassword] = [PerIp(3, TimeSpan.FromMinutes(5)), PerAccount(3, TimeSpan.FromHours(1))],
            [Google] = [PerIp(5, TimeSpan.FromMinutes(1))],
            [Microsoft] = [PerIp(5, TimeSpan.FromMinutes(1))],
            [GitHub] = [PerIp(5, TimeSpan.FromMinutes(1))],
            [Apple] = [PerIp(5, TimeSpan.FromMinutes(1))],
            [ResetPassword] = [PerIp(3, TimeSpan.FromMinutes(5))],
            // The two links that confirm an address. Each password that is mistyped there is one more, and an office shares it.
            [ConfirmEmail] = [PerIp(30, TimeSpan.FromHours(1))],
            [ResendEmailConfirmation] = [PerIp(3, TimeSpan.FromMinutes(10)), PerAccount(3, TimeSpan.FromHours(1))],
            [ChangePassword] = [PerIp(5, TimeSpan.FromMinutes(1))],
            [EmailChangeRequest] = [PerIp(3, TimeSpan.FromHours(1))],
            [MfaVerify] = [PerIp(5, TimeSpan.FromMinutes(1))],
            [ForcedChangePassword] = [PerIp(5, TimeSpan.FromMinutes(1))],
            [MagicLinkRequest] = [PerIp(3, TimeSpan.FromMinutes(10)), PerAccount(5, TimeSpan.FromHours(1))],
            [MagicLinkVerify] = [PerIp(10, TimeSpan.FromMinutes(1))],
            [SendMfaEmailOtp] = [PerIp(3, TimeSpan.FromMinutes(5))],
            [MfaEmailOtpEnable] = [PerIp(5, TimeSpan.FromMinutes(1))],
            // Home realm discovery answers per email; the account budget limits probing one address.
            [FederationDiscover] = [PerIp(30, TimeSpan.FromMinutes(1)), PerAccount(10, TimeSpan.FromMinutes(1))],
            [FederationStart] = [PerIp(20, TimeSpan.FromMinutes(1))],
            [FederationComplete] = [PerIp(20, TimeSpan.FromMinutes(1))],
            // What an identity provider's answer costs to verify: signatures, XML and a token request.
            [FederationCallback] = [PerIp(60, TimeSpan.FromMinutes(1))],
            // Every authorization request is stored until it is completed. Generous, because a whole office
            // can sign in from one address.
            [OAuthAuthorize] = [PerIp(300, TimeSpan.FromMinutes(1))],
            [OrganizationCreate] = [PerIp(10, TimeSpan.FromHours(1))],
            [OrganizationApplicationCreate] = [PerIp(20, TimeSpan.FromHours(1))],
            // One a minute for a whole hour: more than anybody needs to set up the ten applications of an
            // organization, and little for a script, whose every change writes the audit and may queue notices.
            [OrganizationApplicationChange] = [new(RateLimitDimension.Person, 60, TimeSpan.FromHours(1))],
            // Each is one small change to one person, and somebody may tidy up a list of hundreds.
            [OrganizationPeopleChange] = [new(RateLimitDimension.Person, 600, TimeSpan.FromHours(1))],
            // Enough to check again and again while a record reaches the internet. Each check asks the DNS.
            [OrganizationDomainChange] = [new(RateLimitDimension.Person, 60, TimeSpan.FromHours(1))],
            // Enough to put a provider right by trying it again and again. Each test makes AuthCenter visit it.
            [OrganizationSignOnChange] = [new(RateLimitDimension.Person, 30, TimeSpan.FromHours(1))],
            // Apart, so that whoever spent those on a provider that fails can still turn it off.
            [OrganizationSignOnStop] = [new(RateLimitDimension.Person, 30, TimeSpan.FromHours(1))],
            // More than the invitations of a day, which are what limits the email that is sent.
            [OrganizationInvitation] = [new(RateLimitDimension.Person, 100, TimeSpan.FromHours(1))],
            // Reading 1,500 events a minute is more than anybody does. It reads the table that every sign-in writes.
            [OrganizationActivity] = [new(RateLimitDimension.Person, 30, TimeSpan.FromMinutes(1))],
            // Server-side clients call from one address for all their users, so the token endpoints
            // count per client; only requests that name no client fall back to the address.
            [OAuthToken] =
            [
                new(RateLimitDimension.Client, 1200, TimeSpan.FromMinutes(1)),
                new(RateLimitDimension.AnonymousIp, 60, TimeSpan.FromMinutes(1))
            ]
        };

    /// <summary>
    /// Registers the rate limiter: a SQL-backed store shared by every instance when
    /// <c>RateLimiting:DistributedEnabled</c> is set, otherwise an in-memory store.
    /// </summary>
    public static IServiceCollection AddAuthRateLimiting(this IServiceCollection services, bool distributed)
    {
        services.AddSingleton<RateLimitRules>();
        if (distributed)
            services.AddScoped<IRateLimitStore, DistributedRateLimitStore>();
        else
            services.AddSingleton<IRateLimitStore, InMemoryRateLimitStore>();
        return services;
    }
}
