using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using AuthCenter.Api.Telemetry;
using Azure.Core.Pipeline;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace AuthCenter.IntegrationTests;

/// <summary>What of the application's log leaves the process: the only copy that production keeps.</summary>
public sealed class LogExportTests
{
    private const string TraceId = "0af7651916cd43dd8448eb211c80319c";

    // Apart from its header, so that the secret scan does not take the examples for a key.
    private const string PemLabel = "PRIVATE KEY";

    // The distributed limiter needs a real SQL Server.
    private static readonly Dictionary<string, string?> WithoutRateLimit = new() { ["RateLimiting:Enabled"] = "false" };

    [Fact]
    public async Task Warning_ReachesTheExporterWithTheTraceOfItsRequest()
    {
        var records = new List<LogRecord>();
        using var factory = CollectingFactory(records);

        await SendInvalidGoogleTokenAsync(factory);

        var record = Assert.Single(records, item => item.CategoryName == "AuthCenter.Infrastructure.Services.GoogleAuthService");
        Assert.Equal(TraceId, record.TraceId.ToHexString());
        Assert.NotEqual(default, record.SpanId);
        Assert.Equal(LogLevel.Warning, record.LogLevel);
        Assert.Equal("Invalid Google ID token", record.FormattedMessage);
        Assert.Equal("Google.Apis.Auth.InvalidJwtException", Attribute(record, "exception.type"));
        Assert.Contains("GoogleAuthService.ValidateIdTokenAsync", Attribute(record, "exception.stacktrace"));
    }

    [Fact]
    public void Logs_CarryTheResourceOfTheTraces()
    {
        using var factory = CollectingFactory([]);

        var logs = factory.Services.GetRequiredService<LoggerProvider>().GetResource().Attributes;
        var traces = factory.Services.GetRequiredService<TracerProvider>().GetResource().Attributes;

        Assert.Contains(logs, attribute => attribute.Key == "service.name" && Equals(attribute.Value, "AuthCenter.Api"));
        Assert.Equal(traces.OrderBy(item => item.Key), logs.OrderBy(item => item.Key));
    }

    [Fact]
    public void SensitiveValues_AreNotExported()
    {
        const string jwt = "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJhbmEifQ.c2lnbmF0dXJl";
        string[] secrets =
        [
            "ana@example.com", "ANA@EXAMPLE.COM", jwt, "opaque-refresh", "Sup3r Secret", "c0de-123", "magic+link/tok==",
            "reused-hash", "whole-body", "1098765", "/people/ana", "QmFzaWM6cHc=", "s3cr3t-json", "AccountKeyValue==", "PRIVATE KEY"
        ];
        var records = new List<LogRecord>();
        using var factory = CollectingFactory(records);
        var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AuthCenter.Sensitive");

        using (logger.BeginScope(new Dictionary<string, object> { ["RequestPath"] = "/people/ana" }))
        {
            logger.LogWarning("Failed to send {Purpose} email to {Email}", "Password reset", "ana@example.com");
            logger.LogWarning("Rejected {RefreshToken}, {Subject} and {RequestBody}", "opaque-refresh", "1098765", "whole-body");
            logger.LogWarning("Header {Header}", "Authorization: Basic QmFzaWM6cHc=");
            logger.LogWarning("Answer {Answer}", """{"client_secret":"s3cr3t-json","error":"invalid_client"}""");
            logger.LogWarning("Key {Detail}", $"-----BEGIN {PemLabel}-----\nQUJD\n-----END {PemLabel}-----");
#pragma warning disable CA2254 // The mistake this must survive: the value is part of the template.
            logger.LogWarning($"Interpolated {jwt} of ana@example.com");
#pragma warning restore CA2254
            logger.LogError(
                new InvalidOperationException(
                    "Mailbox unavailable: <ana@example.com>",
                    new InvalidOperationException(
                        "Server=tcp:sql;User Id=app;Password=\"Sup3r Secret\";AccountKey=AccountKeyValue==; " +
                        "GET https://app.example.com/magic-link?token=magic+link/tok== and /callback?code=c0de-123&state=x " +
                        "The duplicate key value is (ANA@EXAMPLE.COM, reused-hash).")),
                "Outbox failed: {Message}",
                "Mailbox unavailable: <ana@example.com>");
        }

        Assert.Equal(7, records.Count(item => item.CategoryName == "AuthCenter.Sensitive"));
        var exported = string.Join('\n', records.Select(Everything));
        Assert.All(secrets, secret => Assert.DoesNotContain(secret, exported, StringComparison.Ordinal));
        Assert.All(records, record => Assert.Null(record.Exception));

        // What an operator needs is still there.
        Assert.Contains("Failed to send Password reset email to [redacted]", exported);
        Assert.Contains("Mailbox unavailable: <[email]>", exported);
        Assert.Contains("Server=tcp:sql", exported);
        Assert.Contains("https://app.example.com/magic-link", exported);
        Assert.Contains("invalid_client", exported);
    }

    // One case for each rule, written so that no other rule changes it.
    [Theory]
    [InlineData($"Bad key -----BEGIN {PemLabel}-----\nQUJD\n-----END {PemLabel}----- here", "Bad key [key] here")]
    [InlineData($"Bad key -----BEGIN {PemLabel}-----\nQUJD", "Bad key [key]")]
    [InlineData("Got eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJhIn0.c2ln here", "Got [token] here")]
    [InlineData("Sent Bearer abc.def/123= here", "Sent Bearer [redacted] here")]
    [InlineData("GET https://app.example.com/people?name=ana failed", "GET https://app.example.com/people?[redacted] failed")]
    [InlineData("GET /callback?code=abc&page=2 failed", "GET /callback?code=[redacted]&page=2 failed")]
    [InlineData("User Id=app;Password=\"two words\";Encrypt=true", "User Id=app;Password=[redacted];Encrypt=true")]
    [InlineData("{\"client_secret\":\"abc\",\"error\":\"x\"}", "{\"client_secret\":[redacted],\"error\":\"x\"}")]
    [InlineData("The duplicate key value is (Ana, 5).", "The duplicate key value is ([redacted]).")]
    [InlineData("Truncated value: 'Ana P'.", "Truncated value: '[redacted]'.")]
    [InlineData("Mailbox <ana.p+x@mail.example.com> full", "Mailbox <[email]> full")]
    public void EachRedactionRule_RemovesOnlyTheValue(string text, string expected) =>
        Assert.Equal(expected, LogRedaction.Clean(text));

    [Fact]
    public void UsefulValues_AreExportedAsTheyAre()
    {
        var records = new List<LogRecord>();
        using var factory = CollectingFactory(records);
        var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("AuthCenter.Useful");
        var delivery = Guid.NewGuid();

        logger.LogWarning("Event hook delivery {DeliveryId} failed on attempt {Attempt}", delivery, 3);
        logger.LogWarning("The DNS server {Server} answered {ResponseCode} for {RecordName}.", "168.63.129.16:53", "ServerFailure", "_authcenter.example.com");
        logger.LogWarning("Error Number:2601,State:1,Class:14, error code: 40615, CancellationToken is set");

        Assert.Collection(records.Where(item => item.CategoryName == "AuthCenter.Useful"),
            record =>
            {
                Assert.Equal($"Event hook delivery {delivery} failed on attempt 3", record.FormattedMessage);
                Assert.Equal(delivery.ToString(), Attribute(record, "DeliveryId"));
                Assert.Equal("3", Attribute(record, "Attempt"));
            },
            record => Assert.Equal("The DNS server 168.63.129.16:53 answered ServerFailure for _authcenter.example.com.", record.FormattedMessage),
            record => Assert.Equal("Error Number:2601,State:1,Class:14, error code: 40615, CancellationToken is set", record.FormattedMessage));
    }

    [Theory]
    [InlineData("AuthCenter.Any", LogLevel.Information, false)]
    [InlineData("AuthCenter.Any", LogLevel.Warning, true)]
    [InlineData("AuthCenter.Any", LogLevel.Critical, true)]
    [InlineData("Microsoft.Extensions.Hosting.Internal.Host", LogLevel.Error, true)]
    // The request is already a trace, and whoever runs a query logs why it failed.
    [InlineData("Serilog.AspNetCore.RequestLoggingMiddleware", LogLevel.Error, false)]
    [InlineData("Microsoft.EntityFrameworkCore.Query", LogLevel.Error, false)]
    [InlineData("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Error, false)]
    [InlineData("Microsoft.EntityFrameworkCore.Model.Validation", LogLevel.Warning, false)]
    // A save that fails may be answered as a duplicate without anybody else logging the cause.
    [InlineData("Microsoft.EntityFrameworkCore.Update", LogLevel.Error, true)]
    public void OnlyWarningsThatNothingElseTells_AreExported(string category, LogLevel level, bool exported)
    {
        var records = new List<LogRecord>();
        using var factory = CollectingFactory(records);
        var logger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger(category);
        records.Clear();

        logger.Log(level, "Something happened");

        Assert.Equal(exported ? 1 : 0, records.Count(item => item.CategoryName == category));
    }

    [Fact]
    public async Task Production_SendsTheWarningsOfRequestsWhoseTraceIsNotKept()
    {
        // Azure Monitor keeps a few traces per second. A warning must not depend on that luck.
        var ingestion = new IngestionRecorder();
        using var factory = StartupConfigurationTests.CreateProductionFactory(WithoutRateLimit).WithWebHostBuilder(builder =>
        {
            // The exporters are chosen before the configuration of the factory is added. The key is new
            // because the exporter shares its connection with whoever used the same one in the process.
            builder.UseSetting("AzureMonitor:ConnectionString", $"InstrumentationKey={Guid.NewGuid()};IngestionEndpoint=https://monitor.example.com/");
            builder.ConfigureTestServices(services => services.Configure<AzureMonitorExporterOptions>(options =>
            {
                Record(options, ingestion);
                options.TracesPerSecond = null;
                options.SamplingRatio = 0;
            }));
        });

        await SendInvalidGoogleTokenAsync(factory, host: "authcenter.example.com");
        Assert.True(factory.Services.GetRequiredService<LoggerProvider>().ForceFlush(10_000));
        // The traces too: otherwise the absence of the request would only mean that it had not been sent yet.
        Assert.True(factory.Services.GetRequiredService<TracerProvider>().ForceFlush(10_000));

        var item = Assert.Single(ingestion.Lines, line => line.Contains("Invalid Google ID token", StringComparison.Ordinal));
        Assert.DoesNotContain(ingestion.Lines, line => line.Contains("\"RequestData\"", StringComparison.Ordinal));
        Assert.Contains("\"MessageData\"", item);
        Assert.Contains($"\"ai.operation.id\":\"{TraceId}\"", item);
        Assert.Contains("\"ai.cloud.role\":\"AuthCenter.Api\"", item);
    }

    [Fact]
    public async Task Development_WithoutConnectionString_StartsAndSendsNothing()
    {
        var ingestion = new IngestionRecorder();
        using var factory = StartupConfigurationTests
            .CreateProductionFactory(new Dictionary<string, string?>(WithoutRateLimit) { ["AzureMonitor:ConnectionString"] = string.Empty })
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                // The in-memory database of the tests does not pass the validation that Development adds.
                builder.UseDefaultServiceProvider(options => options.ValidateScopes = options.ValidateOnBuild = false);
                builder.ConfigureTestServices(services => services.Configure<AzureMonitorExporterOptions>(options => Record(options, ingestion)));
            });

        await SendInvalidGoogleTokenAsync(factory, host: "authcenter.example.com");
        factory.Services.GetService<LoggerProvider>()?.ForceFlush(10_000);

        Assert.Empty(ingestion.Lines);
    }

    private static WebApplicationFactory<Program> CollectingFactory(List<LogRecord> records) =>
        new AuthCenterWebApplicationFactory().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.ConfigureOpenTelemetryLoggerProvider(logging => logging.AddInMemoryExporter(records))));

    private static async Task SendInvalidGoogleTokenAsync(WebApplicationFactory<Program> factory, string host = "localhost")
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri($"https://{host}") });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/google")
        {
            Content = JsonContent.Create(new { idToken = "not-a-token", applicationCode = "AUTHCENTER" })
        };
        request.Headers.Add("traceparent", $"00-{TraceId}-b7ad6b7169203331-01");
        using var response = await client.SendAsync(request);
        Assert.InRange((int)response.StatusCode, 400, 499);
    }

    private static string? Attribute(LogRecord record, string name) =>
        record.Attributes?.FirstOrDefault(attribute => attribute.Key == name).Value?.ToString();

    private static string Everything(LogRecord record)
    {
        var text = new StringBuilder($"{record.FormattedMessage}\n{record.Body}\n{record.Exception}\n");
        foreach (var attribute in record.Attributes ?? [])
            text.AppendLine($"{attribute.Key}={attribute.Value}");
        record.ForEachScope((scope, target) =>
        {
            foreach (var item in scope)
                target.AppendLine($"{item.Key}={item.Value}");
        }, text);
        return text.ToString();
    }

    private static void Record(AzureMonitorExporterOptions options, IngestionRecorder ingestion)
    {
        options.Transport = new HttpClientTransport(ingestion);
        options.DisableOfflineStorage = true;
    }

    /// <summary>Stands for the ingestion endpoint of Azure Monitor.</summary>
    private sealed class IngestionRecorder : HttpMessageHandler
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                await using var body = await request.Content.ReadAsStreamAsync(cancellationToken);
                await using var plain = request.Content.Headers.ContentEncoding.Contains("gzip") ? new GZipStream(body, CompressionMode.Decompress) : body;
                using var reader = new StreamReader(plain);
                while (await reader.ReadLineAsync(cancellationToken) is { } line)
                    Lines.Enqueue(line);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"itemsReceived":1,"itemsAccepted":1,"errors":[]}""", Encoding.UTF8, "application/json")
            };
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
            SendAsync(request, cancellationToken).GetAwaiter().GetResult();
    }
}
