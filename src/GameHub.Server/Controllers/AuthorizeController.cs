using System.Net;
using System.Net.Mail;
using System.Security.Claims;
using System.Text.Json;
using GameHub.Server.Auth;
using GameHub.Orm;
using GameHub.Server.Models;
using Npgsql;

namespace GameHub.Server.Controllers;

public class AuthorizeController
{
    private const string RefreshCookie = "gamehub_refresh";
    private const int MaxRequestBytes = 16 * 1024;
    private readonly PgDb _database;
    private readonly PasswordHasher _passwordHasher = new();
    private readonly TokenService _tokenService;
    private readonly RefreshSessions _sessions;
    
    public AuthorizeController(PgDb database, TokenService tokenService, RefreshSessions sessions)
    {
        _database = database;
        _tokenService = tokenService;
        _sessions = sessions;
    }

    public async Task RegisterAsync(HttpListenerContext context)
    {
        var request = await ReadRequestAsync<RegisterRequest>(context);
        if (request is null)
            return;

        var nickname = request.Nickname?.Trim();
        var email = request.Email?.Trim();
        var password = request.Password;
        if (string.IsNullOrWhiteSpace(nickname) || nickname.Length > 120 ||
            string.IsNullOrWhiteSpace(email) || email.Length > 120 ||
            !MailAddress.TryCreate(email, out var address) || address.Address != email ||
            string.IsNullOrWhiteSpace(password))
        {
            await ResponseWriter.SendAsync(
                context.Response, "Укажите корректные ник, email и пароль", HttpStatusCode.BadRequest);
            return;
        }

        var passwordHash = _passwordHasher.Hash(password);
        User user;
        try
        {
            user = await _database.Table<User, Guid>().QueryFirstOrDefaultAsync(
                """
                INSERT INTO public.users (nickname, email, password_hash)
                VALUES ($1, $2, $3)
                RETURNING id, nickname, email, password_hash, role, created_at;
                """,
                parameters:
                [
                    new NpgsqlParameter<string> { TypedValue = nickname },
                    new NpgsqlParameter<string> { TypedValue = email },
                    new NpgsqlParameter<string> { TypedValue = passwordHash }
                ])
                ?? throw new InvalidOperationException("Не удалось получить созданного пользователя.");
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await ResponseWriter.SendAsync(
                context.Response, "Ник или email уже занят", HttpStatusCode.Conflict);
            return;
        }

        await ResponseWriter.SendAsync(
            context.Response, JsonSerializer.Serialize(user, JsonSerializerOptions.Web),
            HttpStatusCode.Created, "application/json; charset=utf-8");
    }

    public async Task LoginAsync(HttpListenerContext context)
    {
        if (!await AllowSessionRequestAsync(context))
            return;

        var request = await ReadRequestAsync<LoginRequest>(context);
        if (request is null)
            return;
        var email = request.Email?.Trim();
        var password = request.Password;
        if (string.IsNullOrWhiteSpace(email) || email.Length > 120 || string.IsNullOrWhiteSpace(password))
        {
            await ResponseWriter.SendAsync(
                context.Response, "Укажите email и пароль", HttpStatusCode.BadRequest);
            return;
        }

        var user = await FindUserByEmailAsync(email);
        if (user is null)
            _passwordHasher.VerifyDummy(password);

        if (user is null || !_passwordHasher.Verify(password, user.PasswordHash))
        {
            await ResponseWriter.SendAsync(
                context.Response, "Неверный email или пароль", HttpStatusCode.Unauthorized);
            return;
        }

        var refresh = await _sessions.CreateAsync(user.Id);
        await SendSessionAsync(context, user, refresh.Token, refresh.ExpiresAt);
    }

    public async Task RefreshAsync(HttpListenerContext context)
    {
        if (!await AllowSessionRequestAsync(context))
            return;

        var token = ReadRefreshCookie(context.Request);
        var session = token is null ? null : await _sessions.RotateAsync(token);
        if (session is not { } refreshed)
        {
            await ResponseWriter.SendAsync(
                context.Response, "Сессия закончилась. Войдите снова.", HttpStatusCode.Unauthorized);
            return;
        }

        await SendSessionAsync(context, refreshed.User, refreshed.Token, refreshed.ExpiresAt);
    }

    public async Task LogoutAsync(HttpListenerContext context)
    {
        if (!await AllowSessionRequestAsync(context))
            return;

        var token = ReadRefreshCookie(context.Request);
        if (token is not null)
            await _sessions.RevokeAsync(token);

        SetRefreshCookie(context, "", 0);
        context.Response.StatusCode = (int)HttpStatusCode.NoContent;
        context.Response.Close();
    }

    public async Task AuthAsync(HttpListenerContext context, Guid userId, ClaimsIdentity identity)
    {
        var profile = new
        {
            id = userId,
            nickname = identity.FindFirst(AppClaims.Name)?.Value,
            email = identity.FindFirst(AppClaims.Email)?.Value,
            role = identity.FindFirst(AppClaims.Role)?.Value
        };
        await ResponseWriter.SendAsync(
            context.Response, JsonSerializer.Serialize(profile, JsonSerializerOptions.Web),
            HttpStatusCode.OK, "application/json; charset=utf-8");
    }

    private async Task SendSessionAsync(HttpListenerContext context, User user, string refreshToken, DateTime refreshExpiry)
    {
        var (accessToken, expiresAt) = _tokenService.CreateAccessToken(user);
        var maxAge = Math.Max(0, (long)(refreshExpiry - DateTime.UtcNow).TotalSeconds);
        SetRefreshCookie(context, refreshToken, maxAge);
        await ResponseWriter.SendAsync(
            context.Response, JsonSerializer.Serialize(new { accessToken, expiresAt }, JsonSerializerOptions.Web),
            HttpStatusCode.OK, "application/json; charset=utf-8");
    }

    private static string? ReadRefreshCookie(HttpListenerRequest request)
    {
        var token = request.Cookies[RefreshCookie]?.Value;
        return token?.Length == 86 ? token : null;
    }

    private static void SetRefreshCookie(HttpListenerContext context, string token, long maxAge)
    {
        var secure = context.Request.IsSecureConnection || context.Request.Url?.IsLoopback != true;
        context.Response.Headers.Add("Set-Cookie",
            $"{RefreshCookie}={token}; Path=/auth; Max-Age={maxAge}; HttpOnly; SameSite=Strict{(secure ? "; Secure" : "")}");
    }

    private static async Task<bool> AllowSessionRequestAsync(HttpListenerContext context)
    {
        context.Response.Headers.Set("Cache-Control", "no-store");
        var origin = context.Request.Headers["Origin"];
        var url = context.Request.Url;
        if (origin is null ||
            (Uri.TryCreate(origin, UriKind.Absolute, out var source) && url is not null &&
             source.Authority.Equals(url.Authority, StringComparison.OrdinalIgnoreCase) &&
             (source.Scheme == Uri.UriSchemeHttps || (!context.Request.IsSecureConnection && source.Scheme == Uri.UriSchemeHttp))))
            return true;

        await ResponseWriter.SendAsync(
            context.Response, "Источник запроса не разрешён", HttpStatusCode.Forbidden);
        return false;
    }

    private Task<User?> FindUserByEmailAsync(string email) =>
        _database.Table<User, Guid>().QueryFirstOrDefaultAsync(
            """
            SELECT id, nickname, email, password_hash, role, created_at
            FROM public.users
            WHERE lower(email) = lower($1);
            """,
            parameters: new NpgsqlParameter<string> { TypedValue = email });

    private static async Task<T?> ReadRequestAsync<T>(HttpListenerContext context) where T : class
    {
        if (context.Request.ContentLength64 <= MaxRequestBytes)
        {
            var buffer = new byte[MaxRequestBytes + 1];
            var length = await context.Request.InputStream.ReadAtLeastAsync(buffer, buffer.Length, false);
            if (length <= MaxRequestBytes)
            {
                try
                {
                    using var body = new MemoryStream(buffer, 0, length, writable: false);
                    var request = JsonSerializer.Deserialize<T>(body, JsonSerializerOptions.Web);
                    if (request is not null) return request;
                }
                catch (JsonException)
                {
                    // Пустое тело, JSON null и ошибки разбора дают один ответ.
                }

                await ResponseWriter.SendAsync(context.Response, "Некорректный JSON", HttpStatusCode.BadRequest);
                return null;
            }
        }

        await ResponseWriter.SendAsync(context.Response, "Тело запроса превышает 16 КиБ",
            HttpStatusCode.RequestEntityTooLarge);
        return null;
    }

    private sealed record RegisterRequest(string? Nickname, string? Email, string? Password);
    private sealed record LoginRequest(string? Email, string? Password);
}
