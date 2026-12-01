namespace CrawlerVerification;

public enum CrawlerPurpose { Search, UserInitiated, Training, Other }

public sealed record CrawlerFeed(string Id, Uri Endpoint);
public sealed record CrawlerProvider(string Id, string FeedId, IReadOnlyList<string> Tokens, CrawlerPurpose Purpose);

public static class CrawlerCatalog
{
    public static IReadOnlyList<CrawlerFeed> Feeds { get; } = Array.AsReadOnly(new[]
    {
        new CrawlerFeed("google", new("https://developers.google.com/static/crawling/ipranges/common-crawlers.json")),
        new CrawlerFeed("bing", new("https://www.bing.com/toolbox/bingbot.json")),
        new CrawlerFeed("openai-search", new("https://openai.com/searchbot.json")),
        new CrawlerFeed("openai-user", new("https://openai.com/chatgpt-user.json")),
        new CrawlerFeed("openai-training", new("https://openai.com/gptbot.json")),
        new CrawlerFeed("anthropic", new("https://claude.com/crawling/bots.json")),
        new CrawlerFeed("perplexity-search", new("https://www.perplexity.ai/perplexitybot.json")),
        new CrawlerFeed("perplexity-user", new("https://www.perplexity.ai/perplexity-user.json"))
    });

    public static IReadOnlyList<CrawlerProvider> Providers { get; } = Array.AsReadOnly(new[]
    {
        Provider("googlebot", "google", CrawlerPurpose.Search, "Googlebot", "Googlebot-Image", "Googlebot-Video", "Googlebot-News"),
        Provider("bingbot", "bing", CrawlerPurpose.Search, "bingbot"),
        Provider("oai-search", "openai-search", CrawlerPurpose.Search, "OAI-SearchBot"),
        Provider("chatgpt-user", "openai-user", CrawlerPurpose.UserInitiated, "ChatGPT-User"),
        Provider("gptbot", "openai-training", CrawlerPurpose.Training, "GPTBot"),
        Provider("claude-search", "anthropic", CrawlerPurpose.Search, "Claude-SearchBot"),
        Provider("claude-user", "anthropic", CrawlerPurpose.UserInitiated, "Claude-User"),
        Provider("claudebot", "anthropic", CrawlerPurpose.Training, "ClaudeBot"),
        Provider("perplexitybot", "perplexity-search", CrawlerPurpose.Search, "PerplexityBot"),
        Provider("perplexity-user", "perplexity-user", CrawlerPurpose.UserInitiated, "Perplexity-User")
    });

    private static CrawlerProvider Provider(string id, string feed, CrawlerPurpose purpose, params string[] tokens) =>
        new(id, feed, Array.AsReadOnly(tokens), purpose);
}
