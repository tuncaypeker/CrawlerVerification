# CrawlerVerification

Verify a crawler by matching its User-Agent token **and** its source IP. A small .NET 8 library with no NuGet dependencies.

Use it when a public site gives verified crawlers a different crawl budget or access to the full version of a registration-gated page. Verification uses the IP policy you supply for each crawler.

## Quick start

Add the project to your application.

```sh
dotnet add YourApp.csproj reference path/to/CrawlerVerification.csproj
```

Create a rule with the provider’s crawler token and published IP ranges. This example uses a documentation-only IP range.

```csharp
using System.Net;
using CrawlerVerification;

var exampleRange = IPNetwork.Parse("203.0.113.0/24");
var rule = new ApprovedCrawlerRule(["ExampleBot"], exampleRange.Contains);

var verified = rule.Matches("ExampleBot/1.0", IPAddress.Parse("203.0.113.20"));
// true
```

A request from outside the range returns `false` even if it sends the same User-Agent. A token embedded in a longer name such as `Fake-ExampleBot` also returns `false`. Token matching is case-insensitive, and IPv4-mapped IPv6 addresses are normalized before the IP check.

## Integrating with a website

1. Read the client IP from the connection. Behind a reverse proxy, configure your framework to trust forwarded IP headers only from your proxies.
2. Use a separate rule for each provider or crawler with a distinct IP list. Load ranges from official sources and refresh them on the provider’s recommended schedule. If a list is unavailable or expired, return `false` from the IP predicate.
3. Use the result for crawler-specific public site behavior. Keep account authentication and authorization independent.

The IP predicate can check a single IP, a CIDR range, or a snapshot of multiple ranges. Your application handles provider discovery, downloads, refresh, and access policy.

## Build from source

```sh
dotnet build CrawlerVerification.csproj
```

Issues and pull requests are welcome. When reporting a matching issue, include a minimal example with documentation IP addresses.
