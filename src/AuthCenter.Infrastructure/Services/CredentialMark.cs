using System.Security.Cryptography;
using System.Text;
using AuthCenter.Domain.Entities;
using Microsoft.AspNetCore.WebUtilities;

namespace AuthCenter.Infrastructure.Services;

/// <summary>
/// Which credentials an account had when a step of a sign-in proved one of them. The security stamp
/// changes with the password and when an account goes back to its owner: a sign-in that began before is
/// not continued, or whoever knew the old password would end inside after it stopped being good.
/// </summary>
internal static class CredentialMark
{
    /// <summary>What a step leaves for the next one. Not the stamp itself, because some steps are tokens that the browser can read.</summary>
    public static string Of(ApplicationUser user) =>
        WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.UTF8.GetBytes(user.SecurityStamp ?? string.Empty)));

    /// <param name="mark">Null in what was issued before there were marks, which lasts minutes.</param>
    public static bool IsCurrent(ApplicationUser user, string? mark) =>
        mark is null || string.Equals(mark, Of(user), StringComparison.Ordinal);
}
