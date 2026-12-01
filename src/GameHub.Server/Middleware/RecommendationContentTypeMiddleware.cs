using System.Net;
using System.Net.Http.Headers;

namespace GameHub.Server.Middleware;

public static class RecommendationContentTypeMiddleware
{
    public static async Task InvokeAsync(HttpListenerContext context, RequestHandler next)
    {
        var request = context.Request;
        if (request.HttpMethod == "POST"
            && request.Url?.AbsolutePath == "/games/recommendations"
            && !IsJsonContentType(request.ContentType))
        {
            await ResponseWriter.SendAsync(
                context.Response,
                "Отправьте запрос с типом содержимого application/json.",
                HttpStatusCode.UnsupportedMediaType);
            return;
        }

        await next(context);
    }

    private static bool IsJsonContentType(string? contentType)
    {
        return MediaTypeHeaderValue.TryParse(contentType, out var type)
            && string.Equals(type.MediaType, "application/json", StringComparison.OrdinalIgnoreCase);
    }
}
