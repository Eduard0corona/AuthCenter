using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using AuthCenter.Contracts.Requests.Auth;
using AuthCenter.Domain.Constants;
using AuthCenter.Domain.Entities;
using AuthCenter.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace AuthCenter.IntegrationTests;

/// <summary>
/// SQL Server does not keep that a date is in UTC. An answer without the "Z" is read by browsers as local
/// time, hours away from the instant it names. The in-memory database keeps it, so it cannot show the loss.
/// </summary>
public sealed partial class UtcDatesTests
{
    [RelationalFact]
    public async Task Answers_SayThatTheDatesReadFromSqlServerAreUtc()
    {
        await using var factory = new SqlServerWebApplicationFactory();
        using var admin = await CreateAdminClientAsync(factory);
        var application = Data(await JsonAsync(admin.PostAsJsonAsync("/api/applications", new { code = "UTCDATES", name = "UTC dates", registrationMode = "Open", allowPasswordLogin = true }))).GetProperty("id").GetGuid();
        var email = $"utc-{Guid.NewGuid():N}@example.com";
        var user = Data(await JsonAsync(admin.PostAsJsonAsync("/api/users", new { fullName = "Utc Subject", email, applicationSystemId = application, grantApplicationAccess = true }))).GetProperty("id").GetGuid();
        var dueAt = DateTime.UtcNow.Date.AddDays(7).AddHours(10);
        await JsonAsync(admin.PostAsJsonAsync("/api/governance/access-reviews", new { name = "Utc review", applicationSystemId = application, dueAt, revokeUnreviewed = false }));

        // The dates that each answer must carry: one left out, or null, would pass unseen.
        foreach (var (url, properties) in new (string, string[])[]
        {
            ("/api/audit-logs?pageSize=50", ["createdAt"]),
            ("/api/users?pageSize=50", ["createdAt", "lastLoginAt"]),
            ($"/api/users/{user}", ["createdAt"]),
            ("/api/auth/sessions", ["createdAt", "expiresAt"]),
            ("/api/applications?pageSize=50", ["createdAt"]),
            ($"/api/applications/{application}", ["createdAt"]),
            ("/api/governance/access-reviews", ["createdAt", "dueAt"])
        })
        {
            var dates = Dates(await JsonAsync(admin.GetAsync(url))).ToList();
            Assert.All(properties, property => Assert.Contains(dates, date => date.Property == property));
            Assert.All(dates, date => Assert.True(date.Text.EndsWith('Z'), $"{url}: {date.Property} is {date.Text}"));
        }

        // The same instant, not another one with a "Z": as it was sent, and as SQL Server has it.
        var review = Data(await JsonAsync(admin.GetAsync("/api/governance/access-reviews"))).GetProperty("items").EnumerateArray().Single(item => item.GetProperty("name").GetString() == "Utc review");
        Assert.Equal(dueAt, Instant(review.GetProperty("dueAt").GetString()!));
        await using var connection = new SqlConnection(factory.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("SELECT DueAt FROM AccessReviewCampaigns", connection);
        Assert.Equal(dueAt, (DateTime)(await command.ExecuteScalarAsync())!);

        var csv = (await admin.GetStringAsync("/api/audit-logs/export")).Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Skip(1).ToList();
        Assert.NotEmpty(csv);
        Assert.All(csv, line => Assert.EndsWith("Z", line.Split(',')[1].Trim('"')));
    }

    /// <summary>What the services ask of SQL Server, and not only the columns as they are.</summary>
    [RelationalFact]
    public async Task Queries_KeepTheDatesInUtc()
    {
        var options = SqlServerHardeningTests.CreateOptions(SqlServerHardeningTests.BuildIsolatedConnectionString());
        await using var db = new AuthCenterDbContext(options);
        try
        {
            await db.Database.MigrateAsync();
            var createdAt = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);
            var changedAt = createdAt.AddMinutes(90);
            db.DirectoryGroups.Add(new DirectoryGroup { Id = Guid.NewGuid(), Name = "Utc", NormalizedName = "UTC", CreatedAt = createdAt });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var computed = await db.DirectoryGroups.Select(item => new { Coalesced = item.UpdatedAt ?? item.CreatedAt, item.UpdatedAt }).SingleAsync();
            AssertUtc(createdAt, computed.Coalesced);
            Assert.Null(computed.UpdatedAt);
            AssertUtc(createdAt, await db.DirectoryGroups.GroupBy(item => item.Name).Select(items => items.Max(item => item.CreatedAt)).SingleAsync());

            Assert.Equal(1, await db.DirectoryGroups.Where(item => item.CreatedAt == createdAt && item.CreatedAt < changedAt)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.UpdatedAt, changedAt)));
            AssertUtc(changedAt, (await db.DirectoryGroups.AsNoTracking().SingleAsync()).UpdatedAt!.Value);

            // Read as text, so that nothing converts it: what is written is what was written before.
            Assert.Equal("2026-12-28T11:30:00", await db.Database.SqlQuery<string>($"SELECT CONVERT(varchar(19), UpdatedAt, 126) AS Value FROM DirectoryGroups").SingleAsync());
        }
        finally { await db.Database.EnsureDeletedAsync(); }

        static void AssertUtc(DateTime expected, DateTime actual) => Assert.Equal((expected, DateTimeKind.Utc), (actual, actual.Kind));
    }

    /// <summary>The dates of an entity added tomorrow too, and nothing that would ask for a migration.</summary>
    [Fact]
    public void EveryDateOfTheModel_IsReadAsUtcAndWrittenAsItIs()
    {
        using var db = new AuthCenterDbContext(SqlServerHardeningTests.CreateOptions("Server=unused"));
        var dates = db.Model.GetEntityTypes().SelectMany(entity => entity.GetProperties())
            .Where(property => (Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) == typeof(DateTime)).ToList();

        Assert.Contains(dates, property => property.IsNullable);
        Assert.Contains(dates, property => !property.IsNullable);
        var stored = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Unspecified);
        Assert.All(dates, property =>
        {
            var name = $"{property.DeclaringType.DisplayName()}.{property.Name}";
            var converter = property.GetTypeMapping().Converter;
            Assert.True(converter is not null, $"{name} is read without its zone.");
            var read = Assert.IsType<DateTime>(converter.ConvertFromProvider(stored));
            Assert.Equal((stored.Ticks, DateTimeKind.Utc), (read.Ticks, read.Kind));
            Assert.Equal(stored.Ticks, Assert.IsType<DateTime>(converter.ConvertToProvider(read)).Ticks);
            Assert.Equal("datetime2", property.GetColumnType());
        });
    }

    private static DateTime Instant(string text) => DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal).UtcDateTime;

    private static JsonElement Data(JsonElement body) => body.GetProperty("data");

    private static IEnumerable<(string Property, string Text)> Dates(JsonElement element, string property = "") => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().SelectMany(item => Dates(item.Value, item.Name)),
        JsonValueKind.Array => element.EnumerateArray().SelectMany(item => Dates(item, property)),
        JsonValueKind.String when DateAndTime().IsMatch(element.GetString()!) => [(property, element.GetString()!)],
        _ => []
    };

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}")]
    private static partial Regex DateAndTime();

    private static async Task<JsonElement> JsonAsync(Task<HttpResponseMessage> request)
    {
        using var response = await request;
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery}: {(int)response.StatusCode} {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    private static async Task<HttpClient> CreateAdminClientAsync(SqlServerWebApplicationFactory factory)
    {
        var client = factory.CreateClient();
        var login = await JsonAsync(client.PostAsJsonAsync("/api/auth/login", new LoginRequest
        {
            Email = SqlServerWebApplicationFactory.AdminEmail,
            Password = SqlServerWebApplicationFactory.AdminPassword,
            ApplicationCode = DomainConstants.SystemCodes.AuthCenter
        }));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Data(login).GetProperty("accessToken").GetString());
        return client;
    }
}
