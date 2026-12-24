using System.Net;
using System.Security.Cryptography;
using System.Text;
using AuthCenter.Application.Interfaces;
using AuthCenter.Infrastructure.Services;
using AuthCenter.Infrastructure.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace AuthCenter.IntegrationTests;

public sealed class WebPushNotificationSenderTests : IClassFixture<AuthCenterWebApplicationFactory>
{
    private const string Endpoint = "https://fcm.googleapis.com/fcm/send/subscription";
    private const string Payload = "{\"application\":\"Ventas\"}";
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(120);
    private readonly AuthCenterWebApplicationFactory _factory;

    public WebPushNotificationSenderTests(AuthCenterWebApplicationFactory factory) => _factory = factory;

    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/x", true)]
    [InlineData("https://web.push.apple.com/x", true)]
    [InlineData("https://fcm.googleapis.com:443/x", true)]
    [InlineData("http://fcm.googleapis.com/x", false)]
    [InlineData("https://fcm.googleapis.com.evil.test/x", false)]
    [InlineData("https://push.apple.com.evil.test/x", false)]
    [InlineData("https://evilpush.apple.com/x", false)]
    [InlineData("https://user@fcm.googleapis.com/x", false)]
    [InlineData("https://fcm.googleapis.com:8443/x", false)]
    [InlineData("https://169.254.169.254/x", false)]
    [InlineData("not a url", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Endpoints_MustBelongToAKnownPushService(string? endpoint, bool expected) =>
        Assert.Equal(expected, CreateSender(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Created))).IsAllowedEndpoint(endpoint));

    [Theory]
    [InlineData(HttpStatusCode.Created, PushDeliveryResult.Delivered)]
    [InlineData(HttpStatusCode.NotFound, PushDeliveryResult.SubscriptionGone)]
    [InlineData(HttpStatusCode.Gone, PushDeliveryResult.SubscriptionGone)]
    [InlineData(HttpStatusCode.TooManyRequests, PushDeliveryResult.Failed)]
    [InlineData(HttpStatusCode.InternalServerError, PushDeliveryResult.Failed)]
    public async Task TheAnswerOfThePushService_DecidesTheResult(HttpStatusCode answer, PushDeliveryResult expected)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(answer));

        Assert.Equal(expected, await CreateSender(handler).SendAsync(CreateTarget(Endpoint), Payload, Lifetime));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task AnUnreachableOrSlowPushService_IsAFailedDelivery()
    {
        Assert.Equal(PushDeliveryResult.Failed, await CreateSender(new StubHandler(_ => throw new HttpRequestException("unreachable"))).SendAsync(CreateTarget(Endpoint), Payload, Lifetime));
        Assert.Equal(PushDeliveryResult.Failed, await CreateSender(new StubHandler(_ => throw new TaskCanceledException("timeout"))).SendAsync(CreateTarget(Endpoint), Payload, Lifetime));
    }

    [Fact]
    public async Task ASubscriptionWithInvalidKeys_IsAFailedDelivery()
    {
        var sender = CreateSender(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Created)));

        Assert.Equal(PushDeliveryResult.Failed, await sender.SendAsync(new PushTarget(Endpoint, "AAAA", "AAAA"), Payload, Lifetime));
    }

    [Fact]
    public async Task TheRequest_IsUrgentSignedAndEncrypted()
    {
        HttpRequestMessage? sent = null;
        var body = Array.Empty<byte>();
        var handler = new StubHandler(request =>
        {
            sent = request;
            body = request.Content!.ReadAsByteArrayAsync().GetAwaiter().GetResult();
            return new HttpResponseMessage(HttpStatusCode.Created);
        });

        await CreateSender(handler).SendAsync(CreateTarget(Endpoint), Payload, Lifetime);

        Assert.Equal("120", Assert.Single(sent!.Headers.GetValues("TTL")));
        Assert.Equal("high", Assert.Single(sent.Headers.GetValues("Urgency")));
        Assert.Equal("vapid", sent.Headers.Authorization!.Scheme);
        Assert.NotEmpty(body);
        Assert.DoesNotContain("Ventas", Encoding.UTF8.GetString(body), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEndpointOutsideTheKnownServices_IsNeverCalled()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Created));

        Assert.Equal(PushDeliveryResult.Failed, await CreateSender(handler).SendAsync(CreateTarget("https://evil.test/x"), Payload, Lifetime));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task TheConfiguredClient_RefusesToConnectToAnInternalAddress()
    {
        using var client = _factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient(WebPushNotificationSender.HttpClientName);

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("https://127.0.0.1:9/push"));

        Assert.Contains("does not resolve only to public addresses", failure.ToString(), StringComparison.Ordinal);
    }

    private static WebPushNotificationSender CreateSender(StubHandler handler)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = key.ExportParameters(includePrivateParameters: true);
        var settings = new PhoneApprovalSettings
        {
            VapidSubject = "mailto:security@example.com",
            VapidPublicKey = EncodePoint(parameters.Q),
            VapidPrivateKey = Base64UrlEncoder.Encode(parameters.D!)
        };
        return new WebPushNotificationSender(new StubFactory(handler), Options.Create(settings), NullLogger<WebPushNotificationSender>.Instance);
    }

    private static PushTarget CreateTarget(string endpoint)
    {
        using var browser = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return new PushTarget(endpoint, EncodePoint(browser.ExportParameters(false).Q), Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(16)));
    }

    private static string EncodePoint(ECPoint point) => Base64UrlEncoder.Encode([0x04, .. point.X!, .. point.Y!]);

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(answer(request));
        }
    }
}
