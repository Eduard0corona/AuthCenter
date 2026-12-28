using System.Net;
using AuthCenter.Application.Interfaces;
using AuthCenter.Infrastructure.Settings;
using DnsClient;
using DnsClient.Protocol;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Services.Organizations;

/// <summary>Asks the DNS servers of <see cref="OrganizationSettings.DnsServers"/>, or those of the system.</summary>
public sealed class DnsDomainRecords(IOptions<OrganizationSettings> options, ILogger<DnsDomainRecords> logger) : IDomainRecords
{
    private static readonly TimeSpan AttemptLimit = TimeSpan.FromSeconds(3);

    /// <summary>For all the servers and attempts together: a person may be waiting.</summary>
    private static readonly TimeSpan TotalLimit = TimeSpan.FromSeconds(9);

    // Made when it is first used, and again if it failed: it reads the servers of the system.
    private readonly Lazy<LookupClient> _client = new(() => CreateClient(options.Value.DnsServers), LazyThreadSafetyMode.PublicationOnly);

    public async Task<DomainRecordResult> FindTxtAsync(string name, string value, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TotalLimit);
        try
        {
            var response = await _client.Value.QueryAsync(name, QueryType.TXT, cancellationToken: limit.Token);
            switch (response.Header.ResponseCode)
            {
                case DnsHeaderResponseCode.NoError:
                    // Whatever name they have: the record may be behind an alias. Each comes in pieces of up to 255 characters.
                    return response.Answers.OfType<TxtRecord>().Any(record => string.Concat(record.Text) == value) ? DomainRecordResult.Found : DomainRecordResult.Missing;
                case DnsHeaderResponseCode.NotExistentDomain:
                    return DomainRecordResult.Missing;
                default:
                    logger.LogWarning("The DNS answered {ResponseCode} for {RecordName}.", response.Header.ResponseCode, name);
                    return DomainRecordResult.NoAnswer;
            }
        }
        // The library throws many kinds, also when the answer cannot be read.
        catch (Exception exception)
        {
            ct.ThrowIfCancellationRequested();
            logger.LogWarning(exception, "The DNS gave no answer for {RecordName}.", name);
            return DomainRecordResult.NoAnswer;
        }
    }

    private static LookupClient CreateClient(string[] servers)
    {
        IPEndPoint[] addresses = [.. servers.Select(server => OrganizationSettings.ParseDnsServer(server)!)];
        return new LookupClient(new LookupClientOptions(addresses)
        {
            AutoResolveNameServers = addresses.Length == 0,
            // What has just been published has to be seen.
            UseCache = false,
            Timeout = AttemptLimit,
            Retries = 1,
            ThrowDnsErrors = false
        });
    }
}
