using System.Buffers.Binary;
using System.Security.Cryptography;
using AuthCenter.Domain.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace AuthCenter.Infrastructure.Security;

/// <summary>
/// Identity's hasher, with every failed verification costing the configured iterations. A password
/// stored under a lower work factor would otherwise fail sooner than <see cref="PasswordDecoy"/>,
/// which tells the accounts that have not signed in since the factor was raised.
/// </summary>
internal class EvenCostPasswordHasher(IOptions<PasswordHasherOptions> options) : PasswordHasher<ApplicationUser>(options)
{
    private const byte Version3Marker = 0x01;
    private const int IterationsOffset = 5;
    private readonly int _iterations = options.Value.IterationCount;

    public override PasswordVerificationResult VerifyHashedPassword(ApplicationUser user, string hashedPassword, string providedPassword)
    {
        var result = base.VerifyHashedPassword(user, hashedPassword, providedPassword);
        if (result == PasswordVerificationResult.Failed && _iterations - StoredIterations(hashedPassword) is var missing and > 0)
            Spend(providedPassword, missing);
        return result;
    }

    protected virtual void Spend(string password, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(password, RandomNumberGenerator.GetBytes(16), iterations, HashAlgorithmName.SHA512, 32);

    /// <summary>The iterations an Identity v3 hash records: marker, PRF, iterations, salt size, all big endian.</summary>
    internal static int StoredIterations(string hashedPassword)
    {
        var hash = Convert.FromBase64String(hashedPassword);
        return hash.Length >= IterationsOffset + sizeof(uint) && hash[0] == Version3Marker
            ? (int)BinaryPrimitives.ReadUInt32BigEndian(hash.AsSpan(IterationsOffset))
            : 0;
    }
}
