using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using SmartShop.Api.Chat;

namespace SmartShop.Api.Hosting;

public sealed class PublicRateLimitOptions
{
    // Each chat turn costs one or more Gemini calls plus an embedding call; a person types far slower than this.
    public int ChatPermitsPerMinute { get; set; } = 10;
    // Session creation and state reads are cheap but create rows; generous enough for page reloads and tabs.
    public int SessionPermitsPerMinute { get; set; } = 20;
}

/// <summary>
/// Per-client fixed-window limits for the public, cost-bearing endpoints only. Policies are opt-in per
/// endpoint, so /mcp (service-to-service, already authenticated), health probes and static files are never limited.
/// </summary>
public static class PublicRateLimiting
{
    public const string ChatPolicy = "public-chat";
    public const string SessionPolicy = "public-sessions";

    public static IServiceCollection AddPublicRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection("RateLimiting").Get<PublicRateLimitOptions>() ?? new PublicRateLimitOptions();

        // Cloud Run's front end appends the real client address as the last X-Forwarded-For entry.
        // ForwardLimit = 1 reads only that entry, so values a client prepends itself are ignored.
        services.Configure<ForwardedHeadersOptions>(forwarded =>
        {
            forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
            forwarded.ForwardLimit = 1;
            forwarded.KnownIPNetworks.Clear();
            forwarded.KnownProxies.Clear();
        });

        return services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.AddPolicy(ChatPolicy, context => PerClient(context, ChatPolicy, options.ChatPermitsPerMinute));
            limiter.AddPolicy(SessionPolicy, context => PerClient(context, SessionPolicy, options.SessionPermitsPerMinute));
            limiter.OnRejected = async (rejected, cancellationToken) =>
            {
                if (rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                {
                    rejected.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
                }
                await rejected.HttpContext.Response.WriteAsJsonAsync(
                    new { error = new ErrorDto("rate_limited", "Too many requests. Please wait and try again.") }, cancellationToken);
            };
        });
    }

    private static RateLimitPartition<string> PerClient(HttpContext context, string policy, int permitsPerMinute) =>
        RateLimitPartition.GetFixedWindowLimiter(
            $"{policy}:{context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            });
}
