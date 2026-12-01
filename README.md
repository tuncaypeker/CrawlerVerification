# CrawlerVerification

.NET 8 crawler verification with official provider IP feeds, refresh, expiry and optional disk caching. The core library has **no NuGet dependencies**. The optional ASP.NET Core adapter uses the shared ASP.NET Core framework.

Matching requires **both** a complete User-Agent token and an IP from that token's own provider feed. A name alone never grants verified status. Verification does not grant account authentication, authorization, Premium access or a rate-limit bypass; the application decides policy.

## ASP.NET Core

Reference `AspNetCore/CrawlerVerification.AspNetCore.csproj` (or both version-matched packages from your package feed). This repository does not automatically publish packages to NuGet.org.

```csharp
using CrawlerVerification;
using CrawlerVerification.AspNetCore;

builder.Services.AddCrawlerVerification(options =>
{
    // Optional: options.IncludedProviderIds = ["bingbot", "oai-search", "chatgpt-user"];
    options.CacheDirectory = Path.Combine(builder.Environment.ContentRootPath, "App_Data", "crawler-ranges");
});
```

This registers a singleton verifier and a hosted refresh service. It restores fresh disk snapshots, fetches official feeds in the background, refreshes every 24 hours and retries failed refreshes every 5 minutes. Provider failure does not stop the host. Failures are logged using feed ID and reason only. No tokens, request IPs or raw User-Agents are logged.

Use the already-resolved **trusted** client IP from your application's proxy/IP layer:

```csharp
var result = verifier.Verify(request.Headers.UserAgent.ToString(), trustedClientIp);
if (result.IsVerified && result.Purpose is CrawlerPurpose.Search or CrawlerPurpose.UserInitiated)
{
    // Apply your crawler-specific public-page policy.
    // Keep concurrency, account authentication and authorization independent.
}
```

Do not trust arbitrary X-Forwarded-For headers. Configure trusted proxies in your application. IP ownership plus a User-Agent proves membership in the provider's published network, not a particular end user or account.

## Built-in providers

| Provider ID | Tokens | Purpose | Official feed |
| --- | --- | --- | --- |
| googlebot | Googlebot, Googlebot-Image, Googlebot-Video, Googlebot-News | Search | [Google common crawlers](https://developers.google.com/static/crawling/ipranges/common-crawlers.json) |
| bingbot | bingbot | Search | [Bingbot](https://www.bing.com/toolbox/bingbot.json) |
| oai-search | OAI-SearchBot | Search | [OpenAI search](https://openai.com/searchbot.json) |
| chatgpt-user | ChatGPT-User | UserInitiated | [OpenAI user](https://openai.com/chatgpt-user.json) |
| gptbot | GPTBot | Training | [OpenAI training](https://openai.com/gptbot.json) |
| claude-search | Claude-SearchBot | Search | [Anthropic](https://claude.com/crawling/bots.json) |
| claude-user | Claude-User | UserInitiated | Same Anthropic feed |
| claudebot | ClaudeBot | Training | Same Anthropic feed |
| perplexitybot | PerplexityBot | Search | [Perplexity search](https://www.perplexity.ai/perplexitybot.json) |
| perplexity-user | Perplexity-User | UserInitiated | [Perplexity user](https://www.perplexity.ai/perplexity-user.json) |

Three Anthropic rules share one downloaded feed. Other providers never borrow another provider's feed. Googlebot subtypes are explicit because `Googlebot` does not match `Googlebot-Image` under the complete-token matching rule. Training bots are classified separately; verification is not automatic approval for training or unlimited traffic.

Provider documentation: [Google](https://developers.google.com/search/docs/crawling-indexing/verifying-googlebot), [Bing](https://www.bing.com/webmasters/help/how-to-verify-bingbot-3905dc26), [OpenAI](https://developers.openai.com/api/docs/bots), [Anthropic](https://privacy.claude.com/en/articles/8896518-anthropic-explore-t-il-les-donnees-du-web-et-comment-les-proprietaires-de-sites-peuvent-ils-bloquer-l-explorateur), [Perplexity](https://docs.perplexity.ai/docs/resources/perplexity-crawlers).

## Core library without ASP.NET Core

```csharp
using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
var verifier = new CrawlerVerifier(client, new CrawlerVerificationOptions
{
    CacheDirectory = runtimeCacheDirectory // null for memory only
});
await verifier.InitializeAsync();
await verifier.RefreshAsync("bing");
var result = verifier.Verify(userAgent, clientIp);
```

For automatic refresh in another host, run `RunRefreshLoopAsync(stoppingToken)` once for the lifetime of the verifier. Cancel and await it on shutdown. `InitializeAsync` only restores disk cache; it never contacts the network. `Verify` always uses immutable in-memory snapshots and never performs network or disk I/O. `GetFeedStatuses` reports availability, last successful refresh and prefix counts without exposing visitor data. The injected HttpClient remains owned by its caller.

## Failure and cache policy

- A failed feed fetch keeps the last validated snapshot until its maximum age (default 72 hours). After expiry, verification fails closed. The application can still serve the request using its normal anonymous policy.
- No snapshot, missing IP, mismatched IP, unrecognized token and expired snapshots never verify a crawler.
- Each download has a 10-second deadline, a 1 MiB byte limit, 10,000-prefix limit and strict IPv4/IPv6 CIDR validation. Default routes (`/0`) are rejected. Payloads are bounded while streaming, even without Content-Length.
- HTTPS feeds only. The ASP.NET Core adapter disables automatic redirects. A redirected or changed feed must be reviewed and updated explicitly. Do not disable TLS certificate validation.
- Optional disk cache uses safe feed IDs, atomic replacement, original successful-download timestamps, exact feed-endpoint binding and bounded reads. Restart does not extend expiry; corrupted, expired or future-dated cache entries are ignored. Keep the cache directory private and writable only by trusted operators/the application.
- Snapshot age is measured from successful HTTPS retrieval, **not** the provider's `creationTime`: a provider may publish an unchanged list for years. Ordinary refresh failures cannot extend cached trust.
- Disk write failure does not discard validated memory data; the refresh result says `ok_memory_only`.
- Caller cancellation propagates; a per-download timeout is returned as a failed refresh. Retry cadence is bounded by configured intervals.
- No hidden global worker runs in the core package. Use the hosted adapter or manage the core loop explicitly. Do not start multiple loops for one verifier.

Options are copied when constructing the verifier; change configuration by recreating/restarting it. No secrets or configuration sources are required. Built-in endpoints are public IP feeds; tests use fake HTTP responses and documentation IP ranges.

## Existing rule API and custom providers

The original `ApprovedCrawlerRule` and `CrawlerIdentity.ContainsToken` API remains available. IPv4-mapped IPv6 addresses normalize before IP matching; null/missing inputs and oversized User-Agents fail closed.

```csharp
var network = System.Net.IPNetwork.Parse("203.0.113.0/24");
var rule = new ApprovedCrawlerRule(["ExampleBot"], network.Contains);
```

For a managed custom provider, pass `CrawlerFeed` and `CrawlerProvider` collections to `CrawlerVerifier`. Feeds must use the `prefixes` / `ipv4Prefix` / `ipv6Prefix` JSON schema. APIs with other formats, reverse DNS verification and static ranges can still use `ApprovedCrawlerRule` with an application-provided IP predicate. This release does not implement DNS verification or every bot on the internet.

## Build, tests and packages

```sh
dotnet test tests/CrawlerVerification.Tests.csproj -c Release
dotnet pack CrawlerVerification.csproj -c Release -o artifacts
dotnet pack AspNetCore/CrawlerVerification.AspNetCore.csproj -c Release -o artifacts
```

CI runs tests and produces both packages on .NET 8. Tests cover spoofing, provider isolation, IPv4/IPv6, expiry, cache restart/corruption, malformed and oversized feeds, timeouts, cancellation and hosted registration. They require no live provider access. A published package/version should be pinned by consumers; application access/rate-limit policies remain outside this library.
