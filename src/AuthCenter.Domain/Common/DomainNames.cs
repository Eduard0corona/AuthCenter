using System.Globalization;
using System.Text.RegularExpressions;

namespace AuthCenter.Domain.Common;

/// <summary>The domains that organizations prove to be their own.</summary>
public static partial class DomainNames
{
    /// <summary>Goes before the domain in the name of the record that proves it.</summary>
    public const string RecordPrefix = "_authcenter.";

    /// <summary>With <see cref="RecordPrefix"/> before it, it fits in the 253 characters of the DNS.</summary>
    public const int MaxLength = 240;

    /// <summary>
    /// How much is read, which costs the square of the Unicode labels in it. More than <see cref="MaxLength"/>,
    /// because what browsers leave out, or join in one character, makes a name longer than what it gives.
    /// </summary>
    private const int MaxTypedLength = 1000;

    private static readonly IdnMapping Idn = new();

    /// <summary>The name as browsers send it, or null if it is not a domain that a company can prove.</summary>
    public static string? Normalize(string? value)
    {
        var name = value?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > MaxTypedLength)
            return null;
        // The rest of an address, which its host would leave out.
        if (name.IndexOfAny(['/', '\\', '?', '#', '@', ':', '%']) >= 0)
            return null;
        var address = $"https://{name}";
        if (!WebAddresses.IsWellFormed(address))
            return null;

        name = WithoutFinalDot(new Uri(address).IdnHost);
        return name.Length <= MaxLength && Labels().IsMatch(name) && IsEncodedAsBrowsersDo(name) ? name : null;
    }

    /// <summary>Whether the host is the domain or is below it.</summary>
    /// <param name="domain">As <see cref="Normalize"/> gives it.</param>
    /// <param name="host">In ASCII, as browsers send it.</param>
    public static bool Covers(string domain, string host)
    {
        host = WithoutFinalDot(host);
        return host.EndsWith(domain, StringComparison.OrdinalIgnoreCase) && (host.Length == domain.Length || host[^(domain.Length + 1)] == '.');
    }

    private static string WithoutFinalDot(string name) => name.EndsWith('.') ? name[..^1] : name;

    /// <summary>Two or more labels, the last of which starts with a letter: with a digit it would be an IP address.</summary>
    [GeneratedRegex(@"\A([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]([a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex Labels();

    /// <summary>Whether what comes already encoded says something, and is written in the only way that browsers write it.</summary>
    private static bool IsEncodedAsBrowsersDo(string name)
    {
        if (!name.Contains("xn--", StringComparison.Ordinal))
            return true;
        try
        {
            return Idn.GetAscii(Idn.GetUnicode(name)) == name;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
