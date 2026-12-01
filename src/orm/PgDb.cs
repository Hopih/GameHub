using Npgsql;

namespace GameHub.Orm;

public sealed class PgDb : PgSession, IAsyncDisposable
{
    private readonly NpgsqlDataSource _dataSource;

    public PgDb(string connectionString) : this(NpgsqlDataSource.Create(connectionString))
    {
    }

    private PgDb(NpgsqlDataSource dataSource) : base(dataSource)
    {
        _dataSource = dataSource;
    }

    public async Task InTransactionAsync(
        Func<PgSession, CancellationToken, Task> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        await InTransactionAsync(async (session, token) =>
        {
            await action(session, token);
            return true;
        }, cancellationToken);
    }

    public async Task<TResult> InTransactionAsync<TResult>(
        Func<PgSession, CancellationToken, Task<TResult>> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var result = await action(new PgSession(transaction), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<bool> PingAsync(CancellationToken cancellationToken = default) =>
        await QueryFirstOrDefaultAsync("SELECT 1", static reader => reader.GetInt32(0), cancellationToken) == 1;

    internal async Task ApplySchemaAsync(string resourceName, CancellationToken cancellationToken)
    {
        using var schema = typeof(PgDb).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Schema resource {resourceName} was not embedded.");
        using var reader = new StreamReader(schema);
        var sql = await reader.ReadToEndAsync(cancellationToken);
        await InTransactionAsync((session, token) => session.ExecuteAsync(sql, token), cancellationToken);
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();
}
