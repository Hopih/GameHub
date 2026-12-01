using System.Linq.Expressions;
using Npgsql;

namespace GameHub.Orm;

internal sealed class PgSql
{
    private readonly List<NpgsqlParameter> _parameters = [];

    internal NpgsqlParameter[] Parameters => _parameters.ToArray();

    internal string Parameter(object? value, string? databaseType = null)
    {
        if (value is null && databaseType is null)
            return "NULL";

        var parameter = new NpgsqlParameter { Value = value ?? DBNull.Value };
        if (databaseType is not null)
            parameter.DataTypeName = databaseType;
        _parameters.Add(parameter);
        return "$" + _parameters.Count;
    }

    internal string Write<TEntity>(
        Expression expression, ParameterExpression? row, EntityMap<TEntity> map, string prefix = "")
        where TEntity : class, new()
    {
        if (expression is MemberExpression member && member.Expression == row && row is not null)
            return prefix + map.GetColumn(member.Member.Name).SqlName;

        if (expression is UnaryExpression unary)
        {
            if (unary.NodeType == ExpressionType.Not)
                return $"(NOT {Write(unary.Operand, row, map, prefix)})";
            if (unary.NodeType == ExpressionType.Convert &&
                (unary.Type == typeof(object) || Nullable.GetUnderlyingType(unary.Type) == unary.Operand.Type))
                return Write(unary.Operand, row, map, prefix);
        }

        if (expression is BinaryExpression binary)
        {
            var op = binary.NodeType switch
            {
                ExpressionType.Equal => "=",
                ExpressionType.NotEqual => "<>",
                ExpressionType.LessThan => "<",
                ExpressionType.LessThanOrEqual => "<=",
                ExpressionType.GreaterThan => ">",
                ExpressionType.GreaterThanOrEqual => ">=",
                ExpressionType.AndAlso => "AND",
                ExpressionType.OrElse => "OR",
                _ => null
            };
            if (op is not null)
            {
                var left = Write(binary.Left, row, map, prefix);
                var right = Write(binary.Right, row, map, prefix);
                if (left == "NULL" || right == "NULL")
                {
                    if (op is "=" or "<>")
                        return $"({(left == "NULL" ? right : left)} IS {(op == "<>" ? "NOT " : "")}NULL)";
                }

                return $"({left} {op} {right})";
            }
        }

        if (expression is MethodCallExpression call && call.Method.DeclaringType == typeof(PgFunctions))
        {
            return call.Method.Name switch
            {
                nameof(PgFunctions.Lower) => $"lower({Write(call.Arguments[0], row, map, prefix)})",
                nameof(PgFunctions.JsonText) =>
                    $"({Write(call.Arguments[0], row, map, prefix)} ->> {Write(call.Arguments[1], row, map, prefix)})",
                nameof(PgFunctions.StatementTimestamp) => "statement_timestamp()",
                _ => throw new NotSupportedException($"Unsupported PostgreSQL function {call.Method.Name}.")
            };
        }

        return Parameter(Evaluate(expression));
    }

    internal static object? Evaluate(Expression expression)
    {
        if (expression is ConstantExpression constant)
            return constant.Value;

        Func<object?> read;
        try
        {
            read = Expression.Lambda<Func<object?>>(Expression.Convert(expression, typeof(object))).Compile();
        }
        catch (InvalidOperationException exception)
        {
            throw new NotSupportedException($"Unsupported query expression {expression}.", exception);
        }

        return read();
    }
}
