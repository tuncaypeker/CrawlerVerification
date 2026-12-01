using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CrawlerVerification.AspNetCore;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddCrawlerVerification(this IServiceCollection services,
        Action<CrawlerVerificationOptions>? configure = null)
    {
        var options = services.AddOptions<CrawlerVerificationOptions>();
        if (configure != null) options.Configure(configure);
        services.AddHttpClient("CrawlerVerification", client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddSingleton(provider => new CrawlerVerifier(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient("CrawlerVerification"),
            provider.GetRequiredService<IOptions<CrawlerVerificationOptions>>().Value));
        services.AddHostedService<CrawlerRefreshWorker>();
        return services;
    }
}

internal sealed class CrawlerRefreshWorker(CrawlerVerifier verifier, ILogger<CrawlerRefreshWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Crawler verification refresh worker started.");
        await verifier.RunRefreshLoopAsync(stoppingToken, result =>
        {
            if (!result.Succeeded || result.Reason == "ok_memory_only")
                logger.LogWarning("Crawler feed {FeedId}: {Reason}", result.FeedId, result.Reason);
        });
    }
}
