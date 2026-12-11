using System.Net;
using System.Text;
using System.Text.Json;

namespace GameHub.Server;

public static class ResponseWriter
{
    public static Task SendAsync(
        HttpListenerResponse response,
        string text,
        HttpStatusCode statusCode,
        string contentType = "text/plain; charset=utf-8") =>
        SendBodyAsync(response, Encoding.UTF8.GetBytes(text), statusCode, contentType);

    public static Task SendJsonAsync<T>(
        HttpListenerResponse response, T value, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        SendBodyAsync(response, JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web),
            statusCode, "application/json; charset=utf-8");

    public static void SendNoContent(HttpListenerResponse response)
    {
        response.StatusCode = (int)HttpStatusCode.NoContent;
        response.Close();
    }

    private static async Task SendBodyAsync(
        HttpListenerResponse response, byte[] body, HttpStatusCode statusCode, string contentType)
    {
        response.StatusCode = (int)statusCode;
        response.ContentType = contentType;
        response.ContentLength64 = body.Length;
        await response.OutputStream.WriteAsync(body);
        response.Close();
    }
}
