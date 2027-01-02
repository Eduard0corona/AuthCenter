using System.Collections.Concurrent;
using AuthCenter.Application.Interfaces;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace AuthCenter.Infrastructure.Services;

/// <summary>
/// Caches upstream OpenID Connect discovery documents and signing keys per provider. Documents are
/// fetched through the HTTP client the caller names, so its address rules, timeouts and tests apply to them too.
/// What nobody uses is forgotten, and there is a limit to the rest: organizations set up providers by themselves.
/// </summary>
public sealed class FederationMetadataCache
{
    public const string HttpClientName = "Federation";
    /// <summary>For providers that a customer organization configures: public addresses only.</summary>
    public const string OrganizationHttpClientName = "OrganizationFederation";
    private const int MaximumDocumentBytes = 512 * 1024;

    /// <summary>How many providers are remembered for each HTTP client.</summary>
    internal const int MaximumEntries = 500;
    internal static readonly TimeSpan IdleLifetime = TimeSpan.FromHours(12);

    /// <summary>By HTTP client, so that those of the organizations never push out those of AuthCenter's own applications.</summary>
    private readonly ConcurrentDictionary<string, RecentManagers> _managers = new(StringComparer.Ordinal);
    private readonly IHttpClientFactory _httpClients;
    private readonly IDateTimeProvider _clock;

    public FederationMetadataCache(IHttpClientFactory httpClients, IDateTimeProvider clock) => (_httpClients, _clock) = (httpClients, clock);

    internal int Count(string httpClientName) => _managers.TryGetValue(httpClientName, out var managers) ? managers.Count : 0;

    public async Task<OpenIdConnectConfiguration?> GetAsync(Guid providerId, string address, string httpClientName, bool refresh, CancellationToken ct)
    {
        var manager = _managers.GetOrAdd(httpClientName, _ => new RecentManagers())
            .GetOrAdd($"{providerId:N}|{address}", _clock.UtcNow, () => new ConfigurationManager<OpenIdConnectConfiguration>(
                address, new OpenIdConnectConfigurationRetriever(), new FactoryDocumentRetriever(_httpClients, httpClientName))
            {
                // A token signed with an unknown key forces a refresh at most once a minute, so rotated
                // upstream keys are picked up quickly without letting bad tokens flood the provider.
                RefreshInterval = TimeSpan.FromMinutes(1)
            });
        if (refresh)
            manager.RequestRefresh();
        try
        {
            return await manager.GetConfigurationAsync(ct);
        }
        catch (Exception exception) when (IsRetrievalFailure(exception))
        {
            return null;
        }
    }

    /// <summary>Reads the discovery document and keys now, bypassing the cache (connection tests).</summary>
    public async Task<OpenIdConnectConfiguration?> FetchAsync(string address, string httpClientName, CancellationToken ct)
    {
        try
        {
            return await OpenIdConnectConfigurationRetriever.GetAsync(address, new FactoryDocumentRetriever(_httpClients, httpClientName), ct);
        }
        catch (Exception exception) when (IsRetrievalFailure(exception))
        {
            return null;
        }
    }

    private static bool IsRetrievalFailure(Exception exception) =>
        exception is IOException or InvalidOperationException or HttpRequestException or ArgumentException or System.Text.Json.JsonException;

    /// <summary>
    /// The managers in the order of their last use. Not a MemoryCache: when that is full it does not keep the
    /// new entry and makes room later, so requests at once for a new provider would not share its manager.
    /// Whoever already has one that is dropped finishes with it; the next use reads the documents again.
    /// </summary>
    private sealed class RecentManagers
    {
        private readonly Lock _gate = new();
        private readonly LinkedList<Entry> _byLastUse = new();
        private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);

        private sealed record Entry(string Key, ConfigurationManager<OpenIdConnectConfiguration> Manager)
        {
            public DateTime LastUsedAt { get; set; }
        }

        public int Count { get { lock (_gate) return _entries.Count; } }

        public ConfigurationManager<OpenIdConnectConfiguration> GetOrAdd(string key, DateTime now, Func<ConfigurationManager<OpenIdConnectConfiguration>> create)
        {
            lock (_gate)
            {
                while (_byLastUse.First is { } oldest && now - oldest.Value.LastUsedAt >= IdleLifetime)
                    Drop(oldest);
                if (_entries.TryGetValue(key, out var node))
                    _byLastUse.Remove(node);
                else
                {
                    if (_entries.Count >= MaximumEntries)
                        Drop(_byLastUse.First!);
                    _entries[key] = node = new LinkedListNode<Entry>(new Entry(key, create()));
                }
                node.Value.LastUsedAt = now;
                _byLastUse.AddLast(node);
                return node.Value.Manager;
            }
        }

        private void Drop(LinkedListNode<Entry> node)
        {
            _byLastUse.Remove(node);
            _entries.Remove(node.Value.Key);
        }
    }

    private sealed class FactoryDocumentRetriever : IDocumentRetriever
    {
        private readonly IHttpClientFactory _httpClients;
        private readonly string _httpClientName;
        public FactoryDocumentRetriever(IHttpClientFactory httpClients, string httpClientName) =>
            (_httpClients, _httpClientName) = (httpClients, httpClientName);

        public async Task<string> GetDocumentAsync(string address, CancellationToken cancel)
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new ArgumentException("Federation metadata must be fetched over HTTPS.", nameof(address));
            using var response = await _httpClients.CreateClient(_httpClientName).GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancel);
            if (!response.IsSuccessStatusCode)
                throw new IOException($"Metadata request failed with status {(int)response.StatusCode}.");
            if (response.Content.Headers.ContentLength > MaximumDocumentBytes)
                throw new IOException("Metadata document is too large.");
            await using var stream = await response.Content.ReadAsStreamAsync(cancel);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancel)) > 0)
            {
                if (buffer.Length + read > MaximumDocumentBytes)
                    throw new IOException("Metadata document is too large.");
                buffer.Write(chunk, 0, read);
            }
            return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        }
    }
}
