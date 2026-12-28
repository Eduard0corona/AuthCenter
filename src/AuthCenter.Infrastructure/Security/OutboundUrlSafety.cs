using System.Net;
using System.Net.Sockets;
using AuthCenter.Domain.Common;

namespace AuthCenter.Infrastructure.Security;

/// <summary>
/// Keeps administrator-configured outbound URLs (event hooks, identity providers, back-channel logout)
/// on the public internet: addresses that are not private, loopback, link-local, multicast, shared,
/// reserved or an IPv6 form of one of those. Event hooks also need HTTPS on port 443.
/// </summary>
internal static class OutboundUrlSafety
{
    public static async Task<bool> IsPublicHttpsAsync(string? value, CancellationToken ct)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.IsDefaultPort is false && uri.Port is not 443 || !string.IsNullOrEmpty(uri.UserInfo) || uri.HostNameType == UriHostNameType.Unknown) return false;
        IPAddress[] addresses; try { addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, ct); } catch (SocketException) { return false; }
        return addresses.Length > 0 && addresses.All(IsPublic);
    }

    /// <summary>
    /// The connection step of the outbound HTTP handler: it resolves the host again and dials only
    /// public addresses, so a DNS answer that changes after <see cref="IsPublicHttpsAsync"/> (DNS
    /// rebinding) cannot reach an internal host.
    /// </summary>
    public static async ValueTask<Stream> ConnectToPublicAddressAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
        if (addresses.Length == 0 || !addresses.All(IsPublic))
            throw new HttpRequestException($"The host {context.DnsEndPoint.Host} does not resolve only to public addresses.");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static bool IsPublic(IPAddress address) => WebAddresses.IsPublic(address);
}
