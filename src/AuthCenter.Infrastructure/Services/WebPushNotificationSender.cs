using System.Net;
using System.Security.Cryptography;
using AuthCenter.Application.Interfaces;
using AuthCenter.Infrastructure.Settings;
using Lib.Net.Http.WebPush;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services;

public sealed class WebPushNotificationSender : IPushNotificationSender
{
    public const string HttpClientName = "WebPush";
    private readonly IHttpClientFactory _clients;
    private readonly PhoneApprovalSettings _settings;
    private readonly ILogger<WebPushNotificationSender> _logger;

    public WebPushNotificationSender(IHttpClientFactory clients, IOptions<PhoneApprovalSettings> settings, ILogger<WebPushNotificationSender> logger)
    {
        _clients = clients;
        _settings = settings.Value;
        _logger = logger;
    }

    public bool IsAllowedEndpoint(string? endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        _settings.PushHosts.Any(host => Matches(uri.Host, host));

    public async Task<PushDeliveryResult> SendAsync(PushTarget target, string payloadJson, TimeSpan timeToLive, CancellationToken ct = default)
    {
        if (!_settings.IsConfigured || !IsAllowedEndpoint(target.Endpoint))
            return PushDeliveryResult.Failed;

        // Only the host is logged: the rest of the endpoint is enough to write to the phone.
        var host = new Uri(target.Endpoint).Host;
        try
        {
            using var authentication = new VapidAuthentication(_settings.VapidPublicKey, _settings.VapidPrivateKey) { Subject = _settings.VapidSubject };
            var client = new PushServiceClient(_clients.CreateClient(HttpClientName)) { AutoRetryAfter = false };
            var subscription = new PushSubscription { Endpoint = target.Endpoint };
            subscription.SetKey(PushEncryptionKeyName.P256DH, target.P256dh);
            subscription.SetKey(PushEncryptionKeyName.Auth, target.Auth);
            var message = new PushMessage(payloadJson) { TimeToLive = (int)timeToLive.TotalSeconds, Urgency = PushMessageUrgency.High };
            await client.RequestPushMessageDeliveryAsync(subscription, message, authentication, VapidAuthenticationScheme.Vapid, ct);
            return PushDeliveryResult.Delivered;
        }
        catch (PushServiceClientException exception) when (exception.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return PushDeliveryResult.SubscriptionGone;
        }
        catch (PushServiceClientException exception)
        {
            _logger.LogWarning("The push service {PushHost} refused a notification with status {StatusCode}", host, (int)exception.StatusCode);
            return PushDeliveryResult.Failed;
        }
        catch (Exception exception) when (!ct.IsCancellationRequested &&
            exception is HttpRequestException or OperationCanceledException or CryptographicException or FormatException or ArgumentException or InvalidOperationException)
        {
            _logger.LogWarning("A notification could not be sent to the push service {PushHost}: {FailureType}", host, exception.GetType().Name);
            return PushDeliveryResult.Failed;
        }
    }

    private static bool Matches(string host, string allowed) => allowed.StartsWith("*.", StringComparison.Ordinal)
        ? host.EndsWith(allowed[1..], StringComparison.OrdinalIgnoreCase)
        : string.Equals(host, allowed, StringComparison.OrdinalIgnoreCase);
}
