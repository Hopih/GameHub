using GameHub.Orm;
using GameHub.Server;
using GameHub.Server.Controllers;
using GameHub.Server.Infrastructure;
using GameHub.Server.Middleware;
using GameHub.Server.Redis;
using GameHub.Server.Auth;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Text;
using System.Text.Json;

string? apiKey = Environment.GetEnvironmentVariable("RAWG_API_KEY");
string? connectionString = Environment.GetEnvironmentVariable("GAMEHUB_CONNECTION_STRING");
string? localHttpPrefix = null;
string settingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.Local.json");
var jwtOptions = new JwtOptions();

if (File.Exists(settingsPath))
{
    using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath));
    if (string.IsNullOrWhiteSpace(apiKey)
        && settings.RootElement.TryGetProperty("RawgApiKey", out var rawgApiKey))
    {
        apiKey = rawgApiKey.GetString();
    }

    if (string.IsNullOrWhiteSpace(connectionString)
        && settings.RootElement.TryGetProperty("DatabaseConnectionString", out var databaseConnectionString))
    {
        connectionString = databaseConnectionString.GetString();
    }

    if (settings.RootElement.TryGetProperty(JwtOptions.Section, out var jwtSettings))
        jwtOptions = jwtSettings.Deserialize<JwtOptions>(JsonSerializerOptions.Web) ?? jwtOptions;

    if (settings.RootElement.TryGetProperty("HttpPrefix", out var httpPrefix))
        localHttpPrefix = httpPrefix.GetString();
}

if (string.IsNullOrWhiteSpace(apiKey))
{
    throw new InvalidOperationException("Задайте RAWG_API_KEY или RawgApiKey в appsettings.Local.json.");
}

var embeddingsUrl = new Uri(Environment.GetEnvironmentVariable("GAMEHUB_EMBEDDINGS_URL") ?? "http://127.0.0.1:18081");
var qdrantUrl = new Uri(Environment.GetEnvironmentVariable("GAMEHUB_QDRANT_URL") ?? "http://127.0.0.1:6333");

var services = new ServiceCollection();
var providerOptions = new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true };
// Use the parameterless constructor so the client owns its default HTTP handler.
services.AddSingleton(_ => new HttpClient());
services.AddSingleton(provider => new RawgClient(provider.GetRequiredService<HttpClient>(), apiKey));
services.AddSingleton(provider => new EmbeddingClient(provider.GetRequiredService<HttpClient>(), embeddingsUrl));
services.AddSingleton(provider => new GameSearchIndex(provider.GetRequiredService<HttpClient>(), qdrantUrl));

var command = args.FirstOrDefault();
if (command is "--import-games" or "--backfill-game-tags")
{
    var target = GameIndexImporter.GameCount;
    if (command == "--backfill-game-tags" && args.Length != 1)
    {
        Console.Error.WriteLine("Запустите --backfill-game-tags без дополнительных аргументов.");
        Environment.ExitCode = 2;
        return;
    }
    if (command == "--import-games" &&
        (args.Length > 2 || args.Length == 2 && (!int.TryParse(args[1], out target) || target is < 1 or > GameIndexImporter.GameCount)))
    {
        Console.Error.WriteLine($"Укажите число игр от 1 до {GameIndexImporter.GameCount} или запустите --import-games без числа.");
        Environment.ExitCode = 2;
        return;
    }

    services.AddSingleton<GameIndexImporter>();
    await using var importProvider = services.BuildServiceProvider(providerOptions);
    using var importCancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelImport = (_, ev) =>
    {
        ev.Cancel = true;
        importCancellation.Cancel();
    };
    Console.CancelKeyPress += cancelImport;
    try
    {
        var importer = importProvider.GetRequiredService<GameIndexImporter>();
        if (command == "--backfill-game-tags")
            await importer.BackfillPublishedTagsAsync(importCancellation.Token);
        else
            await importer.RunAsync(target, importCancellation.Token);
    }
    catch (OperationCanceledException) when (importCancellation.IsCancellationRequested)
    {
        Console.Error.WriteLine("Импорт остановлен. Повтор команды продолжит загрузку.");
        Environment.ExitCode = 130;
    }
    catch (HttpRequestException error)
    {
        Console.Error.WriteLine($"Импорт остановлен. HTTP: {error.StatusCode?.ToString() ?? "сервис недоступен"}.");
        Environment.ExitCode = 1;
    }
    catch (Exception error) when (error is IOException or InvalidDataException)
    {
        Console.Error.WriteLine(error.Message);
        Environment.ExitCode = 1;
    }
    finally
    {
        Console.CancelKeyPress -= cancelImport;
    }
    return;
}

if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException("Задайте GAMEHUB_CONNECTION_STRING или DatabaseConnectionString в appsettings.Local.json.");
}

var jwtKey = Environment.GetEnvironmentVariable("GAMEHUB_JWT_KEY");
if (!string.IsNullOrWhiteSpace(jwtKey))
    jwtOptions.Key = jwtKey;

if (string.IsNullOrWhiteSpace(jwtOptions.Key) || Encoding.UTF8.GetByteCount(jwtOptions.Key) < 32)
    throw new InvalidOperationException("Задайте ключ JWT длиной не менее 32 байт в GAMEHUB_JWT_KEY или Jwt.Key в appsettings.Local.json.");

if (string.IsNullOrWhiteSpace(jwtOptions.Issuer) || string.IsNullOrWhiteSpace(jwtOptions.Audience) ||
    jwtOptions.AccessTokenMinutes <= 0 || jwtOptions.RefreshTokenDays <= 0)
    throw new InvalidOperationException("Проверьте издателя, получателя и сроки действия в разделе Jwt.");

var rerankerUrl = string.Equals(Environment.GetEnvironmentVariable("GAMEHUB_RERANKER_ENABLED"), "false", StringComparison.OrdinalIgnoreCase)
    ? null : new Uri(Environment.GetEnvironmentVariable("GAMEHUB_RERANKER_URL") ?? "http://127.0.0.1:18083");
var cacheTtl = Environment.GetEnvironmentVariable("GAMEHUB_CACHE_TTL_SECONDS") is { } cacheTtlSeconds
    ? TimeSpan.FromSeconds(int.Parse(cacheTtlSeconds)) : (TimeSpan?)null;
ArgumentOutOfRangeException.ThrowIfLessThan(cacheTtl.GetValueOrDefault(), TimeSpan.Zero);
using var redisCache = await RedisCache.ConnectAsync(cacheTtl != TimeSpan.Zero);

services.AddSingleton(_ => new PgDb(connectionString));
services.AddSingleton(Options.Create(jwtOptions));
services.AddSingleton<PasswordHasher>();
services.AddSingleton<TokenService>();
services.AddSingleton<RefreshSessions>();
services.AddSingleton<FavoritesRepository>();
services.AddSingleton(new SteamNewsCache(redisCache, cacheTtl ?? TimeSpan.FromMinutes(10)));
services.AddSingleton<SteamClient>();
services.AddSingleton<FavoriteSteamNews>();

services.AddSingleton(new RecommendationCache(redisCache, cacheTtl ?? TimeSpan.FromMinutes(5),
    embeddingsUrl, qdrantUrl, rerankerUrl));
services.AddSingleton(provider => new RecommendationTagResolver(provider.GetRequiredService<HttpClient>(),
    provider.GetRequiredService<EmbeddingClient>(), qdrantUrl));
if (rerankerUrl is not null)
{
    services.AddSingleton(provider => new GameReranker(provider.GetRequiredService<HttpClient>(), rerankerUrl,
        provider.GetRequiredService<RawgClient>(), provider.GetRequiredService<GameSearchIndex>()));
}
services.AddSingleton(provider => new SemanticRecommendations(provider.GetRequiredService<RawgClient>(),
    provider.GetRequiredService<EmbeddingClient>(), provider.GetRequiredService<GameSearchIndex>(),
    provider.GetRequiredService<RecommendationTagResolver>(), provider.GetService<GameReranker>()));

services.AddSingleton<HealthController>();
services.AddSingleton<HomeController>();
services.AddSingleton<GamesController>();
services.AddSingleton<RecommendationsController>();
services.AddSingleton<SteamNewsController>();
services.AddSingleton<AuthorizeController>();
services.AddSingleton<FavoritesController>();
services.AddSingleton<SettingsController>();
services.AddSingleton<AdminPanelController>();

services.AddSingleton<Router>();
services.AddSingleton(_ => new StaticFileHandler(Path.Combine(AppContext.BaseDirectory, "wwwroot")));
services.AddSingleton<RecommendationRateLimitMiddleware>();
services.AddSingleton<RequestMiddleware>(RequestLoggingMiddleware.InvokeAsync);
services.AddSingleton<RequestMiddleware>(RecommendationContentTypeMiddleware.InvokeAsync);
services.AddSingleton<RequestMiddleware>(provider => provider.GetRequiredService<RecommendationRateLimitMiddleware>().InvokeAsync);
services.AddSingleton(provider => new HttpServer(provider.GetRequiredService<Router>(),
    provider.GetRequiredService<StaticFileHandler>(), provider.GetServices<RequestMiddleware>().ToArray()));

await using var serverProvider = services.BuildServiceProvider(providerOptions);
var router = serverProvider.GetRequiredService<Router>();
var tokenService = serverProvider.GetRequiredService<TokenService>();
var healthController = serverProvider.GetRequiredService<HealthController>();
var homeController = serverProvider.GetRequiredService<HomeController>();
var gamesController = serverProvider.GetRequiredService<GamesController>();
var recommendationsController = serverProvider.GetRequiredService<RecommendationsController>();
var steamNewsController = serverProvider.GetRequiredService<SteamNewsController>();
var authorizeController = serverProvider.GetRequiredService<AuthorizeController>();
var favoritesController = serverProvider.GetRequiredService<FavoritesController>();
var settingsController = serverProvider.GetRequiredService<SettingsController>();
var adminPanelController = serverProvider.GetRequiredService<AdminPanelController>();

router.Register("GET", "/health", healthController.CheckHealthAsync);
router.Register("GET", "/health/db", healthController.CheckDatabaseAsync);
router.Register("GET", "/", homeController.IndexAsync);
router.Register("GET", "/library", homeController.LibraryAsync);
router.Register("GET", "/recommendations", homeController.RecommendationsAsync);
router.Register("GET", "/news", homeController.NewsAsync);
router.Register("GET","/games", gamesController.GetAllAsync);
router.Register("GET", "/games/featured", gamesController.GetFeaturedAsync);
router.Register("POST", "/games/recommendations", recommendationsController.SearchAsync);
router.RegisterProtected("GET", "/games/recommendations/personal", tokenService, recommendationsController.PersonalAsync);
router.Register("GET", "/steam/search", steamNewsController.SearchAsync);
router.Register("GET", "/steam/news", steamNewsController.GetNewsAsync);
router.Register("POST", "/register", authorizeController.RegisterAsync);
router.Register("POST", "/login", authorizeController.LoginAsync);
router.Register("POST", "/auth/refresh", authorizeController.RefreshAsync);
router.Register("POST", "/auth/logout", authorizeController.LogoutAsync);
router.RegisterProtected("GET", "/auth/me", tokenService, authorizeController.AuthAsync);
router.RegisterProtected("GET", "/favorites", tokenService, favoritesController.ListAsync);
router.RegisterProtected("PUT", "/favorites", tokenService, favoritesController.SaveAsync);
router.RegisterProtected("DELETE", "/favorites", tokenService, favoritesController.DeleteAsync);
router.RegisterProtected("DELETE","/favorites/clear", tokenService, favoritesController.ClearAsync);
router.RegisterProtected("GET", "/settings", tokenService, settingsController.GetAsync);
router.RegisterProtected("PUT", "/settings", tokenService, settingsController.SaveAsync);
router.RegisterProtected("GET", "/steam/news/favorites", tokenService, steamNewsController.FavoritesAsync);
router.RegisterProtectedAdmin("GET", "/admin/games", tokenService, adminPanelController.GetGamesAsync);

var server = serverProvider.GetRequiredService<HttpServer>();
var sessions = serverProvider.GetRequiredService<RefreshSessions>();
string prefix = args.Length > 0 ? args[0] : localHttpPrefix ?? "http://localhost:8080/";
using var cleanupCancellation = new CancellationTokenSource();
var cleanup = sessions.RunCleanupAsync(cleanupCancellation.Token);
try
{
    await server.RunAsync(prefix);
}
finally
{
    cleanupCancellation.Cancel();
    await cleanup;
}
