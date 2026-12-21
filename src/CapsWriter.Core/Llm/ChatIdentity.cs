using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CapsWriter.Core.Llm;

/// <summary>A local comparison key for an explicit provider conversation identifier.</summary>
public sealed partial record ChatIdentity(string Platform, string Key)
{
    [GeneratedRegex(@"^19:[A-Za-z0-9_.+=-]{4,256}@(?:thread\.v2|thread\.tacv2|unq\.gbl\.spaces)$", RegexOptions.CultureInvariant)]
    private static partial Regex TeamsThread();
    [GeneratedRegex(@"^/client/(T[A-Z0-9]{7,})/([CDG][A-Z0-9]{7,})(?:/|$)", RegexOptions.CultureInvariant)]
    private static partial Regex SlackChannel();
    [GeneratedRegex(@"^/channels/(?:@me|[0-9]{15,20})/([0-9]{15,20})(?:/|$)", RegexOptions.CultureInvariant)]
    private static partial Regex DiscordChannel();

    private static ChatIdentity Create(string platform, string id) =>
        new(platform, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(platform + "\n" + id))));

    internal static string? StoredKey(string? key) =>
        key?.Length == 64 && key.All(char.IsAsciiHexDigit) ? key.ToUpperInvariant() : null;

    public static ChatIdentity? FromEvidence(string? evidence)
    {
        if (string.IsNullOrEmpty(evidence) || evidence.Length > 2048) return null;
        if (TeamsThread().IsMatch(evidence)) return Create("teams", evidence);
        if (!Uri.TryCreate(evidence, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;
        if (uri.Host == "app.slack.com" && SlackChannel().Match(uri.AbsolutePath) is { Success: true } slack)
            return Create("slack", slack.Groups[1].Value + "/" + slack.Groups[2].Value);
        if (uri.Host == "discord.com" && DiscordChannel().Match(uri.AbsolutePath) is { Success: true } discord)
            return Create("discord", discord.Groups[1].Value);
        if (uri.Host is not ("teams.microsoft.com" or "teams.cloud.microsoft")) return null;
        var parts = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3 || parts[0] != "l" || parts[1] != "chat") return null;
        string id = Uri.UnescapeDataString(parts[2]);
        return TeamsThread().IsMatch(id) ? Create("teams", id) : null;
    }
}
