using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Data.Common;
using System.Reflection;
using System.Runtime.CompilerServices;
using Npgsql;

namespace GameHub.Orm;

internal sealed class EntityMap<TEntity> where TEntity : class, new()
{
    private static readonly MethodInfo ReadValueMethod = typeof(EntityMap<TEntity>)
        .GetMethod(nameof(ReadValue), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly Lazy<EntityMap<TEntity>> Cached = new(() => new EntityMap<TEntity>());

    private readonly Column[] _columns;
    private readonly Column[] _insertColumns;
    private readonly Column[] _updateColumns;
    private readonly Column[] _keys;

    internal static EntityMap<TEntity> Instance => Cached.Value;
    internal string TableName { get; }
    internal string ColumnList { get; }
    internal int[] Ordinals { get; }
    internal int FirstKeyOrdinal { get; }
    internal string FindSql { get; }
    internal string InsertSql { get; }
    internal string InsertReturningSql { get; }
    internal string? UpdateSql { get; }
    internal string DeleteSql { get; }
    internal string? UpsertSql { get; }

    private EntityMap()
    {
        var entityType = typeof(TEntity);
        var table = entityType.GetCustomAttribute<TableAttribute>()
            ?? throw new InvalidOperationException($"{entityType.Name} requires a [Table] mapping.");
        TableName = table.Schema is null
            ? QuoteIdentifier(table.Name)
            : $"{QuoteIdentifier(table.Schema)}.{QuoteIdentifier(table.Name)}";

        _columns = entityType.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Select(property => (Property: property, Mapping: property.GetCustomAttribute<ColumnAttribute>()))
            .Where(member => member.Mapping is not null)
            .Select(member => new Column(member.Property, member.Mapping!))
            .ToArray();

        _keys = _columns.Where(column => column.IsKey).OrderBy(column => column.Order).ToArray();
        if (_keys.Length == 0)
            throw new InvalidOperationException($"{entityType.Name} requires a mapped [Key] property.");
        if (_keys.Length > 1 && !_keys.Select(column => column.Order).SequenceEqual(Enumerable.Range(0, _keys.Length)))
            throw new InvalidOperationException($"{entityType.Name} must number its key columns from zero using [Column(Order = ...)].");

        if (_columns.Select(column => column.Name).Distinct(StringComparer.Ordinal).Count() != _columns.Length)
            throw new InvalidOperationException($"{entityType.Name} has duplicate column names.");

        Ordinals = Enumerable.Range(0, _columns.Length).ToArray();
        FirstKeyOrdinal = Array.IndexOf(_columns, _keys[0]);

        _insertColumns = _columns.Where(column => column.Generation == DatabaseGeneratedOption.None).ToArray();
        var updateValues = _columns.Where(column => column.IsUpdatable).ToArray();
        _updateColumns = updateValues.Concat(_keys).ToArray();

        ColumnList = QualifiedColumns("");
        var insertColumns = string.Join(", ", _insertColumns.Select(column => column.SqlName));
        var placeholders = string.Join(", ", _insertColumns.Select((_, index) => Placeholder(index)));
        var assignments = string.Join(", ", updateValues.Select((column, index) => $"{column.SqlName} = {Placeholder(index)}"));

        FindSql = $"SELECT {ColumnList} FROM {TableName} WHERE {KeyFilter()}";
        InsertSql = _insertColumns.Length == 0
            ? $"INSERT INTO {TableName} DEFAULT VALUES"
            : $"INSERT INTO {TableName} ({insertColumns}) VALUES ({placeholders})";
        InsertReturningSql = $"{InsertSql} RETURNING {ColumnList}";
        UpdateSql = updateValues.Length == 0
            ? null
            : $"UPDATE {TableName} SET {assignments} WHERE {KeyFilter(updateValues.Length)}";
        DeleteSql = $"DELETE FROM {TableName} WHERE {KeyFilter()}";

        if (_keys.All(column => column.Generation == DatabaseGeneratedOption.None))
        {
            var upsertAssignments = string.Join(", ", _insertColumns
                .Where(column => !column.IsKey)
                .Select(column => $"{column.SqlName} = EXCLUDED.{column.SqlName}"));
            var conflictAction = upsertAssignments.Length == 0 ? "DO NOTHING" : $"DO UPDATE SET {upsertAssignments}";
            var conflictKey = string.Join(", ", _keys.Select(column => column.SqlName));
            UpsertSql = $"{InsertSql} ON CONFLICT ({conflictKey}) {conflictAction}";
        }
    }

    internal NpgsqlParameter[] InsertParameters(TEntity entity) => CreateParameters(_insertColumns, entity);

    internal NpgsqlParameter[] UpdateParameters(TEntity entity) => CreateParameters(_updateColumns, entity);

    internal void ValidateKey(Type type)
    {
        if (_keys.Length == 1 && type == _keys[0].Property.PropertyType)
            return;

        if (_keys.Length > 1 && type.IsValueType && typeof(ITuple).IsAssignableFrom(type) &&
            type.GetGenericArguments().SequenceEqual(_keys.Select(column => column.Property.PropertyType)))
            return;

        throw new InvalidOperationException($"Key type {type.Name} does not match the mapping for {typeof(TEntity).Name}.");
    }

    internal NpgsqlParameter[] KeyParameters(object id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (_keys.Length == 1)
            return [_keys[0].CreateParameter(id)];

        var key = (ITuple)id;
        return _keys.Select((column, index) => column.CreateParameter(key[index])).ToArray();
    }

    internal Column GetColumn(string propertyName) =>
        _columns.FirstOrDefault(column => column.Property.Name == propertyName)
        ?? throw new InvalidOperationException($"{typeof(TEntity).Name}.{propertyName} is not mapped.");

    internal string QualifiedColumns(string prefix) =>
        string.Join(", ", _columns.Select(column => prefix + column.SqlName));

    private string KeyFilter(int parameterOffset = 0) =>
        string.Join(" AND ", _keys.Select((column, index) => $"{column.SqlName} = {Placeholder(parameterOffset + index)}"));

    internal TEntity Read(DbDataReader reader, int[] ordinals)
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

    private static object ReadValue<T>(DbDataReader reader, int ordinal) =>
        reader.GetFieldValue<T>(ordinal)!;

    private static string Placeholder(int index) => "$" + (index + 1);

    private static string QuoteIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier) || identifier.Contains('\0'))
            throw new InvalidOperationException("A mapping contains an invalid PostgreSQL identifier.");

        return "\"" + identifier.Replace("\"", "\"\"") + "\"";
    }

    internal sealed class Column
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
            Order = mapping.Order;
            Generation = property.GetCustomAttribute<DatabaseGeneratedAttribute>()?.DatabaseGeneratedOption
                ?? DatabaseGeneratedOption.None;
            IsKey = property.IsDefined(typeof(KeyAttribute));

            var nullableType = Nullable.GetUnderlyingType(property.PropertyType);
            RequiresValue = property.PropertyType.IsValueType && nullableType is null;
            Read = ReadValueMethod.MakeGenericMethod(nullableType ?? property.PropertyType)
                .CreateDelegate<Func<DbDataReader, int, object>>();
        }

        internal PropertyInfo Property { get; }
        internal string Name { get; }
        internal string SqlName { get; }
        internal bool IsKey { get; }
        internal bool IsUpdatable => !IsKey && Generation != DatabaseGeneratedOption.Computed;
        internal int Order { get; }
        internal DatabaseGeneratedOption Generation { get; }
        internal bool RequiresValue { get; }
        internal Func<DbDataReader, int, object> Read { get; }
        internal string? DatabaseType { get; }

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
