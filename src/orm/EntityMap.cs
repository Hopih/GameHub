using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Reflection;
using Npgsql;

namespace GameHub.Orm;

internal sealed class EntityMap<TEntity> where TEntity : class, new()
{
    private static readonly MethodInfo ReadValueMethod = typeof(EntityMap<TEntity>)
        .GetMethod(nameof(ReadValue), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly Lazy<EntityMap<TEntity>> Cached = new(() => new EntityMap<TEntity>());

    private readonly Column[] _columns;
    private readonly Column[] _updateColumns;
    private readonly Column _key;

    internal static EntityMap<TEntity> Instance => Cached.Value;
    internal Type KeyType => _key.Property.PropertyType;
    internal string FindSql { get; }
    internal string InsertSql { get; }
    internal string UpdateSql { get; }
    internal string DeleteSql { get; }
    internal string UpsertSql { get; }

    private EntityMap()
    {
        var entityType = typeof(TEntity);
        var table = entityType.GetCustomAttribute<TableAttribute>()
            ?? throw new InvalidOperationException($"{entityType.Name} requires a [Table] mapping.");
        var tableName = table.Schema is null
            ? QuoteIdentifier(table.Name)
            : $"{QuoteIdentifier(table.Schema)}.{QuoteIdentifier(table.Name)}";

        _columns = entityType.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Select(property => (Property: property, Mapping: property.GetCustomAttribute<ColumnAttribute>()))
            .Where(member => member.Mapping is not null)
            .Select(member => new Column(member.Property, member.Mapping!))
            .ToArray();

        var keys = _columns.Where(column => column.IsKey).ToArray();
        if (keys.Length != 1)
            throw new InvalidOperationException($"{entityType.Name} requires exactly one mapped [Key] property.");

        if (_columns.Select(column => column.Name).Distinct(StringComparer.Ordinal).Count() != _columns.Length)
            throw new InvalidOperationException($"{entityType.Name} has duplicate column names.");

        _key = keys[0];
        var valueColumns = _columns.Where(column => !column.IsKey).ToArray();
        if (valueColumns.Length == 0)
            throw new InvalidOperationException($"{entityType.Name} requires at least one non-key column.");

        _updateColumns = valueColumns.Append(_key).ToArray();
        var columns = string.Join(", ", _columns.Select(column => column.SqlName));
        var placeholders = string.Join(", ", _columns.Select((_, index) => Placeholder(index)));
        var assignments = string.Join(", ", valueColumns.Select((column, index) => $"{column.SqlName} = {Placeholder(index)}"));
        var upsertAssignments = string.Join(", ", valueColumns.Select(column => $"{column.SqlName} = EXCLUDED.{column.SqlName}"));

        FindSql = $"SELECT {columns} FROM {tableName} WHERE {_key.SqlName} = $1";
        InsertSql = $"INSERT INTO {tableName} ({columns}) VALUES ({placeholders})";
        UpdateSql = $"UPDATE {tableName} SET {assignments} WHERE {_key.SqlName} = {Placeholder(valueColumns.Length)}";
        DeleteSql = $"DELETE FROM {tableName} WHERE {_key.SqlName} = $1";
        UpsertSql = $"{InsertSql} ON CONFLICT ({_key.SqlName}) DO UPDATE SET {upsertAssignments}";
    }

    internal NpgsqlParameter[] InsertParameters(TEntity entity) => CreateParameters(_columns, entity);

    internal NpgsqlParameter[] UpdateParameters(TEntity entity) => CreateParameters(_updateColumns, entity);

    internal NpgsqlParameter KeyParameter(object id)
    {
        ArgumentNullException.ThrowIfNull(id);
        return _key.CreateParameter(id);
    }

    internal int[] GetOrdinals(NpgsqlDataReader reader) =>
        _columns.Select(column => reader.GetOrdinal(column.Name)).ToArray();

    internal TEntity Read(NpgsqlDataReader reader, int[] ordinals)
    {
        var entity = new TEntity();
        for (var index = 0; index < _columns.Length; index++)
        {
            var column = _columns[index];
            var ordinal = ordinals[index];
            if (reader.IsDBNull(ordinal))
            {
                if (column.RequiresValue)
                    throw new InvalidOperationException($"Column {column.SqlName} contains NULL for {column.Property.Name}.");

                column.Property.SetValue(entity, null);
                continue;
            }

            column.Property.SetValue(entity, column.Read(reader, ordinal));
        }

        return entity;
    }

    private static NpgsqlParameter[] CreateParameters(Column[] columns, TEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        return columns.Select(column => column.CreateParameter(column.Property.GetValue(entity))).ToArray();
    }

    private static object ReadValue<T>(NpgsqlDataReader reader, int ordinal) =>
        reader.GetFieldValue<T>(ordinal)!;

    private static string Placeholder(int index) => "$" + (index + 1);

    private static string QuoteIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier) || identifier.Contains('\0'))
            throw new InvalidOperationException("A mapping contains an invalid PostgreSQL identifier.");

        return "\"" + identifier.Replace("\"", "\"\"") + "\"";
    }

    private sealed class Column
    {
        internal Column(PropertyInfo property, ColumnAttribute mapping)
        {
            if (property.GetMethod?.IsPublic != true || property.SetMethod?.IsPublic != true || property.GetIndexParameters().Length != 0)
                throw new InvalidOperationException($"{property.Name} requires public read and write accessors.");

            Property = property;
            Name = mapping.Name
                ?? throw new InvalidOperationException($"{property.Name} requires a column name.");
            SqlName = QuoteIdentifier(Name);
            DatabaseType = mapping.TypeName;
            IsKey = property.IsDefined(typeof(KeyAttribute));

            var nullableType = Nullable.GetUnderlyingType(property.PropertyType);
            RequiresValue = property.PropertyType.IsValueType && nullableType is null;
            Read = ReadValueMethod.MakeGenericMethod(nullableType ?? property.PropertyType)
                .CreateDelegate<Func<NpgsqlDataReader, int, object>>();
        }

        internal PropertyInfo Property { get; }
        internal string Name { get; }
        internal string SqlName { get; }
        internal bool IsKey { get; }
        internal bool RequiresValue { get; }
        internal Func<NpgsqlDataReader, int, object> Read { get; }
        private string? DatabaseType { get; }

        internal NpgsqlParameter CreateParameter(object? value)
        {
            if (IsKey && value is null)
                throw new InvalidOperationException($"The primary key {Property.Name} cannot be null.");

            var parameter = new NpgsqlParameter { Value = value ?? DBNull.Value };
            if (DatabaseType is not null)
                parameter.DataTypeName = DatabaseType;
            return parameter;
        }
    }
}
