using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text;

namespace AuthCenter.Domain.Common;

/// <summary>What an address means to the browsers that are sent to it, and whether AuthCenter may call it.</summary>
public static class WebAddresses
{
    /// <summary>
    /// The longest address that is read: writing a Unicode host in ASCII costs the square of its labels.
    /// The columns of an OAuth client that keep them are not longer, not even those that keep several.
    /// </summary>
    public const int MaxLength = 4000;

    /// <summary>
    /// Whether it is an absolute address, "scheme://...", without surrounding whitespace or control
    /// characters nor more than <see cref="MaxLength"/>, whose host browsers can send. .NET accepts
    /// others: it fails when the host of "ñ-.com" is read, leaves the one of "_ñ.com" in Unicode, and
    /// takes "https:\\" for "https://".
    /// </summary>
    public static bool IsWellFormed([NotNullWhen(true)] string? address) =>
        address is { Length: <= MaxLength } && address == address.Trim() && !address.Any(char.IsControl) &&
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && HasReadableHost(uri) &&
        Ascii.IsValid(uri.IdnHost) && address.StartsWith($"{uri.Scheme}://", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The address with a Unicode host in ASCII, as browsers send it. The rest, and an address that is
    /// not well formed, stay as they are.
    /// </summary>
    public static string WithAsciiHost(string address)
    {
        if (!IsWellFormed(address) || new Uri(address) is not { HostNameType: UriHostNameType.Dns } uri)
            return address;
        var start = uri.Scheme.Length + 3;
        var end = address.IndexOfAny([':', '/', '\\', '?', '#'], start);
        if (end < 0)
            end = address.Length;
        return Ascii.IsValid(address.AsSpan(start, end - start)) ? address : $"{address[..start]}{uri.IdnHost}{address[end..]}";
    }

    /// <summary>
    /// Whether the host may be on the public internet: neither localhost nor an address that
    /// <see cref="IsPublic"/> refuses. What a name resolves to is only known when connecting. An address
    /// longer than <see cref="MaxLength"/> is not read, and is not public.
    /// </summary>
    public static bool MayBePublic(Uri uri)
    {
        if (uri.OriginalString.Length > MaxLength || uri.IsLoopback || !HasReadableHost(uri))
            return false;
        var host = (uri.HostNameType == UriHostNameType.IPv6 ? uri.Host : uri.IdnHost).TrimEnd('.');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return false;
        return !IPAddress.TryParse(host, out var address) || IsPublic(address);
    }

    /// <summary>Neither private, loopback, link-local, multicast, shared, reserved nor an IPv6 form of one of those.</summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 4) return IsPublicIPv4(bytes);

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return false;
        if ((bytes[0] & 0xFE) == 0xFC) return false;                                   // fc00::/7 unique local
        if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0D && bytes[3] == 0xB8) return false; // 2001:db8::/32 documentation
        if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00) return false; // 2001::/32 Teredo
        if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && (bytes[3] & 0xF0) == 0x20) return false; // 2001:20::/28 ORCHIDv2
        if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x02 && bytes[4] == 0x00 && bytes[5] == 0x00) return false; // 2001:2::/48 benchmarking
        if (bytes[0] == 0x3F && bytes[1] == 0xFF && (bytes[2] & 0xF0) == 0x00) return false; // 3fff::/20 documentation
        if (bytes[0] == 0x5F && bytes[1] == 0x00) return false;                        // 5f00::/16 segment routing
        if (bytes[0] == 0x01 && bytes[1..8].All(value => value == 0)) return false;    // 100::/64 discard only
        if (bytes[..8].All(value => value == 0) && bytes[8] == 0xFF && bytes[9] == 0xFF && bytes[10] == 0x00 && bytes[11] == 0x00) return false; // ::ffff:0:0:0/96 IPv4-translated
        if (bytes[0] == 0x20 && bytes[1] == 0x02) return IsPublicIPv4(bytes[2..6]);    // 2002::/16 6to4 embeds an IPv4 address
        // 64:ff9b::/96 and 64:ff9b:1::/48 translate to IPv4 (NAT64): judge the embedded address.
        if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xFF && bytes[3] == 0x9B) return IsPublicIPv4(bytes[12..16]);
        return !bytes.Take(12).All(value => value == 0);                               // ::/96, including IPv4-compatible forms
    }

    private static bool IsPublicIPv4(byte[] bytes) => !(
        bytes[0] is 0 or 10 or 127 or >= 224 ||                                        // this network, private, loopback, multicast and reserved
        bytes[0] == 100 && bytes[1] is >= 64 and <= 127 ||                            // 100.64.0.0/10 shared address space (CGNAT)
        bytes[0] == 169 && bytes[1] == 254 ||                                          // link-local, including cloud metadata endpoints
        bytes[0] == 172 && bytes[1] is >= 16 and <= 31 ||
        bytes[0] == 192 && bytes[1] == 168 ||
        bytes[0] == 192 && bytes[1] == 0 && bytes[2] is 0 or 2 ||                     // IETF protocol assignments, TEST-NET-1
        bytes[0] == 198 && bytes[1] is 18 or 19 ||                                     // benchmarking
        bytes[0] == 198 && bytes[1] == 51 && bytes[2] == 100 ||                        // TEST-NET-2
        bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113);                          // TEST-NET-3

    private static bool HasReadableHost(Uri uri)
    {
        try
        {
            return uri.IdnHost.Length > 0;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }
}
