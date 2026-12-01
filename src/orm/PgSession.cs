using Npgsql;

namespace GameHub.Orm;

public class PgSession
{
    private readonly NpgsqlDataSource? _dataSource;
    private readonly NpgsqlTransaction? _transaction;

    internal PgSession(NpgsqlDataSource dataSource) => _dataSource = dataSource;

    internal PgSession(NpgsqlTransaction transaction) => _transaction = transaction;

    public PgTable<TEntity, TKey> Table<TEntity, TKey>()
        where TEntity : class, new()
        where TKey : notnull => new(this);

    public async Task<int> ExecuteAsync(
        string sql,
        CancellationToken cancellationToken = default,
        params NpgsqlParameter[] parameters)
    {
        await using var command = CreateCommand(sql);
        command.Parameters.AddRange(parameters);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<T?> QueryFirstOrDefaultAsync<T>(
        string sql,
        Func<NpgsqlDataReader, T> read,
        CancellationToken cancellationToken = default,
        params NpgsqlParameter[] parameters)
    {
        await using var command = CreateCommand(sql);
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? read(reader) : default;
    }

    public async Task<IReadOnlyList<T>> QueryAsync<T>(
        string sql,
        Func<NpgsqlDataReader, T> read,
        CancellationToken cancellationToken = default,
        params NpgsqlParameter[] parameters)
    {
        await using var command = CreateCommand(sql);
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<T>();
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(read(reader));

        return rows;
    }

    internal NpgsqlCommand CreateCommand(string sql)
    {
        if (_transaction is null)
            return _dataSource!.CreateCommand(sql);

        var connection = _transaction.Connection
            ?? throw new InvalidOperationException("The PostgreSQL transaction is no longer active.");
        return new NpgsqlCommand(sql, connection, _transaction);
    }
}
