namespace CrawlerVerification;

public sealed class CrawlerVerificationOptions
{
    public IReadOnlyCollection<string>? IncludedProviderIds { get; set; }
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromMinutes(5);
    public TimeSpan MaxSnapshotAge { get; set; } = TimeSpan.FromHours(72);
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);
    public int MaxPayloadBytes { get; set; } = 1024 * 1024;
    public int MaxPrefixCount { get; set; } = 10_000;
    // Null means memory only. Applications choose a writable, private runtime directory.
    public string? CacheDirectory { get; set; }
}

public enum CrawlerVerificationStatus { Verified, NoMatchingToken, MissingClientIp, RangesUnavailable, IpMismatch }

public sealed record CrawlerVerificationResult(CrawlerVerificationStatus Status, string? ProviderId = null, CrawlerPurpose? Purpose = null)
{
    public bool IsVerified => Status == CrawlerVerificationStatus.Verified;
}

public sealed record CrawlerRefreshResult(string FeedId, bool Succeeded, string Reason);
public sealed record CrawlerFeedStatus(string FeedId, bool IsAvailable, DateTimeOffset? LastSuccessfulRefreshUtc, int PrefixCount);
