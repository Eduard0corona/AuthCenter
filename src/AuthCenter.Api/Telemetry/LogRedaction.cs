using System.Text.RegularExpressions;

namespace AuthCenter.Api.Telemetry;

/// <summary>
/// Takes credentials and people's data out of a text of the log. It is the last barrier, not a permission
/// to log them: messages of exceptions (SQL Server, SMTP) carry values that nobody here chose to write.
/// </summary>
public static class LogRedaction
{
    public const string Redacted = "[redacted]";

    // These run on text that a request may influence: without backtracking, their time grows with its length only.
    private const RegexOptions Options = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;

    /// <summary>Names whose value is never exported, whatever it looks like. TokenId or ResponseCode are not among them.</summary>
    private static readonly Regex SensitiveName = new(
        "(password|pwd|secret|token|otp|pem|privatekey|signingkey|encryptionkey|apikey|connectionstring|authorization|cookie|assertion|body|email|subject)$|^code$",
        Options);

    private static readonly (Regex Pattern, string Replacement)[] Rules =
    [
        (new(@"-----BEGIN [^-]*-----[^-]*(-----END [^-]*-----)?", Options), "[key]"),
        (new(@"\beyJ[\w-]+\.[\w-]+(\.[\w-]*)*", Options), "[token]"),
        (new(@"\b(bearer|basic|dpop) +[\w.~+/=-]+", Options), "$1 " + Redacted),
        // The query of a link may carry a one-time token or a person's data.
        (new(@"(https?://[^\s?#""'<>]+)\?[^\s""'<>]*", Options), "$1?" + Redacted),
        (new(@"([?&](code|state|nonce)=)[^\s&""'<>]+", Options), "$1" + Redacted),
        // password=..., "client_secret":"...", AccountKey=...
        (new(@"(\b[\w-]*(password|pwd|secret|token|apikey|accesskey|accountkey|signingkey|encryptionkey|assertion)[""']?\s*[=:]\s*)(""[^""]*""|'[^']*'|[^\s;&,""'<>]+)", Options), "$1" + Redacted),
        // SQL Server quotes the row that broke a unique index, or the value that did not fit.
        (new(@"(duplicate key value is )\(.*\)", Options), "$1(" + Redacted + ")"),
        (new(@"(truncated value: )'[^']*'", Options), "$1'" + Redacted + "'"),
        (new(@"[\w.!#$%&'*+/=?^`{|}~-]+@[\w-]+(\.[\w-]+)+", Options), "[email]"),
    ];

    public static bool IsSensitive(string name) => SensitiveName.IsMatch(name);

    public static string Clean(string text)
    {
        foreach (var (pattern, replacement) in Rules)
            text = pattern.Replace(text, replacement);
        return text;
    }
}
