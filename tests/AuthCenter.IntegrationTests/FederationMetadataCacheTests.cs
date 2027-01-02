using System.Collections.Concurrent;
using System.Net;
using AuthCenter.Application.Interfaces;
using AuthCenter.Infrastructure.Services;

namespace AuthCenter.IntegrationTests;

/// <summary>What is remembered of the identity providers: as long as it is used, and never without a limit.</summary>
public sealed class FederationMetadataCacheTests
{
    private const string Internal = FederationMetadataCache.HttpClientName;
    private const string OfOrganizations = FederationMetadataCache.OrganizationHttpClientName;

    private readonly Providers _providers = new();
    private readonly Clock _clock = new();
    private readonly FederationMetadataCache _cache;

    public FederationMetadataCacheTests() => _cache = new FederationMetadataCache(_providers, _clock);

    [Fact]
    public async Task WhatNobodyUses_IsForgotten()
    {
        var (used, idle) = (Guid.NewGuid(), Guid.NewGuid());
        await ReadAsync(used);
        await ReadAsync(idle);

        // Each use counts from then on.
        for (var hours = 0; hours < 36; hours += 6)
        {
            _clock.UtcNow += FederationMetadataCache.IdleLifetime / 2;
            await ReadAsync(used);
        }

        Assert.Equal(1, _cache.Count(Internal));
        Assert.Equal((1, 1), (_providers.Visits(used), _providers.Visits(idle)));
        await ReadAsync(idle);
        Assert.Equal((1, 2), (_providers.Visits(used), _providers.Visits(idle)));
    }

    [Fact]
    public async Task AboveTheLimit_TheLeastRecentlyUsedGoes_AndStillWorks()
    {
        var ids = Enumerable.Range(0, FederationMetadataCache.MaximumEntries).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids)
            await ReadAsync(id);
        // The first is now the last one used, at the same instant as all of them.
        await ReadAsync(ids[0]);

        await ReadAsync(Guid.NewGuid());

        Assert.Equal(FederationMetadataCache.MaximumEntries, _cache.Count(Internal));
        await ReadAsync(ids[0]);
        await ReadAsync(ids[2]);
        Assert.Equal((1, 1, 1), (_providers.Visits(ids[0]), _providers.Visits(ids[1]), _providers.Visits(ids[2])));
        await ReadAsync(ids[1]);
        Assert.Equal(2, _providers.Visits(ids[1]));
        Assert.Equal(FederationMetadataCache.MaximumEntries, _cache.Count(Internal));
    }

    [Fact]
    public async Task ThoseOfOrganizations_DoNotPushOutTheInternalOnes()
    {
        var ours = Guid.NewGuid();
        await ReadAsync(ours);

        for (var number = 0; number <= FederationMetadataCache.MaximumEntries; number++)
            await ReadAsync(Guid.NewGuid(), OfOrganizations);

        Assert.Equal((1, FederationMetadataCache.MaximumEntries), (_cache.Count(Internal), _cache.Count(OfOrganizations)));
        await ReadAsync(ours);
        Assert.Equal(1, _providers.Visits(ours));
    }

    [Fact]
    public async Task TheFirstUsesAtOnce_AskOnce()
    {
        var id = Guid.NewGuid();
        _providers.Open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var reads = Enumerable.Range(0, 8).Select(_ => Task.Run(() => ReadAsync(id))).ToList();
        await _providers.Asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        _providers.Open.SetResult();
        await Task.WhenAll(reads);

        Assert.Equal((1, 1), (_providers.Visits(id), _cache.Count(Internal)));
    }

    private async Task ReadAsync(Guid id, string client = Internal)
    {
        var configuration = await _cache.GetAsync(id, $"https://{Providers.Host(id)}/.well-known/openid-configuration", client, refresh: false, CancellationToken.None);
        Assert.Equal($"https://{Providers.Host(id)}", configuration?.Issuer);
    }

    private sealed class Clock : IDateTimeProvider
    {
        public DateTime UtcNow { get; set; } = new(2027, 1, 2, 9, 0, 0, DateTimeKind.Utc);
    }

    /// <summary>Every provider there may be, each at its own host, by any client.</summary>
    private sealed class Providers : HttpMessageHandler, IHttpClientFactory
    {
        private readonly ConcurrentDictionary<string, int> _visits = new();

        /// <summary>When it is set, nobody answers until it is completed.</summary>
        public TaskCompletionSource? Open { get; set; }
        public TaskCompletionSource Asked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public static string Host(Guid id) => $"{id:N}.example";
        public int Visits(Guid id) => _visits.GetValueOrDefault(Host(id));
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri!.Host;
            _visits.AddOrUpdate(host, 1, (_, visits) => visits + 1);
            Asked.TrySetResult();
            if (Open is { } open)
                await open.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"issuer":"https://{{host}}"}""") };
        }
    }
}
