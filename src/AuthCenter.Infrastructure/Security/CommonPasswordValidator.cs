using AuthCenter.Domain.Entities;
using Microsoft.AspNetCore.Identity;

namespace AuthCenter.Infrastructure.Security;

/// <summary>
/// Rejects the passwords an attacker tries first (NIST SP 800-63B-4 §3.1.1.2): the commonly used ones
/// and those made of the service's name or the account's own address or name. The usual ending added
/// to satisfy composition rules ("Password123", "Football2024!") does not make them any less common.
/// The list is local, so no password or part of it ever leaves AuthCenter.
/// </summary>
internal sealed class CommonPasswordValidator : IPasswordValidator<ApplicationUser>
{
    private const string ResourceName = "AuthCenter.Infrastructure.Security.Resources.common-passwords.txt";
    private const int MaximumEnding = 5;
    private const int MinimumContextWord = 4;
    private static readonly Lazy<HashSet<string>> CommonPasswords = new(Load);

    public Task<IdentityResult> ValidateAsync(UserManager<ApplicationUser> manager, ApplicationUser user, string? password)
    {
        if (string.IsNullOrEmpty(password))
            return Task.FromResult(IdentityResult.Success);

        var value = password.Trim().ToLowerInvariant();
        var word = WithoutEnding(value);
        var rejected = CommonPasswords.Value.Contains(value) || CommonPasswords.Value.Contains(word) ||
            ContextWords(user).Any(context => context == value || context == word);
        return Task.FromResult(rejected
            ? IdentityResult.Failed(new IdentityError
            {
                Code = "PasswordTooCommon",
                Description = "This password is among the first ones an attacker tries: it is commonly used or made of your name, email or AuthCenter. Choose another one."
            })
            : IdentityResult.Success);
    }

    /// <summary>The password without up to five digits or symbols at its end.</summary>
    private static string WithoutEnding(string value)
    {
        var length = value.Length;
        while (length > 0 && !char.IsLetter(value[length - 1]))
            length--;
        return value.Length - length <= MaximumEnding ? value[..length] : value;
    }

    private static IEnumerable<string> ContextWords(ApplicationUser user)
    {
        yield return "authcenter";
        var name = (user.FullName ?? string.Empty).ToLowerInvariant();
        var email = (user.Email ?? string.Empty).ToLowerInvariant();
        foreach (var word in new[] { email, email.Split('@')[0], name, name.Replace(" ", string.Empty, StringComparison.Ordinal) })
        {
            if (word.Length >= MinimumContextWord)
                yield return word;
        }
    }

    private static HashSet<string> Load()
    {
        using var stream = typeof(CommonPasswordValidator).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The embedded resource {ResourceName} is missing.");
        using var reader = new StreamReader(stream);
        var passwords = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0 && line[0] != '#')
                passwords.Add(line);
        }
        return passwords;
    }
}
