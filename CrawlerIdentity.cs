using System.Net;

namespace CrawlerVerification;

public sealed record ApprovedCrawlerRule(IReadOnlyList<string> Tokens, Func<IPAddress, bool> MatchesIp)
{
    public bool Matches(string? userAgent, IPAddress? clientIp) =>
        clientIp is not null &&
        Tokens.Any(token => CrawlerIdentity.ContainsToken(userAgent, token)) &&
        MatchesIp(clientIp.IsIPv4MappedToIPv6 ? clientIp.MapToIPv4() : clientIp);
}

public static class CrawlerIdentity
{
    public static bool ContainsToken(string? userAgent, string? token)
    {
        if (string.IsNullOrEmpty(userAgent) || string.IsNullOrEmpty(token) || userAgent.Length > 1_024)
            return false;

        var searchIndex = 0;
        while (true)
        {
            var tokenIndex = userAgent.IndexOf(token, searchIndex, StringComparison.OrdinalIgnoreCase);
            if (tokenIndex < 0)
                return false;

            var tokenEnd = tokenIndex + token.Length;
            if ((tokenIndex == 0 || !IsTokenCharacter(userAgent[tokenIndex - 1])) &&
                (tokenEnd == userAgent.Length || !IsTokenCharacter(userAgent[tokenEnd])))
                return true;

            searchIndex = tokenEnd;
        }
    }

    private static bool IsTokenCharacter(char value) =>
        char.IsAsciiLetterOrDigit(value) || value is '_' or '-';
}
