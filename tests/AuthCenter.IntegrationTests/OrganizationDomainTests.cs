using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AuthCenter.Application.Interfaces;
using AuthCenter.Domain.Entities;
using AuthCenter.Domain.Enums;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static AuthCenter.IntegrationTests.OrganizationTestClients;

namespace AuthCenter.IntegrationTests;

/// <summary>AuthCenter with a DNS of the tests, where an organization may have three domains.</summary>
public sealed class OrganizationDomainHosts : IDisposable
{
    public const int MaxDomains = 3;

    private readonly AuthCenterWebApplicationFactory _root = new();
    private readonly SqlServerWebApplicationFactory _sqlServerRoot = new();
    private readonly Lazy<WebApplicationFactory<Program>> _inMemory;
    private readonly Lazy<WebApplicationFactory<Program>> _sqlServer;

    public OrganizationDomainHosts()
    {
        _inMemory = new(() => _root.WithWebHostBuilder(Configure));
        _sqlServer = new(() => _sqlServerRoot.WithWebHostBuilder(Configure));

        void Configure(IWebHostBuilder builder)
        {
            builder.UseSetting("Organizations:MaxDomains", MaxDomains.ToString());
            builder.ConfigureTestServices(services => services.AddSingleton<IDomainRecords>(Records));
        }
    }

    public TestDomainRecords Records { get; } = new();
    public WebApplicationFactory<Program> InMemory => _inMemory.Value;
    public WebApplicationFactory<Program> SqlServer => _sqlServer.Value;

    public void Dispose()
    {
        if (_sqlServer.IsValueCreated)
            _sqlServerRoot.Dispose();
        _root.Dispose();
    }
}

/// <summary>How an organization proves which domains are its own. Who may reach which one is <see cref="OrganizationIsolationTests"/>.</summary>
public sealed class OrganizationDomainTests(OrganizationDomainHosts hosts) : IClassFixture<OrganizationDomainHosts>
{
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);

    private WebApplicationFactory<Program> Factory => hosts.InMemory;

    /// <summary>An organization, whoever administers it and their session in the panel.</summary>
    private sealed record Panel(WebApplicationFactory<Program> Factory, HttpClient Client, OrganizationPerson Administrator, Guid Organization) : IDisposable
    {
        public string Route => $"/api/organizations/{Organization}/domains";
        public void Dispose() => Client.Dispose();
    }

    // --- Adding --------------------------------------------------------------------------------

    [Fact]
    public async Task Add_GivesTheRecordToPublish()
    {
        var reader = await CreatePersonAsync(Factory);
        using var panel = await PanelAsync(reader: reader);
        using var other = await PanelAsync();
        var name = NewDomain();

        var response = await AddAsync(panel, $" {name.ToUpperInvariant()}. ");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var added = await DataAsync(response);
        Assert.Equal((name, $"_authcenter.{name}", "Pending", 0), (Text(added, "name"), Text(added, "recordName"), Text(added, "state"), added.GetProperty("failedChecks").GetInt32()));
        Assert.Matches("^authcenter-domain-verification=[a-z2-7]{32}$", Text(added, "recordValue"));
        Assert.All(new[] { "verifiedAt", "lostAt", "nextCheckAt", "losesOn" }, date => Assert.Equal(JsonValueKind.Null, added.GetProperty(date).ValueKind));

        // The value is of this organization and this domain.
        var elsewhere = await AddedAsync(other, name);
        var another = await AddedAsync(panel, NewDomain());
        Assert.Equal(3, new[] { added, elsewhere, another }.Select(domain => Text(domain, "recordValue")).Distinct().Count());

        using var readerPanel = await PanelClientAsync(Factory, reader);
        var seen = await DataAsync(await readerPanel.GetAsync(panel.Route));
        Assert.False(seen.GetProperty("canAdd").GetBoolean());
        Assert.Equal(new[] { added, another }.OrderBy(domain => Text(domain, "name"), StringComparer.Ordinal).Select(Json), seen.GetProperty("domains").EnumerateArray().Select(Json));
    }

    [Fact]
    public async Task Add_WritesUnicodeAsBrowsersDo()
    {
        using var panel = await PanelAsync();
        var name = $"ñandú.{NewDomain()}";

        var added = await AddedAsync(panel, name);

        Assert.Equal(new Uri($"https://{name}").IdnHost, Text(added, "name"));
        await AssertRefusedAsync(await AddAsync(panel, Text(added, "name")), HttpStatusCode.Conflict, "DOMAIN_ALREADY_ADDED");
    }

    [Theory]
    [InlineData("https://acme.example/")]
    [InlineData("localhost")]
    [InlineData("192.0.2.1")]
    [InlineData("*.acme.example")]
    [InlineData("")]
    public async Task Add_NeedsADomain(string name)
    {
        using var panel = await PanelAsync();

        await AssertRefusedAsync(await AddAsync(panel, name), HttpStatusCode.BadRequest, "VALIDATION_FAILED");
        Assert.Empty((await ListAsync(panel)).GetProperty("domains").EnumerateArray());
    }

    /// <summary>As much as a request may carry, which cost half a minute to read as a domain.</summary>
    [Fact]
    public async Task Add_RefusesAHugeName_AtOnce()
    {
        using var panel = await PanelAsync();
        await AddedAsync(panel, $"ñandú.{NewDomain()}");
        using var body = new StringContent($$"""{"name":"{{string.Concat(Enumerable.Repeat("ñ.", 690_000))}}com"}""", Encoding.UTF8, "application/json");
        var watch = Stopwatch.StartNew();

        var response = await panel.Client.PostAsync(panel.Route, body);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"{watch.Elapsed}");
        await AssertRefusedAsync(response, HttpStatusCode.BadRequest, "VALIDATION_FAILED");
    }

    [Fact]
    public async Task SameDomainTwice_IsRefused()
    {
        using var panel = await PanelAsync();
        var added = await AddedAsync(panel, NewDomain());

        await AssertRefusedAsync(await AddAsync(panel, $"{Text(added, "name").ToUpperInvariant()}."), HttpStatusCode.Conflict, "DOMAIN_ALREADY_ADDED");
        Assert.Equal(Json(added), Json(Assert.Single((await ListAsync(panel)).GetProperty("domains").EnumerateArray())));
    }

    [RelationalFact]
    public async Task SameDomainTwice_AtTheSameTime_IsAddedOnce()
    {
        using var panel = await PanelAsync(hosts.SqlServer);
        var name = NewDomain();

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => AddAsync(panel, name)));

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.Created);
        foreach (var refused in responses.Where(response => response.StatusCode != HttpStatusCode.Created))
            await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "DOMAIN_ALREADY_ADDED");
        Assert.Single((await ListAsync(panel)).GetProperty("domains").EnumerateArray());
    }

    [Fact]
    public async Task Limit_CountsEveryDomain()
    {
        using var panel = await PanelAsync();
        using var other = await PanelAsync();
        await AddedAsync(other, NewDomain());
        var added = new List<JsonElement>();
        for (var number = 0; number < OrganizationDomainHosts.MaxDomains; number++)
        {
            Assert.True((await ListAsync(panel)).GetProperty("canAdd").GetBoolean());
            added.Add(await AddedAsync(panel, NewDomain()));
        }
        await SetAsync(panel, added[1], domain => domain.VerifiedAt = DateTime.UtcNow);
        await SetAsync(panel, added[2], domain => (domain.VerifiedAt, domain.LostAt) = (DateTime.UtcNow, DateTime.UtcNow));

        Assert.False((await ListAsync(panel)).GetProperty("canAdd").GetBoolean());
        await AssertRefusedAsync(await AddAsync(panel, NewDomain()), HttpStatusCode.Conflict, "DOMAIN_LIMIT_REACHED");
        // What it is told of one that it has does not change with the limit.
        await AssertRefusedAsync(await AddAsync(panel, Text(added[0], "name")), HttpStatusCode.Conflict, "DOMAIN_ALREADY_ADDED");

        Assert.Equal(HttpStatusCode.OK, (await panel.Client.DeleteAsync($"{panel.Route}/{Id(added[0])}")).StatusCode);
        await AddedAsync(panel, NewDomain());
    }

    [RelationalFact]
    public async Task SimultaneousAdds_RespectTheLimit()
    {
        using var panel = await PanelAsync(hosts.SqlServer);

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => AddAsync(panel, NewDomain())));

        Assert.Equal(OrganizationDomainHosts.MaxDomains, responses.Count(response => response.StatusCode == HttpStatusCode.Created));
        foreach (var refused in responses.Where(response => response.StatusCode != HttpStatusCode.Created))
            await AssertRefusedAsync(refused, HttpStatusCode.Conflict, "DOMAIN_LIMIT_REACHED");
    }

    // --- Checking ------------------------------------------------------------------------------

    [Fact]
    public async Task Check_VerifiesOnlyWithTheRecord()
    {
        using var panel = await PanelAsync();
        var added = await AddedAsync(panel, NewDomain());
        var before = await StoredAsync(panel, added);
        // Next to it, what another organization would publish.
        hosts.Records.Publish(Text(added, "recordName"), "authcenter-domain-verification=another");

        await AssertRefusedAsync(await CheckAsync(panel, added), HttpStatusCode.Conflict, "DOMAIN_RECORD_NOT_FOUND");
        hosts.Records.Answer(Text(added, "recordName"), DomainRecordResult.NoAnswer);
        await AssertRefusedAsync(await CheckAsync(panel, added), HttpStatusCode.Conflict, "DOMAIN_LOOKUP_FAILED");
        Assert.Equal(before, await StoredAsync(panel, added));
        Assert.Equal(Json(added), Json(Assert.Single((await ListAsync(panel)).GetProperty("domains").EnumerateArray())));

        hosts.Records.Answer(Text(added, "recordName"), null);
        var verified = await VerifiedAsync(panel, added);

        Assert.Equal(("Verified", 0, JsonValueKind.Null), (Text(verified, "state"), verified.GetProperty("failedChecks").GetInt32(), verified.GetProperty("lostAt").ValueKind));
        Assert.Equal((Text(added, "recordName"), Text(added, "recordValue")), (Text(verified, "recordName"), Text(verified, "recordValue")));
        var stored = await DomainAsync(panel, added);
        AssertIsNow(stored.VerifiedAt);
        Assert.Equal((stored.VerifiedAt, stored.VerifiedAt + Week), (stored.AnsweredAt, stored.NextCheckAt));
        Assert.Equal(stored.NextCheckAt, verified.GetProperty("nextCheckAt").GetDateTime());
    }

    [Fact]
    public async Task Check_OfAVerifiedDomain_NeverTakesItAway()
    {
        using var panel = await PanelAsync();
        var added = await AddedAsync(panel, NewDomain());
        var before = DateTime.UtcNow.AddDays(-20);
        await SetAsync(panel, added, domain => (domain.VerifiedAt, domain.AnsweredAt, domain.NextCheckAt, domain.FailedChecks) = (before, before.AddDays(14), before.AddDays(21), 2));
        var stored = await StoredAsync(panel, added);

        await AssertRefusedAsync(await CheckAsync(panel, added), HttpStatusCode.Conflict, "DOMAIN_RECORD_NOT_FOUND");
        hosts.Records.Answer(Text(added, "recordName"), DomainRecordResult.NoAnswer);
        await AssertRefusedAsync(await CheckAsync(panel, added), HttpStatusCode.Conflict, "DOMAIN_LOOKUP_FAILED");

        Assert.Equal(stored, await StoredAsync(panel, added));
        var listed = Assert.Single((await ListAsync(panel)).GetProperty("domains").EnumerateArray());
        Assert.Equal(("Verified", 2, before.AddDays(21)), (Text(listed, "state"), listed.GetProperty("failedChecks").GetInt32(), listed.GetProperty("losesOn").GetDateTime()));

        // Finding it says that it was not lost, and not that it was proven today.
        hosts.Records.Answer(Text(added, "recordName"), null);
        Assert.Equal(JsonValueKind.Null, (await VerifiedAsync(panel, added)).GetProperty("losesOn").ValueKind);
        var confirmed = await DomainAsync(panel, added);
        AssertIsNow(confirmed.AnsweredAt);
        Assert.Equal((before, confirmed.AnsweredAt + Week, 0), (confirmed.VerifiedAt, confirmed.NextCheckAt, confirmed.FailedChecks));
    }

    [Fact]
    public async Task Check_RecoversALostDomain_WithTheSameRecord()
    {
        using var panel = await PanelAsync();
        var added = await AddedAsync(panel, NewDomain());
        var before = DateTime.UtcNow.AddDays(-40);
        await SetAsync(panel, added, domain => (domain.VerifiedAt, domain.LostAt, domain.FailedChecks) = (before, before.AddDays(21), 3));

        await AssertRefusedAsync(await CheckAsync(panel, added), HttpStatusCode.Conflict, "DOMAIN_RECORD_NOT_FOUND");
        var lost = Assert.Single((await ListAsync(panel)).GetProperty("domains").EnumerateArray());
        Assert.Equal(("Lost", Text(added, "recordValue")), (Text(lost, "state"), Text(lost, "recordValue")));

        Assert.Equal("Verified", Text(await VerifiedAsync(panel, added), "state"));
        var recovered = await DomainAsync(panel, added);
        AssertIsNow(recovered.VerifiedAt);
        Assert.Equal((null, 0, recovered.VerifiedAt + Week), (recovered.LostAt, recovered.FailedChecks, recovered.NextCheckAt));
    }

    [Fact]
    public async Task TwoOrganizations_MayProveTheSameDomain()
    {
        using var one = await PanelAsync();
        using var other = await PanelAsync();
        var name = NewDomain();
        var (first, second) = (await AddedAsync(one, name), await AddedAsync(other, name));

        await VerifiedAsync(one, first);
        // The record of one says nothing of the other.
        await AssertRefusedAsync(await CheckAsync(other, second), HttpStatusCode.Conflict, "DOMAIN_RECORD_NOT_FOUND");
        await VerifiedAsync(other, second);

        Assert.All(new[] { await DomainAsync(one, first), await DomainAsync(other, second) }, domain => Assert.Equal(OrganizationDomainState.Verified, domain.State));
    }

    [Fact] public Task DomainOfASuspendedOrganization_CannotBeVerifiedElsewhere() => CheckWhatASuspendedOrganizationHasAsync(hosts.InMemory);
    [RelationalFact] public Task DomainOfASuspendedOrganization_CannotBeVerifiedElsewhere_OnSqlServer() => CheckWhatASuspendedOrganizationHasAsync(hosts.SqlServer);

    private async Task CheckWhatASuspendedOrganizationHasAsync(WebApplicationFactory<Program> factory)
    {
        foreach (var (theirs, state, ours, blocked) in new[]
        {
            ("", OrganizationDomainState.Verified, "", true),
            ("", OrganizationDomainState.Verified, "a.tienda.", true),
            ("tienda.", OrganizationDomainState.Verified, "", true),
            // They did prove it once.
            ("", OrganizationDomainState.Lost, "", true),
            // Otherwise writing somebody's domain would be enough to block it.
            ("", OrganizationDomainState.Pending, "", false),
            ("tienda.", OrganizationDomainState.Verified, "otra.", false),
            ("", OrganizationDomainState.Verified, "falso", false)
        })
        {
            var what = $"{ours}acme when they have {theirs}acme, {state}";
            var name = NewDomain();
            using var suspended = await PanelAsync(factory);
            using var panel = await PanelAsync(factory);
            var their = await AddedAsync(suspended, theirs + name);
            await SetAsync(suspended, their, domain => (domain.VerifiedAt, domain.LostAt) =
                (state == OrganizationDomainState.Pending ? null : DateTime.UtcNow, state == OrganizationDomainState.Lost ? DateTime.UtcNow : null));
            await SetStatusAsync(factory, suspended.Organization, OrganizationStatus.Suspended);
            var added = await AddedAsync(panel, ours + name);
            hosts.Records.Publish(Text(added, "recordName"), Text(added, "recordValue"));

            var response = await CheckAsync(panel, added);

            if (!blocked)
            {
                Assert.True(response.IsSuccessStatusCode, what);
                continue;
            }
            Assert.True(await ErrorCodeAsync(response) == "DOMAIN_UNAVAILABLE", what);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var stored = await DomainAsync(panel, added);
            Assert.Equal((OrganizationDomainState.Pending, null), (stored.State, stored.NextCheckAt));
            // Nor may a lost one be recovered.
            await SetAsync(panel, added, domain => domain.VerifiedAt = domain.LostAt = DateTime.UtcNow);
            await AssertRefusedAsync(await CheckAsync(panel, added), HttpStatusCode.Conflict, "DOMAIN_UNAVAILABLE");

            await SetStatusAsync(factory, suspended.Organization, OrganizationStatus.Active);
            await VerifiedAsync(panel, added);

            // One that was verified before the suspension stays so, and may be confirmed.
            await SetStatusAsync(factory, suspended.Organization, OrganizationStatus.Suspended);
            await VerifiedAsync(panel, added);
        }
    }

    // --- While the DNS answers -----------------------------------------------------------------

    /// <summary>Many providers add the domain that they manage to the name that is typed, and the whole name was typed.</summary>
    [Theory]
    [InlineData("acme.example", "acme.example", "_authcenter")]
    [InlineData("tienda.acme.example", "acme.example", "_authcenter.tienda")]
    [InlineData("tienda.acme.example", "tienda.acme.example", "_authcenter")]
    [InlineData("tienda.acme.com.example", "acme.com.example", "_authcenter.tienda")]
    [InlineData("tienda.acme.com.example", "tienda.acme.com.example", "_authcenter")]
    [InlineData("a.b.c.acme.example", "acme.example", "_authcenter.a.b.c")]
    [InlineData("a.b.c.acme.com.example", "acme.com.example", "_authcenter.a.b.c")]
    public async Task Check_FindsTheRecord_WithTheDomainRepeated(string name, string added, string right)
    {
        using var panel = await PanelAsync();
        var domain = await AddedAsync(panel, name);
        var before = await StoredAsync(panel, domain);
        hosts.Records.Publish($"{Text(domain, "recordName")}.{added}", Text(domain, "recordValue"));

        var response = await CheckAsync(panel, domain);
        await AssertRefusedAsync(response, HttpStatusCode.Conflict, "DOMAIN_RECORD_NAME_REPEATED");

        // What has to be typed at that provider, for certain.
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal([right], body.GetProperty("details").EnumerateArray().Select(detail => detail.GetString()));
        Assert.Contains($"to {right}.", Text(body, "message"));
        Assert.Equal(Text(domain, "recordName"), $"{right}.{added}");
        Assert.Equal(before, await StoredAsync(panel, domain));
        Assert.DoesNotContain("ORGANIZATION_DOMAIN_VERIFIED", (await AuditAsync(panel)).Select(audit => audit.Action));
    }

    [Fact]
    public async Task Check_LooksForTheRepeatedName_OnlyWithoutTheRecord_AndForItsOwnValue()
    {
        using var panel = await PanelAsync();
        var acme = NewDomain();
        var domain = await AddedAsync(panel, $"a.b.{acme}");
        var record = Text(domain, "recordName");
        string[] repeated = [$"{record}.a.b.{acme}", $"{record}.b.{acme}", $"{record}.{acme}"];
        IEnumerable<string> Asked() => hosts.Records.Asked.Where(name => name.Contains(acme));

        hosts.Records.Answer(record, DomainRecordResult.NoAnswer);
        await AssertRefusedAsync(await CheckAsync(panel, domain), HttpStatusCode.Conflict, "DOMAIN_LOOKUP_FAILED");
        Assert.Equal([record], Asked());

        // Neither the value of another organization nor a silence says that it is there.
        hosts.Records.Answer(record, null);
        hosts.Records.Publish(repeated[0], "authcenter-domain-verification=another");
        hosts.Records.Answer(repeated[1], DomainRecordResult.NoAnswer);
        await AssertRefusedAsync(await CheckAsync(panel, domain), HttpStatusCode.Conflict, "DOMAIN_RECORD_NOT_FOUND");
        Assert.Equal([record, record, .. repeated], Asked());

        // With the right one published, the other one does not matter.
        hosts.Records.Publish(repeated[2], Text(domain, "recordValue"));
        await VerifiedAsync(panel, domain);
        Assert.Equal([record, record, .. repeated, record], Asked());
    }

    [Fact]
    public async Task Check_AsksForNoRepeatedNameThatTheDnsCannotHold()
    {
        using var panel = await PanelAsync();
        var acme = NewDomain();
        // The name of the record has 253 characters with the last ending, and more with the others.
        var labels = 253 - 2 * (acme.Length + 1) - "_authcenter".Length;
        var domain = await AddedAsync(panel, $"{new string('a', 60)}.{new string('b', 60)}.{new string('c', labels - 123)}.{acme}");
        var record = Text(domain, "recordName");

        await AssertRefusedAsync(await CheckAsync(panel, domain), HttpStatusCode.Conflict, "DOMAIN_RECORD_NOT_FOUND");

        Assert.Equal(253, $"{record}.{acme}".Length);
        Assert.Equal([record, $"{record}.{acme}"], hosts.Records.Asked.Where(name => name.Contains(acme)));
    }

    /// <summary>It is a help: nobody waits for it as for the record itself.</summary>
    [Fact]
    public async Task Check_DoesNotWaitForTheRepeatedNames()
    {
        using var panel = await PanelAsync();
        var acme = NewDomain();
        var domain = await AddedAsync(panel, $"tienda.{acme}");
        var record = Text(domain, "recordName");
        hosts.Records.Answer($"{record}.tienda.{acme}", Never);
        hosts.Records.Answer($"{record}.{acme}", Never);

        var started = Stopwatch.StartNew();
        await AssertRefusedAsync(await CheckAsync(panel, domain), HttpStatusCode.Conflict, "DOMAIN_RECORD_NOT_FOUND");
        Assert.InRange(started.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(8));

        // The one that does not answer hides nothing of the other.
        hosts.Records.Answer($"{record}.{acme}", null);
        hosts.Records.Publish($"{record}.{acme}", Text(domain, "recordValue"));
        await AssertRefusedAsync(await CheckAsync(panel, domain), HttpStatusCode.Conflict, "DOMAIN_RECORD_NAME_REPEATED");

        static async Task<DomainRecordResult> Never(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return DomainRecordResult.Found;
        }
    }

    /// <summary>The DNS may take seconds: the organization goes on meanwhile.</summary>
    [RelationalFact]
    public async Task Lookup_HappensOutsideTheLock()
    {
        using var panel = await PanelAsync(hosts.SqlServer);
        var added = await AddedAsync(panel, NewDomain());
        var (asked, answer) = Hold(added);

        var checking = CheckAsync(panel, added);
        await asked.WaitAsync(TimeSpan.FromSeconds(30));
        var other = await AddAsync(panel, NewDomain()).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal((HttpStatusCode.Created, false), (other.StatusCode, checking.IsCompleted));

        answer.SetResult(DomainRecordResult.Found);
        Assert.Equal("Verified", Text(await DataAsync(await checking), "state"));
    }

    [Theory]
    [InlineData("removed", HttpStatusCode.NotFound, "DOMAIN_NOT_FOUND")]
    [InlineData("added again", HttpStatusCode.NotFound, "DOMAIN_NOT_FOUND")]
    [InlineData("suspended", HttpStatusCode.Conflict, "ORGANIZATION_SUSPENDED")]
    [InlineData("closed", HttpStatusCode.NotFound, "ORGANIZATION_NOT_FOUND")]
    [InlineData("reader", HttpStatusCode.Forbidden, "ORGANIZATION_ROLE_REQUIRED")]
    [InlineData("no member", HttpStatusCode.NotFound, "ORGANIZATION_NOT_FOUND")]
    public async Task WhatChangesDuringTheLookup_Counts(string change, HttpStatusCode status, string code)
    {
        using var panel = await PanelAsync();
        var added = await AddedAsync(panel, NewDomain());
        var (asked, answer) = Hold(added);

        var checking = CheckAsync(panel, added);
        await asked.WaitAsync(TimeSpan.FromSeconds(30));
        switch (change)
        {
            case "removed" or "added again":
                Assert.Equal(HttpStatusCode.OK, (await panel.Client.DeleteAsync($"{panel.Route}/{Id(added)}")).StatusCode);
                if (change == "added again")
                    await AddedAsync(panel, Text(added, "name"));
                break;
            case "suspended" or "closed":
                await SetStatusAsync(Factory, panel.Organization, change == "closed" ? OrganizationStatus.Closed : OrganizationStatus.Suspended);
                break;
            default:
                await InDatabaseAsync(Factory, async db =>
                {
                    var member = await db.OrganizationMembers.SingleAsync(item => item.OrganizationId == panel.Organization);
                    if (change == "reader")
                        member.Role = OrganizationMemberRole.Reader;
                    else
                        db.OrganizationMembers.Remove(member);
                    return await db.SaveChangesAsync();
                });
                break;
        }
        answer.SetResult(DomainRecordResult.Found);

        await AssertRefusedAsync(await checking, status, code);
        Assert.False(await InDatabaseAsync(Factory, db => db.OrganizationDomains.AnyAsync(domain => domain.OrganizationId == panel.Organization && domain.VerifiedAt != null)));
        Assert.DoesNotContain("ORGANIZATION_DOMAIN_VERIFIED", (await AuditAsync(panel)).Select(audit => audit.Action));
    }

    [RelationalFact]
    public async Task ChecksAtTheSameTime_AllFindIt()
    {
        using var panel = await PanelAsync(hosts.SqlServer);
        var added = await AddedAsync(panel, NewDomain());
        hosts.Records.Publish(Text(added, "recordName"), Text(added, "recordValue"));

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => CheckAsync(panel, added)));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Single(await AuditAsync(panel), audit => audit.Action == "ORGANIZATION_DOMAIN_VERIFIED" && audit.MetadataJson!.Contains("Pending"));
    }

    [Fact]
    public async Task ACancelledCheck_StopsAsking_AndSavesNothing()
    {
        using var panel = await PanelAsync();
        var added = await AddedAsync(panel, NewDomain());
        var before = await StoredAsync(panel, added);
        var asked = new TaskCompletionSource();
        var stopped = new TaskCompletionSource();
        hosts.Records.Answer(Text(added, "recordName"), async ct =>
        {
            ct.Register(stopped.SetResult);
            asked.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return DomainRecordResult.Found;
        });
        using var cancellation = new CancellationTokenSource();

        var checking = panel.Client.PostAsync($"{panel.Route}/{Id(added)}/check", null, cancellation.Token);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => checking);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(before, await StoredAsync(panel, added));
    }

    // --- Removing, audit and limits ------------------------------------------------------------

    [Fact]
    public async Task Remove_ForgetsTheValue()
    {
        using var panel = await PanelAsync();
        var added = await AddedAsync(panel, NewDomain());
        await VerifiedAsync(panel, added);

        Assert.Equal(HttpStatusCode.OK, (await panel.Client.DeleteAsync($"{panel.Route}/{Id(added)}")).StatusCode);

        await AssertRefusedAsync(await panel.Client.DeleteAsync($"{panel.Route}/{Id(added)}"), HttpStatusCode.NotFound, "DOMAIN_NOT_FOUND");
        await AssertRefusedAsync(await CheckAsync(panel, added), HttpStatusCode.NotFound, "DOMAIN_NOT_FOUND");
        var again = await AddedAsync(panel, Text(added, "name"));
        Assert.Equal("Pending", Text(again, "state"));
        Assert.NotEqual(Text(added, "recordValue"), Text(again, "recordValue"));
        await AssertRefusedAsync(await CheckAsync(panel, again), HttpStatusCode.Conflict, "DOMAIN_RECORD_NOT_FOUND");
    }

    [Fact]
    public async Task Audit_NamesOrganizationAndActor()
    {
        using var panel = await PanelAsync();
        var added = await AddedAsync(panel, NewDomain());
        await CheckAsync(panel, added);
        await VerifiedAsync(panel, added);
        await SetAsync(panel, added, domain => domain.LostAt = DateTime.UtcNow);
        await VerifiedAsync(panel, added);
        await VerifiedAsync(panel, added);
        await panel.Client.DeleteAsync($"{panel.Route}/{Id(added)}");
        await panel.Client.DeleteAsync($"{panel.Route}/{Id(added)}");

        var audits = await AuditAsync(panel);

        Assert.Equal(
        [
            "ORGANIZATION_DOMAIN_ADDED", "ORGANIZATION_DOMAIN_VERIFIED", "ORGANIZATION_DOMAIN_VERIFIED", "ORGANIZATION_DOMAIN_VERIFIED", "ORGANIZATION_DOMAIN_REMOVED"
        ], audits.Select(audit => audit.Action));
        Assert.All(audits, audit => Assert.Equal((panel.Administrator.Id, nameof(OrganizationDomain), Id(added).ToString()), (audit.UserId!.Value, audit.EntityName, audit.EntityId)));
        Assert.All(audits, audit => Assert.Contains($"\"{Text(added, "name")}\"", audit.MetadataJson));
        Assert.All(audits, audit => Assert.DoesNotContain(Text(added, "recordValue").Split('=')[1], audit.MetadataJson));
        // Which it was before says if it was proven, recovered or only confirmed.
        Assert.Equal(["Pending", "Lost", "Verified"], audits.Skip(1).Take(3).Select(audit => JsonDocument.Parse(audit.MetadataJson!).RootElement.GetProperty("from").GetString()));
    }

    [Fact]
    public async Task Changes_AreLimitedPerPerson()
    {
        using var host = Factory.WithWebHostBuilder(builder => builder.UseSetting("RateLimiting:Enabled", "true"));
        using var panel = await PanelAsync(host);
        using var other = await PanelAsync(host);
        var nothing = $"{panel.Route}/{Guid.NewGuid()}";

        // Whatever they answer, the three count together.
        for (var number = 0; number < 20; number++)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await AddAsync(panel, "")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await panel.Client.PostAsync($"{nothing}/check", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await panel.Client.DeleteAsync(nothing)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await AddAsync(panel, "")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await panel.Client.PostAsync($"{nothing}/check", null)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await panel.Client.DeleteAsync(nothing)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await panel.Client.GetAsync(panel.Route)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await AddAsync(other, "")).StatusCode);
    }

    // --- Requests ------------------------------------------------------------------------------

    private Task<Panel> PanelAsync(OrganizationPerson? reader = null) => PanelAsync(Factory, reader);

    private static async Task<Panel> PanelAsync(WebApplicationFactory<Program> factory, OrganizationPerson? reader = null)
    {
        var administrator = await CreatePersonAsync(factory);
        var organization = await CreateOrganizationAsync(factory, administrator, reader is null ? [] : [(reader, OrganizationMemberRole.Reader)]);
        return new Panel(factory, await PanelClientAsync(factory, administrator), administrator, organization);
    }

    private static string NewDomain() => $"{Guid.NewGuid():N}.example";

    private static Task<HttpResponseMessage> AddAsync(Panel panel, string name) => panel.Client.PostAsJsonAsync(panel.Route, new { name });
    private static async Task<JsonElement> AddedAsync(Panel panel, string name) => await DataAsync(await AddAsync(panel, name));
    private static Task<HttpResponseMessage> CheckAsync(Panel panel, JsonElement domain) => panel.Client.PostAsync($"{panel.Route}/{Id(domain)}/check", null);
    private static async Task<JsonElement> ListAsync(Panel panel) => await DataAsync(await panel.Client.GetAsync(panel.Route));

    /// <summary>Publishes the record and checks it.</summary>
    private async Task<JsonElement> VerifiedAsync(Panel panel, JsonElement domain)
    {
        hosts.Records.Publish(Text(domain, "recordName"), Text(domain, "recordValue"));
        return await DataAsync(await CheckAsync(panel, domain));
    }

    /// <summary>The DNS says nothing about the domain until the test does.</summary>
    private (Task Asked, TaskCompletionSource<DomainRecordResult> Answer) Hold(JsonElement domain)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<DomainRecordResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        hosts.Records.Answer(Text(domain, "recordName"), _ =>
        {
            asked.TrySetResult();
            return answer.Task;
        });
        return (asked.Task, answer);
    }

    // --- Expectations and data -----------------------------------------------------------------

    private static async Task AssertRefusedAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(code, await ErrorCodeAsync(response));
        Assert.Equal(status, response.StatusCode);
    }

    private static void AssertIsNow(DateTime? time) => Assert.InRange(time!.Value, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);

    private static Guid Id(JsonElement item) => item.GetProperty("id").GetGuid();
    private static string Text(JsonElement item, string property) => item.GetProperty(property).GetString()!;
    private static string Json(JsonElement item) => JsonSerializer.Serialize(item);

    private static Task<OrganizationDomain> DomainAsync(Panel panel, JsonElement domain) =>
        InDatabaseAsync(panel.Factory, db => db.OrganizationDomains.AsNoTracking().SingleAsync(item => item.Id == Id(domain)));

    private static async Task<string> StoredAsync(Panel panel, JsonElement domain) => JsonSerializer.Serialize(await DomainAsync(panel, domain));

    private static Task SetAsync(Panel panel, JsonElement domain, Action<OrganizationDomain> change) => InDatabaseAsync(panel.Factory, async db =>
    {
        change(await db.OrganizationDomains.SingleAsync(item => item.Id == Id(domain)));
        return await db.SaveChangesAsync();
    });

    private static Task<List<AuditLog>> AuditAsync(Panel panel) => InDatabaseAsync(panel.Factory, db =>
        db.AuditLogs.AsNoTracking().Where(item => item.OrganizationId == panel.Organization).OrderBy(item => item.CreatedAt).ToListAsync());
}
