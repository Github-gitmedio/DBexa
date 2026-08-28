namespace DBPilot.Application.Scripting;

/// <summary>Schema-level statements for the Object Explorer's Esquema node menu.</summary>
public static class PostgresSchemaStatementBuilder
{
    public static string CreateSchema(string name) =>
        $"CREATE SCHEMA {Quote(name)};";

    public static string DropSchema(string name) =>
        $"DROP SCHEMA {Quote(name)};";

    public static string RenameSchema(string oldName, string newName) =>
        $"ALTER SCHEMA {Quote(oldName)} RENAME TO {Quote(newName)};";

    public static string TransferOwner(string schema, string newOwner) =>
        $"ALTER SCHEMA {Quote(schema)} OWNER TO {Quote(newOwner)};";

    private static string Quote(string identifier) => PostgresColumnFormatter.Quote(identifier);
}
