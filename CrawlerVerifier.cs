using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CrawlerVerification;

/// <summary>Owns feed refresh and bounded, expiring snapshots. Verify never performs I/O.</summary>
public sealed class CrawlerVerifier
{
    private readonly HttpClient client;
    private readonly TimeProvider clock;
    private readonly CrawlerVerificationOptions options;
    private readonly Dictionary<string, FeedState> feeds;
    private readonly CrawlerProvider[] providers;
    private int loopRunning;
    private static readonly Regex SafeId = new("\\A[a-z0-9][a-z0-9-]{0,63}\\z", RegexOptions.CultureInvariant);

    public CrawlerVerifier(HttpClient client, CrawlerVerificationOptions? options = null,
        IEnumerable<CrawlerFeed>? feeds = null, IEnumerable<CrawlerProvider>? providers = null, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        this.client = client;
        clock = timeProvider ?? TimeProvider.System;
        var configured = options ?? new();
        if (configured.RefreshInterval <= TimeSpan.Zero || configured.RetryInterval <= TimeSpan.Zero || configured.RetryInterval > configured.RefreshInterval ||
            configured.MaxSnapshotAge < configured.RefreshInterval || configured.MaxSnapshotAge > TimeSpan.FromDays(30) ||
            configured.RequestTimeout <= TimeSpan.Zero || configured.RequestTimeout > TimeSpan.FromMinutes(5) ||
            configured.MaxPayloadBytes is < 128 or > 16 * 1024 * 1024 || configured.MaxPrefixCount is < 1 or > 100_000)
            throw new ArgumentException("Invalid crawler verification limits.", nameof(options));
        // Copy configuration so callers cannot change security limits during a refresh.
        this.options = new()
        {
            RefreshInterval = configured.RefreshInterval, RetryInterval = configured.RetryInterval,
            MaxSnapshotAge = configured.MaxSnapshotAge, RequestTimeout = configured.RequestTimeout,
            MaxPayloadBytes = configured.MaxPayloadBytes, MaxPrefixCount = configured.MaxPrefixCount,
            CacheDirectory = configured.CacheDirectory is null ? null : Path.GetFullPath(configured.CacheDirectory)
        };
        var selected = (providers ?? CrawlerCatalog.Providers).ToArray();
        if (configured.IncludedProviderIds is { } included)
        {
            var ids = included.ToHashSet(StringComparer.Ordinal);
            if (ids.Count == 0 || ids.Any(id => !selected.Any(p => p.Id == id)))
                throw new ArgumentException("Unknown or empty provider selection.", nameof(options));
            selected = selected.Where(p => ids.Contains(p.Id)).ToArray();
        }
        var definitions = (feeds ?? CrawlerCatalog.Feeds.Where(f => selected.Any(p => p.FeedId == f.Id))).ToArray();
        if (definitions.Length is < 1 or > 64 || definitions.Any(f => !SafeId.IsMatch(f.Id) ||
            !f.Endpoint.IsAbsoluteUri || f.Endpoint.Scheme != "https" || !string.IsNullOrEmpty(f.Endpoint.UserInfo)))
            throw new ArgumentException("Feeds need safe unique IDs and HTTPS endpoints.", nameof(feeds));
        this.feeds = definitions.ToDictionary(f => f.Id, f => new FeedState(f), StringComparer.Ordinal);
        this.providers = selected.Select(p => p with { Tokens = Array.AsReadOnly(p.Tokens.ToArray()) }).ToArray();
        if (this.providers.Length == 0 || this.providers.Select(p => p.Id).Distinct().Count() != this.providers.Length ||
            this.providers.Any(p => !SafeId.IsMatch(p.Id) || !this.feeds.ContainsKey(p.FeedId) || !Enum.IsDefined(p.Purpose) ||
                p.Tokens.Count == 0 || p.Tokens.Any(t => string.IsNullOrWhiteSpace(t) || t.Length > 128)))
            throw new ArgumentException("Providers need unique IDs, tokens and an existing feed.", nameof(providers));
    }

    public CrawlerVerificationResult Verify(string? userAgent, IPAddress? clientIp)
    {
        if (clientIp is null) return new(CrawlerVerificationStatus.MissingClientIp);
        var recognized = false;
        var available = false;
        foreach (var provider in providers)
        {
            if (!provider.Tokens.Any(token => CrawlerIdentity.ContainsToken(userAgent, token))) continue;
            recognized = true;
            var snapshot = Volatile.Read(ref feeds[provider.FeedId].Snapshot);
            if (!IsFresh(snapshot)) continue;
            available = true;
            var rule = new ApprovedCrawlerRule(provider.Tokens, ip => snapshot!.Ranges.Any(range => range.Contains(ip)));
            if (rule.Matches(userAgent, clientIp)) return new(CrawlerVerificationStatus.Verified, provider.Id, provider.Purpose);
        }
        return new(!recognized ? CrawlerVerificationStatus.NoMatchingToken :
            available ? CrawlerVerificationStatus.IpMismatch : CrawlerVerificationStatus.RangesUnavailable);
    }

    public IReadOnlyList<CrawlerFeedStatus> GetFeedStatuses() => feeds.Values.Select(state =>
    {
        var snapshot = Volatile.Read(ref state.Snapshot);
        return new CrawlerFeedStatus(state.Feed.Id, IsFresh(snapshot), snapshot?.FetchedAtUtc, snapshot?.Ranges.Length ?? 0);
    }).ToArray();

    public async Task<CrawlerRefreshResult> RefreshAsync(string feedId, CancellationToken cancellationToken = default)
    {
        if (!feeds.TryGetValue(feedId, out var state)) throw new ArgumentException("Unknown feed.", nameof(feedId));
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            var attemptedAt = clock.GetUtcNow();
            Volatile.Write(ref state.LastAttempt, new Attempt(attemptedAt, false));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, state.Feed.Endpoint);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            var payload = await ReadBoundedAsync(await response.Content.ReadAsStreamAsync(timeout.Token), options.MaxPayloadBytes, timeout.Token);
            var snapshot = new Snapshot(ParseRanges(payload), clock.GetUtcNow());
            Volatile.Write(ref state.Snapshot, snapshot);
            Volatile.Write(ref state.LastAttempt, new Attempt(attemptedAt, true));
            try { await SaveAsync(state.Feed, payload, snapshot.FetchedAtUtc, cancellationToken); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { return new(feedId, true, "ok_memory_only"); }
            return new(feedId, true, "ok");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { return new(feedId, false, "timeout"); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or JsonException or ArgumentException)
        { return new(feedId, false, "refresh_failed"); }
        finally { state.Gate.Release(); }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (options.CacheDirectory is null) return;
        foreach (var state in feeds.Values)
        {
            await state.Gate.WaitAsync(cancellationToken);
            try
            {
                var path = CachePath(state.Feed.Id);
                if (!File.Exists(path)) continue;
                await using var stream = File.OpenRead(path);
                var bytes = await ReadBoundedAsync(stream, options.MaxPayloadBytes * 2 + 4096, cancellationToken);
                var cache = JsonSerializer.Deserialize<CacheDocument>(bytes);
                if (cache is null || cache.Payload is null || cache.Endpoint != state.Feed.Endpoint.AbsoluteUri) continue;
                var restored = new Snapshot(ParseRanges(cache.Payload), cache.FetchedAtUtc);
                if (IsFresh(restored) && (state.Snapshot is null || restored.FetchedAtUtc > state.Snapshot.FetchedAtUtc))
                    Volatile.Write(ref state.Snapshot, restored);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or ArgumentException) { }
            finally { state.Gate.Release(); }
        }
    }

    /// <summary>Run once per verifier instance; cancellation stops refresh without affecting Verify.</summary>
    public async Task RunRefreshLoopAsync(CancellationToken cancellationToken, Action<CrawlerRefreshResult>? onRefresh = null)
    {
        if (Interlocked.CompareExchange(ref loopRunning, 1, 0) != 0)
            throw new InvalidOperationException("A refresh loop is already running.");
        try
        {
            await InitializeAsync(cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                var due = feeds.Values.Where(IsDue).Select(s => s.Feed.Id).ToArray();
                var results = await Task.WhenAll(due.Select(id => RefreshAsync(id, cancellationToken)));
                foreach (var result in results) onRefresh?.Invoke(result);
                await Task.Delay(options.RetryInterval, clock, cancellationToken);
            }
        }
        finally { Volatile.Write(ref loopRunning, 0); }
    }

    private bool IsDue(FeedState state)
    {
        var attempt = Volatile.Read(ref state.LastAttempt);
        return attempt is null || clock.GetUtcNow() - attempt.AtUtc >=
            (attempt.Succeeded ? options.RefreshInterval : options.RetryInterval);
    }

    private bool IsFresh(Snapshot? snapshot) => snapshot is not null && snapshot.FetchedAtUtc <= clock.GetUtcNow() &&
        clock.GetUtcNow() - snapshot.FetchedAtUtc < options.MaxSnapshotAge;

    private IPNetwork[] ParseRanges(byte[] payload)
    {
        if (payload.Length > options.MaxPayloadBytes) throw new InvalidDataException("Payload is too large.");
        using var document = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 16 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("prefixes", out var prefixes) ||
            prefixes.ValueKind != JsonValueKind.Array || prefixes.GetArrayLength() is 0 || prefixes.GetArrayLength() > options.MaxPrefixCount)
            throw new InvalidDataException("Missing or excessive CIDR prefixes.");
        var result = new List<IPNetwork>();
        foreach (var prefix in prefixes.EnumerateArray())
        {
            if (prefix.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid prefix.");
            var ipv4 = prefix.TryGetProperty("ipv4Prefix", out var v4);
            var ipv6 = prefix.TryGetProperty("ipv6Prefix", out var v6);
            if (ipv4 == ipv6) throw new InvalidDataException("Each prefix needs one address family.");
            var field = ipv4 ? v4 : v6;
            if (field.ValueKind != JsonValueKind.String || !IPNetwork.TryParse(field.GetString(), out var network) ||
                network.PrefixLength == 0 ||
                (ipv4 != (network.BaseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)))
                throw new InvalidDataException("Invalid CIDR or overly broad default route.");
            result.Add(network);
        }
        return result.Distinct().ToArray();
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream stream, int limit, CancellationToken token)
    {
        using var result = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(buffer, token)) != 0)
        {
            if (result.Length + count > limit) throw new InvalidDataException("Payload is too large.");
            result.Write(buffer, 0, count);
        }
        return result.ToArray();
    }

    private string CachePath(string id) => Path.Combine(options.CacheDirectory!, id + ".json");
    private async Task SaveAsync(CrawlerFeed feed, byte[] payload, DateTimeOffset fetchedAt, CancellationToken token)
    {
        if (options.CacheDirectory is null) return;
        Directory.CreateDirectory(options.CacheDirectory);
        var temporary = CachePath(feed.Id) + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(new CacheDocument(feed.Endpoint.AbsoluteUri, fetchedAt, payload)), token);
            File.Move(temporary, CachePath(feed.Id), overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private sealed class FeedState(CrawlerFeed feed)
    {
        public CrawlerFeed Feed { get; } = feed;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Snapshot? Snapshot;
        public Attempt? LastAttempt;
    }
    private sealed record Attempt(DateTimeOffset AtUtc, bool Succeeded);
    private sealed record Snapshot(IPNetwork[] Ranges, DateTimeOffset FetchedAtUtc);
    private sealed record CacheDocument(string Endpoint, DateTimeOffset FetchedAtUtc, byte[] Payload);
}
