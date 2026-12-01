using System.Linq.Expressions;
using GameHub.Orm.Catalog;

namespace GameHub.Orm.Tests;

public sealed class PgSqlTests
{
    [Fact]
    public void WritesAFilterUsingParametersAndSqlNullComparison()
    {
        var name = "player's choice";
        Expression<Func<Tag, bool>> filter = tag => PgFunctions.Lower(tag.Name) == name && tag.Description != null;
        var sql = new PgSql();

        var condition = sql.Write(filter.Body, filter.Parameters[0], EntityMap<Tag>.Instance, "t.");

        Assert.Equal("""((lower(t."name") = $1) AND (t."description" IS NOT NULL))""", condition);
        Assert.Equal(name, Assert.Single(sql.Parameters).Value);
    }
}
