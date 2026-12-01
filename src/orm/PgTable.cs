using System.Linq.Expressions;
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
        _map.ValidateKey(typeof(TKey));
        _session = session;
    }

    public PgQuery<TEntity> Query() => new(_session);

    public PgQuery<TEntity> Where(Expression<Func<TEntity, bool>> predicate) => Query().Where(predicate);

    public Task<TEntity?> FindAsync(TKey id, CancellationToken cancellationToken = default) =>
        ReadFirstAsync(_map.FindSql, _map.KeyParameters(id), cancellationToken);

    public Task<int> InsertAsync(TEntity entity, CancellationToken cancellationToken = default) =>
        _session.ExecuteAsync(_map.InsertSql, cancellationToken, _map.InsertParameters(entity));

    public async Task<int> InsertManyAsync(IEnumerable<TEntity> entities, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entities);
        await using var batch = _session.CreateBatch();
        foreach (var entity in entities)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var command = new NpgsqlBatchCommand(_map.InsertSql);
            command.Parameters.AddRange(_map.InsertParameters(entity));
            batch.BatchCommands.Add(command);
        }

        return batch.BatchCommands.Count == 0 ? 0 : await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<TEntity> InsertReturningAsync(TEntity entity, CancellationToken cancellationToken = default) =>
        await ReadFirstAsync(_map.InsertReturningSql, _map.InsertParameters(entity), cancellationToken)
        ?? throw new InvalidOperationException($"Inserting {typeof(TEntity).Name} did not return a row.");

    public Task<int> UpdateAsync(TEntity entity, CancellationToken cancellationToken = default) =>
        _session.ExecuteAsync(
            _map.UpdateSql ?? throw new InvalidOperationException("The mapping has no updatable columns."),
            cancellationToken, _map.UpdateParameters(entity));

    public Task<int> DeleteAsync(TKey id, CancellationToken cancellationToken = default) =>
        _session.ExecuteAsync(_map.DeleteSql, cancellationToken, _map.KeyParameters(id));

    public Task<int> UpsertAsync(TEntity entity, CancellationToken cancellationToken = default) =>
        _session.ExecuteAsync(
            _map.UpsertSql ?? throw new InvalidOperationException("Upsert requires a key supplied by the caller."),
            cancellationToken, _map.InsertParameters(entity));

    private Task<TEntity?> ReadFirstAsync(string sql, NpgsqlParameter[] parameters, CancellationToken cancellationToken) =>
        _session.QueryFirstOrDefaultAsync(
            sql, reader => _map.Read(reader, _map.Ordinals), cancellationToken, parameters);
}
