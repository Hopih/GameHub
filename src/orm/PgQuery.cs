using System.Linq.Expressions;
namespace GameHub.Orm;

public sealed class PgQuery<TEntity> where TEntity : class, new()
{
    private readonly PgSession _session;
    private readonly EntityMap<TEntity> _map = EntityMap<TEntity>.Instance;
    private readonly List<Expression<Func<TEntity, bool>>> _filters = [];
    private readonly List<(LambdaExpression Key, bool Descending)> _order = [];
    private bool _forUpdate;

    internal PgQuery(PgSession session) => _session = session;

    public PgQuery<TEntity> Where(Expression<Func<TEntity, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        _filters.Add(predicate);
        return this;
    }

    public PgQuery<TEntity> OrderBy<T>(Expression<Func<TEntity, T>> key) => SetSort(key, false);

    public PgQuery<TEntity> OrderByDescending<T>(Expression<Func<TEntity, T>> key) => SetSort(key, true);

    public PgQuery<TEntity> ThenBy<T>(Expression<Func<TEntity, T>> key) => AddSort(key, false);

    public PgQuery<TEntity> ForUpdate()
    {
        _forUpdate = true;
        return this;
    }

    public Task<IReadOnlyList<TEntity>> ToListAsync(CancellationToken cancellationToken = default)
    {
        var sql = new PgSql();
        var command = BuildSelect(sql, _map.ColumnList);
        return _session.QueryAsync(
            command, reader => _map.Read(reader, _map.Ordinals), cancellationToken, sql.Parameters);
    }

    public Task<TEntity?> FirstOrDefaultAsync(CancellationToken cancellationToken = default)
    {
        var sql = new PgSql();
        var command = BuildSelect(sql, _map.ColumnList, first: true);
        return _session.QueryFirstOrDefaultAsync(
            command, reader => _map.Read(reader, _map.Ordinals), cancellationToken, sql.Parameters);
    }

    public Task<IReadOnlyList<T>> SelectAsync<T>(
        Expression<Func<TEntity, T>> selector, CancellationToken cancellationToken = default)
    {
        var sql = new PgSql();
        var column = sql.Write(selector.Body, selector.Parameters[0], _map);
        var command = BuildSelect(sql, column);
        return _session.QueryAsync(
            command, static reader => default(T) is null && reader.IsDBNull(0) ? default! : reader.GetFieldValue<T>(0),
            cancellationToken, sql.Parameters);
    }

    public Task<int> DeleteAsync(CancellationToken cancellationToken = default)
    {
        RequireMutationFilter();
        var sql = new PgSql();
        var filter = Predicate(sql, "");
        return _session.ExecuteAsync($"DELETE FROM {_map.TableName} WHERE {filter}", cancellationToken, sql.Parameters);
    }

    public Task<int> UpdateAsync(
        Expression<Func<TEntity>> values, CancellationToken cancellationToken = default)
    {
        RequireMutationFilter();
        if (values.Body is not MemberInitExpression { Bindings.Count: > 0 } initializer)
            throw new ArgumentException("Supply an object initializer with the columns to update.", nameof(values));

        var sql = new PgSql();
        var assignments = initializer.Bindings.Select(binding =>
        {
            if (binding is not MemberAssignment assignment)
                throw new NotSupportedException($"Unsupported assignment to {binding.Member.Name}.");

            var column = _map.GetColumn(assignment.Member.Name);
            if (!column.IsUpdatable)
                throw new InvalidOperationException($"Column {column.SqlName} cannot be updated.");

            var parameter = sql.Parameter(PgSql.Evaluate(assignment.Expression), column.DatabaseType);
            return $"{column.SqlName} = {parameter}";
        }).ToArray();
        var filter = Predicate(sql, "");
        var command = $"UPDATE {_map.TableName} SET {string.Join(", ", assignments)} WHERE {filter}";
        return _session.ExecuteAsync(command, cancellationToken, sql.Parameters);
    }

    public Task<IReadOnlyList<(TEntity Left, TRight? Right)>> LeftJoinAsync<TRight, TKey>(
        PgQuery<TRight> right,
        Expression<Func<TEntity, TKey>> leftKey,
        Expression<Func<TRight, TKey>> rightKey,
        CancellationToken cancellationToken = default)
        where TRight : class, new() =>
        JoinAsync(right, leftKey, rightKey, outer: true, cancellationToken);

    public Task<IReadOnlyList<(TEntity Left, TRight? Right)>> InnerJoinAsync<TRight, TKey>(
        PgQuery<TRight> right,
        Expression<Func<TEntity, TKey>> leftKey,
        Expression<Func<TRight, TKey>> rightKey,
        CancellationToken cancellationToken = default)
        where TRight : class, new() =>
        JoinAsync(right, leftKey, rightKey, outer: false, cancellationToken);

    private Task<IReadOnlyList<(TEntity Left, TRight? Right)>> JoinAsync<TRight, TKey>(
        PgQuery<TRight> right,
        Expression<Func<TEntity, TKey>> leftKey,
        Expression<Func<TRight, TKey>> rightKey,
        bool outer,
        CancellationToken cancellationToken)
        where TRight : class, new()
    {
        if (!ReferenceEquals(_session, right._session) || _forUpdate || right._forUpdate)
            throw new InvalidOperationException("Joins require queries from the same session without row locks.");

        var sql = new PgSql();
        var leftColumn = sql.Write(leftKey.Body, leftKey.Parameters[0], _map, "l.");
        var rightColumn = sql.Write(rightKey.Body, rightKey.Parameters[0], right._map, "r.");
        var rightFilter = right.Predicate(sql, "r.");
        var on = $"{leftColumn} = {rightColumn}" + (rightFilter.Length == 0 ? "" : $" AND ({rightFilter})");
        var join = outer ? "LEFT JOIN" : "INNER JOIN";
        var command = $"SELECT {_map.QualifiedColumns("l.")}, {right._map.QualifiedColumns("r.")} " +
            $"FROM {_map.TableName} AS l {join} {right._map.TableName} AS r ON {on}" +
            WhereClause(Predicate(sql, "l.")) + OrderClause(Sort(sql, "l.").Concat(right.Sort(sql, "r.")));

        var rightOrdinals = right._map.Ordinals.Select(index => index + _map.Ordinals.Length).ToArray();
        var rightKeyOrdinal = rightOrdinals[right._map.FirstKeyOrdinal];
        return _session.QueryAsync<(TEntity Left, TRight? Right)>(
            command,
            reader => (_map.Read(reader, _map.Ordinals),
                reader.IsDBNull(rightKeyOrdinal) ? null : right._map.Read(reader, rightOrdinals)),
            cancellationToken, sql.Parameters);
    }

    private string BuildSelect(PgSql sql, string projection, bool first = false)
    {
        if (_forUpdate)
            _session.RequireTransaction();

        return $"SELECT {projection} FROM {_map.TableName}" +
            WhereClause(Predicate(sql, "")) + OrderClause(Sort(sql, "")) +
            (first ? " LIMIT 1" : "") + (_forUpdate ? " FOR UPDATE" : "");
    }

    private string Predicate(PgSql sql, string prefix) =>
        string.Join(" AND ", _filters.Select(filter => sql.Write(filter.Body, filter.Parameters[0], _map, prefix)));

    private IEnumerable<string> Sort(PgSql sql, string prefix) =>
        _order.Select(item => sql.Write(item.Key.Body, item.Key.Parameters[0], _map, prefix) +
            (item.Descending ? " DESC" : " ASC"));

    private PgQuery<TEntity> SetSort(LambdaExpression key, bool descending)
    {
        ArgumentNullException.ThrowIfNull(key);
        _order.Clear();
        return AddSort(key, descending);
    }

    private PgQuery<TEntity> AddSort(LambdaExpression key, bool descending)
    {
        ArgumentNullException.ThrowIfNull(key);
        _order.Add((key, descending));
        return this;
    }

    private static string WhereClause(string filter) => filter.Length == 0 ? "" : " WHERE " + filter;

    private static string OrderClause(IEnumerable<string> columns)
    {
        var order = string.Join(", ", columns);
        return order.Length == 0 ? "" : " ORDER BY " + order;
    }

    private void RequireMutationFilter()
    {
        if (_filters.Count == 0 || _order.Count != 0 || _forUpdate)
            throw new InvalidOperationException("Filtered updates and deletes require a WHERE without ordering or row locks.");
    }
}
