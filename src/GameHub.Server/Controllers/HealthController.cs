using System.Net;

using GameHub.Orm;
using Npgsql;

namespace GameHub.Server.Controllers;

public class HealthController
{
    private readonly PgDb _database;

    public HealthController(PgDb database)
    {
        _database = database;
    }

    public async Task CheckHealthAsync(HttpListenerContext context)
    {
        await ResponseWriter.SendAsync(context.Response, "OK", HttpStatusCode.OK);
    }

    public async Task CheckDatabaseAsync(HttpListenerContext context)
    {
        bool available;
        try
        {
            available = await _database.QueryFirstOrDefaultAsync(
                "SELECT 1", static reader => reader.GetInt32(0)) == 1;
        }
        catch (NpgsqlException exception)
        {
            Console.Error.WriteLine($"Не удалось подключиться к PostgreSQL: {exception.Message}");
            available = false;
        }

        await ResponseWriter.SendAsync(
            context.Response,
            available ? "OK" : "База данных недоступна",
            available ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable);
    }
}
