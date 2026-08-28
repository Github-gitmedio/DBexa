namespace DBPilot.Application.Scripting;

/// <summary>Server-level statements for the Object Explorer's Base de Datos node menu.</summary>
public static class PostgresDatabaseStatementBuilder
{
    public static string CreateDatabase(string name) =>
        $"CREATE DATABASE {Quote(name)};";

    public static string DropDatabase(string name) =>
        $"DROP DATABASE {Quote(name)};";

    public static string RenameDatabase(string oldName, string newName) =>
        $"ALTER DATABASE {Quote(oldName)} RENAME TO {Quote(newName)};";

    public static string DuplicateDatabase(string sourceName, string newName) =>
        $"CREATE DATABASE {Quote(newName)} WITH TEMPLATE {Quote(sourceName)};";

    private static string Quote(string identifier) => PostgresColumnFormatter.Quote(identifier);
}
