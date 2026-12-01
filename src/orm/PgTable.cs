using Npgsql;

namespace GameHub.Orm;

public sealed class PgTable<TEntity, TKey>
    where TEntity : class, new()
    where TKey : notnull
{
    private readonly PgSession _session;
    private readonly EntityMap<TEntity> _map = EntityMap<TEntity>.Instance;

    internal PgTable(PgSession session)
    {
        if (_map.KeyType != typeof(TKey))
            throw new InvalidOperationException($"{typeof(TEntity).Name} requires a key of type {_map.KeyType.Name}.");

        _session = session;
    }

    public Task<TEntity?> FindAsync(TKey id, CancellationToken cancellationToken = default) =>
        QueryFirstOrDefaultAsync(_map.FindSql, cancellationToken, _map.KeyParameter(id));

    public Task<TEntity?> QueryFirstOrDefaultAsync(
        string sql,
        CancellationToken cancellationToken = default,
        params NpgsqlParameter[] parameters) =>
        _session.QueryFirstOrDefaultAsync(
            sql, reader => _map.Read(reader, _map.GetOrdinals(reader)), cancellationToken, parameters);

    public Task<int> InsertAsync(TEntity entity, CancellationToken cancellationToken = default) =>
        _session.ExecuteAsync(_map.InsertSql, cancellationToken, _map.InsertParameters(entity));

    public Task<int> UpdateAsync(TEntity entity, CancellationToken cancellationToken = default) =>
        _session.ExecuteAsync(_map.UpdateSql, cancellationToken, _map.UpdateParameters(entity));

    public Task<int> DeleteAsync(TKey id, CancellationToken cancellationToken = default) =>
        _session.ExecuteAsync(_map.DeleteSql, cancellationToken, _map.KeyParameter(id));

    public Task<int> UpsertAsync(TEntity entity, CancellationToken cancellationToken = default) =>
        _session.ExecuteAsync(_map.UpsertSql, cancellationToken, _map.InsertParameters(entity));

    public async Task<IReadOnlyList<TEntity>> QueryAsync(
        string sql,
        CancellationToken cancellationToken = default,
        params NpgsqlParameter[] parameters)
    {
        await using var command = _session.CreateCommand(sql);
        command.Parameters.AddRange(parameters);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ordinals = _map.GetOrdinals(reader);
        var entities = new List<TEntity>();
        while (await reader.ReadAsync(cancellationToken))
            entities.Add(_map.Read(reader, ordinals));

        return entities;
    }
}
