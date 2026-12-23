using System.Security.Cryptography;
using System.Text;

namespace AuthCenter.Infrastructure.Security;

/// <summary>Compares a secret with what the caller sent without telling how much of it matched.</summary>
internal static class FixedTimeText
{
    public static bool Matches(string expected, string actual) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(actual));
}
