using System.Text.RegularExpressions;

namespace AuthCenter.Api.Extensions;

/// <summary>
/// The pages of the public site. They hold the text for both values of <c>Organizations:Enabled</c>, so
/// that the site does not announce what is switched off; each mark stands on a line of its own.
/// </summary>
public static partial class SitePages
{
    /// <summary>
    /// Leaves the blocks between <c>&lt;!-- self-service --&gt;</c> and <c>&lt;!-- /self-service --&gt;</c> or,
    /// when it is off, those between <c>&lt;!-- by-request --&gt;</c> and <c>&lt;!-- /by-request --&gt;</c>.
    /// Fails on a block that is not closed.
    /// </summary>
    public static string Render(string html, bool selfService)
    {
        var kept = selfService ? "self-service" : "by-request";
        var page = Block().Replace(html, block => Whole(block.Groups["body"].Value, block.Groups["name"].Value == kept));
        return Whole(page, keep: true);
    }

    private static string Whole(string html, bool keep)
    {
        if (Mark().Match(html) is { Success: true } mark)
            throw new InvalidOperationException($"A page of the public site has a block that is not closed: {mark.Value}.");
        return keep ? html : "";
    }

    [GeneratedRegex(@"^[ \t]*<!-- (?<name>self-service|by-request) -->\r?\n(?<body>.*?)^[ \t]*<!-- /\k<name> -->\r?\n", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Block();

    [GeneratedRegex("<!-- /?(?:self-service|by-request) -->")]
    private static partial Regex Mark();
}
