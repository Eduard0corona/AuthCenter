using System.Net.Mail;
using AuthCenter.Domain.Entities;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Settings;

public sealed class OrganizationSettingsValidator : IValidateOptions<OrganizationSettings>
{
    public ValidateOptionsResult Validate(string? name, OrganizationSettings options)
    {
        var failures = new List<string>();
        if (options.MaxPerPerson is < 1 or > 100)
            failures.Add("Organizations:MaxPerPerson must be between 1 and 100.");
        if (options.MaxApplications is < 1 or > 1000)
            failures.Add("Organizations:MaxApplications must be between 1 and 1000.");
        if (options.MaxApplicationsIncludingInactive is < 1 or > 1000 || options.MaxApplicationsIncludingInactive < options.MaxApplications)
            failures.Add("Organizations:MaxApplicationsIncludingInactive must be between 1 and 1000, and not less than Organizations:MaxApplications.");
        if (options.MaxPeopleInTesting is < 1 or > 1000)
            failures.Add("Organizations:MaxPeopleInTesting must be between 1 and 1000.");
        if (options.MaxDomains is < 1 or > 1000)
            failures.Add("Organizations:MaxDomains must be between 1 and 1000.");
        if (options.MaxMembers is < 1 or > 1000)
            failures.Add("Organizations:MaxMembers must be between 1 and 1000.");
        if (options.MaxInvitationsPerDay is < 1 or > 10000)
            failures.Add("Organizations:MaxInvitationsPerDay must be between 1 and 10000.");
        foreach (var server in options.DnsServers.Where(server => OrganizationSettings.ParseDnsServer(server) is null))
            failures.Add($"Organizations:DnsServers has '{server}', which is not an IP address with an optional port, such as 192.0.2.53 or 192.0.2.53:5353.");
        if (options.TermsVersion?.Length > Organization.TermsVersionMaxLength)
            failures.Add($"Organizations:TermsVersion must have at most {Organization.TermsVersionMaxLength} characters.");
        if (!string.IsNullOrWhiteSpace(options.AdministratorEmail) && !IsEmail(options.AdministratorEmail))
            failures.Add("Organizations:AdministratorEmail must be one email address, such as administrator@example.com.");
        if (options.Enabled)
        {
            // Whoever creates an organization accepts these documents, so they have to exist.
            if (string.IsNullOrWhiteSpace(options.TermsVersion))
                failures.Add("Organizations:TermsVersion is required when organizations are enabled.");
            if (!IsHttps(options.TermsUrl))
                failures.Add("Organizations:TermsUrl must be an absolute https URL when organizations are enabled.");
            if (!IsHttps(options.DataProcessingUrl))
                failures.Add("Organizations:DataProcessingUrl must be an absolute https URL when organizations are enabled.");
            // Whoever answers for AuthCenter has to hear of what the organizations do by themselves.
            if (string.IsNullOrWhiteSpace(options.AdministratorEmail))
                failures.Add("Organizations:AdministratorEmail is required when organizations are enabled.");
        }
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    /// <summary>Only the address: neither a name before it nor several.</summary>
    private static bool IsEmail(string value) => MailAddress.TryCreate(value, out var address) && address.Address == value;

    private static bool IsHttps(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
}
