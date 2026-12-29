using System.Net;
using AuthCenter.Application.Interfaces;
using AuthCenter.Infrastructure.Settings;
using DnsClient;
using DnsClient.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>
/// Asks the DNS servers of <see cref="OrganizationSettings.DnsServers"/>, or those of the system, in
/// their order. The first that says yes or no decides; the next is asked only when there was no answer.
/// </summary>
public sealed class DnsDomainRecords(IOptions<OrganizationSettings> options, ILogger<DnsDomainRecords> logger) : IDomainRecords
{
    private const int Rounds = 2;
    private static readonly TimeSpan AttemptLimit = TimeSpan.FromSeconds(3);

    /// <summary>For all the servers and attempts together: a person may be waiting.</summary>
    private static readonly TimeSpan TotalLimit = TimeSpan.FromSeconds(9);

    // Made when it is first used, and again if it failed: it reads the servers of the system.
    private readonly Lazy<LookupClient> _client = new(() => CreateClient(options.Value.DnsServers), LazyThreadSafetyMode.PublicationOnly);

    public async Task<DomainRecordResult> FindTxtAsync(string name, string value, CancellationToken ct = default)
    {
        LookupClient client;
        try
        {
            client = _client.Value;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "There is no DNS server to ask for {RecordName}.", name);
            return DomainRecordResult.NoAnswer;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TotalLimit);
        // Every server once before any of them twice, so that those that are down leave time for the rest.
        foreach (var server in Enumerable.Repeat(client.NameServers, Rounds).SelectMany(servers => servers))
        {
            var result = await AskAsync(client, server, name, value, limit.Token);
            ct.ThrowIfCancellationRequested();
            if (result != DomainRecordResult.NoAnswer || limit.IsCancellationRequested)
                return result;
        }
        return DomainRecordResult.NoAnswer;
    }

    private async Task<DomainRecordResult> AskAsync(LookupClient client, NameServer server, string name, string value, CancellationToken ct)
    {
        try
        {
            var response = await client.QueryAsync(new DnsQuestion(name, QueryType.TXT), new DnsQueryAndServerOptions(server)
            {
                // What has just been published has to be seen.
                UseCache = false,
                Timeout = AttemptLimit,
                Retries = 0,
                ThrowDnsErrors = false
            }, ct);
            switch (response.Header.ResponseCode)
            {
                case DnsHeaderResponseCode.NoError:
                    // Whatever name they have: the record may be behind an alias. Each comes in pieces of up to 255 characters.
                    return response.Answers.OfType<TxtRecord>().Any(record => string.Concat(record.Text) == value) ? DomainRecordResult.Found : DomainRecordResult.Missing;
                case DnsHeaderResponseCode.NotExistentDomain:
                    return DomainRecordResult.Missing;
                default:
                    logger.LogWarning("The DNS server {Server} answered {ResponseCode} for {RecordName}.", server, response.Header.ResponseCode, name);
                    return DomainRecordResult.NoAnswer;
            }
        }
        // The library throws many kinds, also when the answer cannot be read.
        catch (Exception exception)
        {
            if (!ct.IsCancellationRequested)
                logger.LogWarning(exception, "The DNS server {Server} gave no answer for {RecordName}.", server, name);
            return DomainRecordResult.NoAnswer;
        }
    }

    private static LookupClient CreateClient(string[] servers)
    {
        IPEndPoint[] addresses = [.. servers.Select(server => OrganizationSettings.ParseDnsServer(server)!)];
        var client = new LookupClient(new LookupClientOptions(addresses) { AutoResolveNameServers = addresses.Length == 0 });
        return client.NameServers.Count > 0 ? client : throw new InvalidOperationException("The system has no DNS servers.");
    }
}
