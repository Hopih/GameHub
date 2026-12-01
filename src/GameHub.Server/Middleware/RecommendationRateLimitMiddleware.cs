using System.Net;
using System.Threading.RateLimiting;

namespace GameHub.Server.Middleware;

public sealed class RecommendationRateLimitMiddleware : IDisposable
{
    private readonly PartitionedRateLimiter<IPAddress> _limiter =
        PartitionedRateLimiter.Create<IPAddress, IPAddress>(CreatePartition);

    public async Task InvokeAsync(HttpListenerContext context, RequestHandler next)
    {
        var request = context.Request;
        if (request.HttpMethod == "POST" && request.Url?.AbsolutePath == "/games/recommendations")
        {
            var address = request.RemoteEndPoint?.Address ?? IPAddress.None;
            using var permit = _limiter.AttemptAcquire(address);
            if (!permit.IsAcquired)
            {
                await ResponseWriter.SendAsync(
                    context.Response,
                    "Слишком много запросов. Попробуйте позже.",
                    HttpStatusCode.TooManyRequests);
                return;
            }
        }

        await next(context);
    }

    public void Dispose()
    {
        _limiter.Dispose();
    }

    private static RateLimitPartition<IPAddress> CreatePartition(IPAddress address)
    {
        return RateLimitPartition.GetFixedWindowLimiter(address, CreateOptions);
    }

    private static FixedWindowRateLimiterOptions CreateOptions(IPAddress _)
    {
        return new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = false
        };
    }
}
