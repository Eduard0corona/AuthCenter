using AuthCenter.Infrastructure.Settings;

namespace AuthCenter.UnitTests.Validators;

public sealed class OrganizationSettingsValidatorTests
{
    private const string Https = "https://authcenter.example.com/terms";
    private const string Administrator = "administrator@example.com";

    [Fact]
    public void SwitchedOff_ByDefault_NeedsNoTerms()
    {
        var settings = new OrganizationSettings();

        Assert.False(settings.Enabled);
        Assert.Equal((3, 10, 25), (settings.MaxPerPerson, settings.MaxApplications, settings.MaxPeopleInTesting));
        Assert.True(Validate(settings).Succeeded);
    }

    [Fact]
    public void SwitchedOn_WithItsTerms_IsValid() =>
        Assert.True(Validate(new OrganizationSettings { Enabled = true, TermsVersion = "1", TermsUrl = Https, DataProcessingUrl = Https, AdministratorEmail = Administrator }).Succeeded);

    [Theory]
    [InlineData(null, Https, Https, "Organizations:TermsVersion")]
    [InlineData("  ", Https, Https, "Organizations:TermsVersion")]
    [InlineData("1", null, Https, "Organizations:TermsUrl")]
    [InlineData("1", "http://authcenter.example.com/terms", Https, "Organizations:TermsUrl")]
    [InlineData("1", "/terms", Https, "Organizations:TermsUrl")]
    [InlineData("1", Https, null, "Organizations:DataProcessingUrl")]
    [InlineData("1", Https, "http://authcenter.example.com/data", "Organizations:DataProcessingUrl")]
    [InlineData("1", Https, "javascript:alert(1)", "Organizations:DataProcessingUrl")]
    public void SwitchedOn_WithoutItsTerms_IsRejected(string? version, string? terms, string? dataProcessing, string setting)
    {
        var result = Validate(new OrganizationSettings { Enabled = true, TermsVersion = version, TermsUrl = terms, DataProcessingUrl = dataProcessing, AdministratorEmail = Administrator });

        Assert.True(result.Failed);
        Assert.Contains(setting, result.FailureMessage);
    }

    /// <summary>Who hears of what the organizations do: self-service does not start without them.</summary>
    [Theory]
    [InlineData(null, false, true)]
    [InlineData("  ", false, true)]
    [InlineData(null, true, false)]
    [InlineData("  ", true, false)]
    [InlineData("administrator", false, false)]
    [InlineData("administrator", true, false)]
    [InlineData("Ana <administrator@example.com>", false, false)]
    [InlineData("administrator@example.com, other@example.com", true, false)]
    [InlineData(" administrator@example.com", true, false)]
    [InlineData(Administrator, false, true)]
    [InlineData(Administrator, true, true)]
    public void AdministratorEmail_IsAnAddress_AndRequiredWhenSwitchedOn(string? email, bool enabled, bool valid)
    {
        var result = Validate(new OrganizationSettings { Enabled = enabled, TermsVersion = "1", TermsUrl = Https, DataProcessingUrl = Https, AdministratorEmail = email });

        Assert.Equal(valid, result.Succeeded);
        if (!valid)
            Assert.Contains("Organizations:AdministratorEmail", result.FailureMessage);
    }

    /// <summary>Longer than its column, every creation would fail.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TermsVersion_FitsWhereItIsStored(bool enabled)
    {
        OrganizationSettings Settings(int length) => new() { Enabled = enabled, TermsVersion = new string('1', length), TermsUrl = Https, DataProcessingUrl = Https, AdministratorEmail = Administrator };

        Assert.True(Validate(Settings(50)).Succeeded);
        var result = Validate(Settings(51));

        Assert.True(result.Failed);
        Assert.Contains("Organizations:TermsVersion", result.FailureMessage);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(100, true)]
    [InlineData(101, false)]
    public void OrganizationsPerPerson_StayWithinTheirLimits(int limit, bool valid)
    {
        var result = Validate(new OrganizationSettings { MaxPerPerson = limit });

        Assert.Equal(valid, result.Succeeded);
        if (!valid)
            Assert.Contains("Organizations:MaxPerPerson", result.FailureMessage);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public void ApplicationsAndPeopleInTesting_StayWithinTheirLimits(int limit, bool valid)
    {
        var applications = Validate(new OrganizationSettings { MaxApplications = limit, MaxApplicationsIncludingInactive = 1000 });
        var people = Validate(new OrganizationSettings { MaxPeopleInTesting = limit });

        Assert.Equal((valid, valid), (applications.Succeeded, people.Succeeded));
        if (!valid)
        {
            Assert.Contains("Organizations:MaxApplications must be", applications.FailureMessage);
            Assert.Contains("Organizations:MaxPeopleInTesting", people.FailureMessage);
        }
    }

    [Theory]
    [InlineData(0, 1, false)]
    [InlineData(1, 1, true)]
    [InlineData(9, 10, false)]                      // no room for those that may be active
    [InlineData(10, 10, true)]
    [InlineData(1000, 10, true)]
    [InlineData(1001, 10, false)]
    public void ApplicationsIncludingInactive_StayWithinTheirLimits(int limit, int active, bool valid)
    {
        Assert.Equal(50, new OrganizationSettings().MaxApplicationsIncludingInactive);
        var result = Validate(new OrganizationSettings { MaxApplicationsIncludingInactive = limit, MaxApplications = active });

        Assert.Equal(valid, result.Succeeded);
        if (!valid)
            Assert.Contains("Organizations:MaxApplicationsIncludingInactive", result.FailureMessage);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1000, true)]
    [InlineData(1001, false)]
    public void Domains_StayWithinTheirLimits(int limit, bool valid)
    {
        Assert.Equal(20, new OrganizationSettings().MaxDomains);
        var result = Validate(new OrganizationSettings { MaxDomains = limit });

        Assert.Equal(valid, result.Succeeded);
        if (!valid)
            Assert.Contains("Organizations:MaxDomains", result.FailureMessage);
    }

    [Theory]
    [InlineData("192.0.2.53", true)]
    [InlineData("192.0.2.53:5353", true)]
    [InlineData("2001:db8::53", true)]
    [InlineData("[2001:db8::53]:5353", true)]
    [InlineData("", false)]
    [InlineData(" 192.0.2.53", false)]
    [InlineData("dns.example.com", false)]
    [InlineData("192.0.2.53:", false)]
    [InlineData("192.0.2.53:70000", false)]
    [InlineData("192.0.2.53,192.0.2.54", false)]
    // .NET reads them as 0.0.0.53, 192.0.0.2 and 8.0.2.53.
    [InlineData("53", false)]
    [InlineData("192.2", false)]
    [InlineData("010.0.2.53", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::", false)]
    public void DnsServers_AreAddresses(string server, bool valid)
    {
        Assert.Empty(new OrganizationSettings().DnsServers);
        var result = Validate(new OrganizationSettings { DnsServers = ["192.0.2.1", server] });

        Assert.Equal(valid, result.Succeeded);
        if (!valid)
        {
            Assert.Contains("Organizations:DnsServers", result.FailureMessage);
            Assert.Contains($"'{server}'", result.FailureMessage);
        }
    }

    [Theory]
    [InlineData(0, 50, "Organizations:MaxMembers")]
    [InlineData(1001, 50, "Organizations:MaxMembers")]
    [InlineData(20, 0, "Organizations:MaxInvitationsPerDay")]
    [InlineData(20, 10001, "Organizations:MaxInvitationsPerDay")]
    [InlineData(1, 1, null)]
    [InlineData(1000, 10000, null)]
    public void LimitsOfInvitations_AreInRange(int members, int invitations, string? setting)
    {
        Assert.Equal((20, 50), (new OrganizationSettings().MaxMembers, new OrganizationSettings().MaxInvitationsPerDay));
        var result = Validate(new OrganizationSettings { MaxMembers = members, MaxInvitationsPerDay = invitations });

        Assert.Equal(setting is null, result.Succeeded);
        if (setting is not null)
            Assert.Contains(setting, result.FailureMessage);
    }

    private static Microsoft.Extensions.Options.ValidateOptionsResult Validate(OrganizationSettings settings) =>
        new OrganizationSettingsValidator().Validate(null, settings);
}
