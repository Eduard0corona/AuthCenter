using System.Globalization;
using AuthCenter.Application.Interfaces;

namespace AuthCenter.Infrastructure.Services;

/// <summary>
/// The second-factor codes an account may get wrong in a row, at sign-in or managing the factor from
/// an open session: a stolen password or session does not become a way to guess six digits.
/// </summary>
internal static class SecondFactorAttempts
{
    private const string Purpose = "mfa_account_attempts";
    private const int Maximum = 10;
    private static readonly TimeSpan Lockout = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Counts an attempt before its code is checked, so parallel requests cannot all read the same
    /// count and guess past the limit. False when the account has none left.
    /// </summary>
    public static async Task<bool> TryReserveAsync(ITransientStateStore state, Guid userId, DateTime now, CancellationToken ct) =>
        await ReserveAsync(state, Purpose, userId.ToString("N"), Maximum, now.Add(Lockout), ct) is not null;

    /// <summary>A correct code starts the count again.</summary>
    public static Task ClearAsync(ITransientStateStore state, Guid userId, CancellationToken ct) =>
        ClearAsync(state, Purpose, userId.ToString("N"), Maximum, ct);

    public static async Task ClearAsync(ITransientStateStore state, string purpose, string subject, int maximum, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= maximum; attempt++)
            await state.RemoveAsync(purpose, Key(subject, attempt), ct);
    }

    /// <summary>
    /// Takes the next free attempt of the subject, or null when none is left. Each attempt is its own
    /// single-use marker, so two requests never share one.
    /// </summary>
    public static async Task<int?> ReserveAsync(ITransientStateStore state, string purpose, string subject, int maximum, DateTime expiresAt, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= maximum; attempt++)
        {
            if (await state.TryConsumeAsync(purpose, Key(subject, attempt), expiresAt, ct))
                return attempt;
        }
        return null;
    }

    private static string Key(string subject, int attempt) =>
        $"{subject}:{attempt.ToString(CultureInfo.InvariantCulture)}";
}
