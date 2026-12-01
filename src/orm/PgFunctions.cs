namespace GameHub.Orm;

public static class PgFunctions
{
    public static string Lower(string value) => throw QueryOnly();

    public static string? JsonText(string json, string key) => throw QueryOnly();

    public static DateTime StatementTimestamp() => throw QueryOnly();

    private static InvalidOperationException QueryOnly() =>
        new("This function can only be used in a PostgreSQL query expression.");
}
