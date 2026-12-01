using System.Net;
using System.Text;
using System.Text.Json;
using CrawlerVerification.AspNetCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace CrawlerVerification.Tests;

public class CrawlerVerifierTests
{
    private const string Valid = """{"prefixes":[{"ipv4Prefix":"203.0.113.0/24"},{"ipv6Prefix":"2001:db8::/32"}]}""";
    private static readonly CrawlerFeed Feed = new("example", new("https://example.invalid/ranges.json"));
    private static readonly CrawlerProvider Provider = new("examplebot", "example", ["ExampleBot"], CrawlerPurpose.Search);
    private static IPAddress Ip(string value = "203.0.113.10") => IPAddress.Parse(value);
    private static CrawlerVerifier Create(HttpClient client, CrawlerVerificationOptions? options = null, TimeProvider? clock = null) =>
        new(client, options, [Feed], [Provider], clock);
    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value) };

    [Theory]
    [InlineData("ExampleBot/1.0", true)]
    [InlineData("examplebot/1.0", true)]
    [InlineData("(ExampleBot/1.0)", true)]
    [InlineData("Fake-ExampleBot/1.0", false)]
    [InlineData("NotExampleBot/1.0", false)]
    [InlineData("ExampleBot-Fake/1.0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TokenMatchingIsBoundedAndNullSafe(string? ua, bool expected) =>
        Assert.Equal(expected, CrawlerIdentity.ContainsToken(ua, "ExampleBot"));

    [Fact]
    public void InvalidOrLongInputDoesNotVerify()
    {
        Assert.False(CrawlerIdentity.ContainsToken(new string('x', 1025), "x"));
        Assert.False(CrawlerIdentity.ContainsToken("ExampleBot", null));
        Assert.False(CrawlerIdentity.ContainsToken("ExampleBot", ""));
        Assert.False(new ApprovedCrawlerRule(["ExampleBot"], _ => true).Matches("ExampleBot", null));
    }

    [Theory]
    [InlineData("203.0.113.10", true)]
    [InlineData("::ffff:203.0.113.10", true)]
    [InlineData("2001:db8::10", true)]
    [InlineData("198.51.100.10", false)]
    public async Task VerificationRequiresBothTokenAndProviderIp(string address, bool expected)
    {
        var handler = new Handler((_, _) => Task.FromResult(Json(Valid)));
        using var client = new HttpClient(handler);
        var verifier = Create(client);
        Assert.Equal(CrawlerVerificationStatus.RangesUnavailable, verifier.Verify("ExampleBot", Ip(address)).Status);
        Assert.True((await verifier.RefreshAsync("example")).Succeeded);
        var result = verifier.Verify("ExampleBot/1.0", Ip(address));
        Assert.Equal(expected, result.IsVerified);
        if (expected) { Assert.Equal("examplebot", result.ProviderId); Assert.Equal(CrawlerPurpose.Search, result.Purpose); }
        Assert.False(verifier.Verify("Mozilla/5.0", Ip(address)).IsVerified);
        Assert.False(verifier.Verify("Fake-ExampleBot/1.0", Ip(address)).IsVerified);
        Assert.Equal(CrawlerVerificationStatus.MissingClientIp, verifier.Verify("ExampleBot", null).Status);
        Assert.Equal(1, handler.Calls); // Verify performs no network I/O.
    }

    [Fact]
    public async Task ProviderCannotBorrowAnotherProvidersIpFeed()
    {
        using var client = new HttpClient(new Handler((request, _) => Task.FromResult(Json(request.RequestUri!.Host == "a.invalid"
            ? Valid : """{"prefixes":[{"ipv4Prefix":"198.51.100.0/24"}]}"""))));
        var verifier = new CrawlerVerifier(client, feeds: [new("a", new("https://a.invalid")), new("b", new("https://b.invalid"))],
            providers: [new("a", "a", ["BotA"], CrawlerPurpose.Search), new("b", "b", ["BotB"], CrawlerPurpose.Training)]);
        await verifier.RefreshAsync("a"); await verifier.RefreshAsync("b");
        Assert.True(verifier.Verify("BotA", Ip()).IsVerified);
        Assert.False(verifier.Verify("BotB", Ip()).IsVerified);
        Assert.Equal(CrawlerPurpose.Training, verifier.Verify("BotB", Ip("198.51.100.2")).Purpose);
    }

    [Fact]
    public async Task FailureRetainsLastGoodOnlyUntilItExpires()
    {
        var clock = new Clock(); var fail = false;
        using var client = new HttpClient(new Handler((_, _) => fail
            ? Task.FromException<HttpResponseMessage>(new HttpRequestException()) : Task.FromResult(Json(Valid))));
        var verifier = Create(client, clock: clock);
        await verifier.RefreshAsync("example"); fail = true;
        clock.Advance(TimeSpan.FromDays(1));
        Assert.False((await verifier.RefreshAsync("example")).Succeeded);
        Assert.True(verifier.Verify("ExampleBot", Ip()).IsVerified);
        clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal(CrawlerVerificationStatus.RangesUnavailable, verifier.Verify("ExampleBot", Ip()).Status);
        Assert.False(Assert.Single(verifier.GetFeedStatuses()).IsAvailable);
    }

    [Theory]
    [InlineData("broken")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"prefixes\":[]}")]
    [InlineData("{\"prefixes\":[null]}")]
    [InlineData("{\"prefixes\":[{\"ipv4Prefix\":\"0.0.0.0/0\"}]}")]
    [InlineData("{\"prefixes\":[{\"ipv4Prefix\":\"2001:db8::/32\"}]}")]
    [InlineData("{\"prefixes\":[{\"ipv4Prefix\":\"203.0.113.0/24\",\"ipv6Prefix\":\"2001:db8::/32\"}]}")]
    public async Task MalformedFeedDoesNotReplaceGoodSnapshot(string payload)
    {
        var current = Valid;
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Json(current))));
        var verifier = Create(client);
        await verifier.RefreshAsync("example"); current = payload;
        Assert.False((await verifier.RefreshAsync("example")).Succeeded);
        Assert.True(verifier.Verify("ExampleBot", Ip()).IsVerified);
    }

    [Fact]
    public async Task PrefixAndPayloadLimitsAreEnforced()
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Json(Valid))));
        var prefixes = Create(client, new() { MaxPrefixCount = 1 });
        Assert.False((await prefixes.RefreshAsync("example")).Succeeded);
        using var large = new HttpClient(new Handler((_, _) => Task.FromResult(Json(new string(' ', 1024) + Valid))));
        Assert.False((await Create(large, new() { MaxPayloadBytes = 128 }).RefreshAsync("example")).Succeeded);
    }

    [Fact]
    public async Task RealTimeoutReturnsFailureAndCallerCancellationPropagates()
    {
        using var client = new HttpClient(new Handler(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return Json(Valid); }));
        var verifier = Create(client, new() { RequestTimeout = TimeSpan.FromMilliseconds(20) });
        Assert.Equal("timeout", (await verifier.RefreshAsync("example")).Reason);
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => verifier.RefreshAsync("example", cancellation.Token));
    }

    [Fact]
    public async Task DiskCacheRestoresWithoutNetworkAndRestartDoesNotResetExpiry()
    {
        var directory = Path.Combine(Path.GetTempPath(), "crawler-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new Clock(); var options = new CrawlerVerificationOptions { CacheDirectory = directory };
            var handler = new Handler((_, _) => Task.FromResult(Json(Valid)));
            using var client = new HttpClient(handler);
            await Create(client, options, clock).RefreshAsync("example");
            var restored = Create(client, options, clock); await restored.InitializeAsync();
            Assert.True(restored.Verify("ExampleBot", Ip()).IsVerified);
            Assert.Equal(1, handler.Calls);
            clock.Advance(TimeSpan.FromDays(4));
            var expired = Create(client, options, clock); await expired.InitializeAsync();
            Assert.False(expired.Verify("ExampleBot", Ip()).IsVerified);
            Assert.Equal(1, handler.Calls);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task CorruptOrFutureCacheFailsClosed()
    {
        var directory = Path.Combine(Path.GetTempPath(), "crawler-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var clock = new Clock(); using var client = new HttpClient(new Handler((_, _) => throw new InvalidOperationException()));
            var file = Path.Combine(directory, "example.json");
            await File.WriteAllTextAsync(file, "broken");
            var verifier = Create(client, new() { CacheDirectory = directory }, clock); await verifier.InitializeAsync();
            Assert.False(verifier.Verify("ExampleBot", Ip()).IsVerified);
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(new { Endpoint = Feed.Endpoint.AbsoluteUri, FetchedAtUtc = clock.GetUtcNow().AddDays(1), Payload = Encoding.UTF8.GetBytes(Valid) }));
            await verifier.InitializeAsync(); Assert.False(verifier.Verify("ExampleBot", Ip()).IsVerified);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task CacheFromAnotherEndpointIsNotTrusted()
    {
        var directory = Path.Combine(Path.GetTempPath(), "crawler-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Json(Valid))));
            await Create(client, new() { CacheDirectory = directory }).RefreshAsync("example");
            var changed = new CrawlerVerifier(client, new() { CacheDirectory = directory },
                [new("example", new("https://changed.invalid/ranges.json"))], [Provider]);
            await changed.InitializeAsync();
            Assert.False(changed.Verify("ExampleBot", Ip()).IsVerified);
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task DiskFailureDoesNotDiscardValidatedMemorySnapshot()
    {
        var path = Path.GetTempFileName();
        try
        {
            using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Json(Valid))));
            var verifier = Create(client, new() { CacheDirectory = path });
            Assert.Equal(new CrawlerRefreshResult("example", true, "ok_memory_only"), await verifier.RefreshAsync("example"));
            Assert.True(verifier.Verify("ExampleBot", Ip()).IsVerified);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task RefreshLoopRefreshesAllFeedsAndCanBeStoppedAndRestarted()
    {
        using var client = new HttpClient(new Handler((_, _) => Task.FromResult(Json(Valid))));
        var verifier = Create(client);
        using var cancellation = new CancellationTokenSource();
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = verifier.RunRefreshLoopAsync(cancellation.Token, _ => refreshed.TrySetResult());
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(() => verifier.RunRefreshLoopAsync(cancellation.Token));
        Assert.True(verifier.Verify("ExampleBot", Ip()).IsVerified);
        cancellation.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        using var stopped = new CancellationTokenSource(); stopped.Cancel();
        await verifier.RunRefreshLoopAsync(stopped.Token); // no cache: immediately exits
    }

    [Fact]
    public void CatalogSeparatesPurposeAndExplicitGoogleVariants()
    {
        Assert.Equal(10, CrawlerCatalog.Providers.Count);
        Assert.Contains("Googlebot-Image", CrawlerCatalog.Providers.Single(p => p.Id == "googlebot").Tokens);
        Assert.Contains(CrawlerCatalog.Providers, p => p.Id == "gptbot" && p.Purpose == CrawlerPurpose.Training);
        Assert.Contains(CrawlerCatalog.Providers, p => p.Id == "claude-search" && p.Purpose == CrawlerPurpose.Search);
    }

    [Fact]
    public void AspNetCoreRegistrationIsSeparateAndHasBackgroundRefresh()
    {
        var services = new ServiceCollection(); services.AddLogging();
        services.AddCrawlerVerification(options => options.CacheDirectory = null);
        using var provider = services.BuildServiceProvider();
        Assert.NotNull(provider.GetRequiredService<CrawlerVerifier>());
        Assert.Single(provider.GetServices<IHostedService>());
    }

    [Fact]
    public async Task SelectedProvidersLoadOnlyTheirOwnFeeds()
    {
        var handler = new Handler((_, _) => Task.FromResult(Json(Valid)));
        using var client = new HttpClient(handler);
        var verifier = new CrawlerVerifier(client, new() { IncludedProviderIds = ["claude-search", "claude-user"] });
        Assert.Equal("anthropic", Assert.Single(verifier.GetFeedStatuses()).FeedId);
        await verifier.RefreshAsync("anthropic");
        Assert.True(verifier.Verify("Claude-SearchBot", Ip()).IsVerified);
        Assert.False(verifier.Verify("ClaudeBot", Ip()).IsVerified);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public void UnsafeFeedConfigurationIsRejected()
    {
        using var client = new HttpClient();
        Assert.Throws<ArgumentException>(() => Create(client, new() { MaxSnapshotAge = TimeSpan.FromHours(1) }));
        Assert.Throws<ArgumentException>(() => new CrawlerVerifier(client,
            feeds: [new("../escape", new("https://example.invalid"))], providers: [Provider]));
        Assert.Throws<ArgumentException>(() => new CrawlerVerifier(client,
            feeds: [new("example", new("http://example.invalid"))], providers: [Provider]));
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        private int calls;
        public int Calls => calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { Interlocked.Increment(ref calls); return responder(request, token); }
    }
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan elapsed) => now += elapsed;
    }
}
