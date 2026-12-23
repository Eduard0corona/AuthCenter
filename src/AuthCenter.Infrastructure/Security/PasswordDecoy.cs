using System.Security.Cryptography;
using AuthCenter.Domain.Entities;
using Microsoft.AspNetCore.Identity;

namespace AuthCenter.Infrastructure.Security;

/// <summary>
/// Spends the time of a password verification when there is no password to verify, so how long a
/// failed sign-in takes does not tell whether the address has an account.
/// </summary>
internal static class PasswordDecoy
{
    private static readonly ApplicationUser Nobody = new();
    private static string? _hash;

    public static void Verify(IPasswordHasher<ApplicationUser> hasher, string password)
    {
        // Made once with the configured work factor, so it costs what a stored password costs.
        var hash = _hash ??= hasher.HashPassword(Nobody, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));
        hasher.VerifyHashedPassword(Nobody, hash, password);
    }
}
