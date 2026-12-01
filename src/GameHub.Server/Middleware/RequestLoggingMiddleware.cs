using System.Diagnostics;
using System.Net;

namespace GameHub.Server.Middleware;

public static class RequestLoggingMiddleware
{
    public static async Task InvokeAsync(HttpListenerContext context, RequestHandler next)
    {
        var method = context.Request.HttpMethod;
        var path = context.Request.Url?.AbsolutePath;
        var timer = Stopwatch.StartNew();

        try
        {
            await next(context);
        }
        finally
        {
            Console.WriteLine($"{method} {path} — {timer.ElapsedMilliseconds} мс");
        }
    }
}
