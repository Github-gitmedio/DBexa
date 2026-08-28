using System.Text.RegularExpressions;
using DBPilot.Domain.Entities;
using DBPilot.Domain.ValueObjects;

namespace DBPilot.Providers.Postgres;

/// <summary>
/// Construye invocaciones reproducibles de las herramientas oficiales y concentra las
/// reglas de compatibilidad. Mantener esta lógica fuera del proceso facilita probarla
/// para PostgreSQL 12-18 sin ejecutar comandos destructivos.
/// </summary>
public static partial class PostgreSqlBackupPlanner
{
    public static IReadOnlyList<string> BuildBackupArguments(
        ConnectionStringInfo connection,
        DatabaseBackupOptions options)
    {
        var arguments = ConnectionArguments(connection);
        arguments.Add($"--format={FormatName(options.Format)}");
        arguments.Add("--encoding=UTF8");
        arguments.Add("--verbose");
        arguments.Add($"--file={Path.GetFullPath(options.FilePath)}");

        if (options.Format != DatabaseBackupFormat.PlainSql)
            arguments.Add($"--compress={Math.Clamp(options.CompressionLevel, 0, 9)}");
        if (options.Format == DatabaseBackupFormat.Directory && options.Jobs > 1)
            arguments.Add($"--jobs={Math.Max(1, options.Jobs)}");
        if (options.Format == DatabaseBackupFormat.PlainSql
            && options.Content != DatabaseBackupContent.DataOnly)
        {
            arguments.Add("--clean");
            arguments.Add("--if-exists");
        }

        if (options.Content == DatabaseBackupContent.SchemaOnly) arguments.Add("--schema-only");
        if (options.Content == DatabaseBackupContent.DataOnly) arguments.Add("--data-only");
        if (!options.IncludeBlobs) arguments.Add("--no-large-objects");
        if (!options.IncludePrivileges) arguments.Add("--no-acl");
        if (!options.IncludeOwner) arguments.Add("--no-owner");
        if (options.CreateDatabase) arguments.Add("--create");
        if (options.UseColumnInserts) arguments.Add("--column-inserts");
        AddPatterns(arguments, "--schema", options.Schemas);
        AddPatterns(arguments, "--table", options.Tables);
        AddPatterns(arguments, "--exclude-schema", options.ExcludedSchemas);
        AddPatterns(arguments, "--exclude-table", options.ExcludedTables);
        arguments.Add(connection.Database ?? string.Empty);
        return arguments;
    }

    public static IReadOnlyList<string> BuildRestoreArguments(
        ConnectionStringInfo connection,
        DatabaseRestoreOptions options,
        string database,
        string backupPath)
    {
        var arguments = ConnectionArguments(connection);
        arguments.Add($"--dbname={database}");
        if (options.Format == DatabaseBackupFormat.PlainSql)
        {
            if (options.SingleTransaction) arguments.Add("--single-transaction");
            if (options.ExitOnError) arguments.Add("--set=ON_ERROR_STOP=on");
            arguments.Add($"--file={backupPath}");
            return arguments;
        }

        if (options.ExitOnError) arguments.Add("--exit-on-error");
        if (options.CleanBeforeRestore)
        {
            arguments.Add("--clean");
            arguments.Add("--if-exists");
        }
        if (!options.IncludePrivileges) arguments.Add("--no-acl");
        if (!options.IncludeOwner) arguments.Add("--no-owner");
        if (options.CreateDatabase) arguments.Add("--create");
        if (!string.IsNullOrWhiteSpace(options.Role)) arguments.Add($"--role={options.Role}");
        if (options.SingleTransaction) arguments.Add("--single-transaction");
        else if (options.Jobs > 1) arguments.Add($"--jobs={Math.Max(1, options.Jobs)}");
        AddPatterns(arguments, "--schema", options.Schemas);
        AddPatterns(arguments, "--table", options.Tables);
        arguments.Add("--verbose");
        arguments.Add(backupPath);
        return arguments;
    }

    public static DatabaseToolCompatibility EvaluateCompatibility(
        int? serverMajor,
        int? toolMajor,
        int? dumpMajor,
        bool isBackup,
        bool allowMismatch = false)
    {
        var issues = new List<DatabaseToolIssue>();
        if (serverMajor is null)
            issues.Add(new(DatabaseToolIssueSeverity.Warning, "No se pudo determinar la versión del servidor."));
        if (toolMajor is null)
            issues.Add(new(DatabaseToolIssueSeverity.Error, "No se pudo determinar la versión de la herramienta PostgreSQL."));

        if (isBackup && serverMajor is not null && toolMajor is not null && toolMajor < serverMajor)
            issues.Add(new(DatabaseToolIssueSeverity.Error,
                $"pg_dump {toolMajor} no puede respaldar un servidor PostgreSQL {serverMajor}. Use pg_dump {serverMajor} o superior."));
        else if (isBackup && serverMajor is not null && toolMajor is not null && toolMajor > serverMajor)
            issues.Add(new(DatabaseToolIssueSeverity.Information,
                $"pg_dump {toolMajor} respaldará el servidor PostgreSQL {serverMajor}; esta dirección de compatibilidad está soportada."));

        if (!isBackup && serverMajor is not null && dumpMajor is not null)
        {
            if (dumpMajor > serverMajor)
            {
                issues.Add(new(allowMismatch ? DatabaseToolIssueSeverity.Warning : DatabaseToolIssueSeverity.Error,
                    $"El respaldo fue generado por PostgreSQL {dumpMajor}, superior al destino {serverMajor}. La restauración descendente no es segura."));
            }
            else if (dumpMajor < serverMajor)
            {
                issues.Add(new(DatabaseToolIssueSeverity.Information,
                    $"Migración ascendente detectada: respaldo PostgreSQL {dumpMajor} → destino {serverMajor}. Se validarán extensiones y objetos al finalizar."));
            }
        }

        if (!isBackup && serverMajor is not null && toolMajor is not null && toolMajor < serverMajor)
            issues.Add(new(DatabaseToolIssueSeverity.Warning,
                $"La herramienta {toolMajor} es anterior al servidor destino {serverMajor}; se recomienda usar herramientas {serverMajor}."));
        if (!isBackup && dumpMajor is not null && toolMajor is not null && toolMajor < dumpMajor)
            issues.Add(new(DatabaseToolIssueSeverity.Error,
                $"La herramienta de restauración {toolMajor} no puede leer de forma confiable un respaldo generado por pg_dump {dumpMajor}."));

        return new DatabaseToolCompatibility(
            issues.All(issue => issue.Severity != DatabaseToolIssueSeverity.Error),
            serverMajor, toolMajor, dumpMajor, issues);
    }

    public static int? ParseMajorVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = VersionRegex().Match(text);
        return match.Success && int.TryParse(match.Groups[1].Value, out var major) ? major : null;
    }

    public static int? ParseDumpMajorVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = DumpVersionRegex().Match(text);
        return match.Success
               && int.TryParse(match.Groups[1].Value.Split('.')[0], out var major)
            ? major
            : null;
    }

    public static IReadOnlyList<DatabaseToolIssue> ParseIssues(string? details)
    {
        if (string.IsNullOrWhiteSpace(details)) return [];
        var issues = new List<DatabaseToolIssue>();
        string? currentObject = null;
        foreach (var raw in details.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            var creating = CreatingObjectRegex().Match(line);
            if (creating.Success) currentObject = creating.Groups[1].Value.Trim();
            var sqlState = SqlStateRegex().Match(line) is { Success: true } state
                ? state.Groups[1].Value
                : null;
            var objectType = currentObject?.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (ErrorRegex().IsMatch(line))
                issues.Add(new(DatabaseToolIssueSeverity.Error, line, objectType, currentObject, sqlState));
            else if (WarningRegex().IsMatch(line))
                issues.Add(new(DatabaseToolIssueSeverity.Warning, line, objectType, currentObject, sqlState));
        }
        return issues;
    }

    public static string FormatName(DatabaseBackupFormat format) => format switch
    {
        DatabaseBackupFormat.PlainSql => "plain",
        DatabaseBackupFormat.Tar => "tar",
        DatabaseBackupFormat.Directory => "directory",
        _ => "custom"
    };

    private static List<string> ConnectionArguments(ConnectionStringInfo connection) =>
    [
        $"--host={connection.Host}",
        $"--port={(connection.Port == 0 ? 5432 : connection.Port)}",
        $"--username={connection.Username}",
        "--no-password"
    ];

    private static void AddPatterns(List<string> arguments, string option, IReadOnlyList<string>? patterns)
    {
        if (patterns is null) return;
        foreach (var pattern in patterns.Where(value => !string.IsNullOrWhiteSpace(value)))
            arguments.Add($"{option}={pattern.Trim()}");
    }

    [GeneratedRegex(@"(?:PostgreSQL|pg_dump|pg_restore|psql)[^0-9]*(\d+)(?:\.\d+)?", RegexOptions.IgnoreCase)]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"(?:Dumped from database version|Dumped by pg_dump version)\s+([^\s]+)", RegexOptions.IgnoreCase)]
    private static partial Regex DumpVersionRegex();

    [GeneratedRegex(@"(?:pg_restore:\s+)?creating\s+(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex CreatingObjectRegex();

    [GeneratedRegex(@"\b(?:ERROR|FATAL|PANIC)\b|pg_restore:\s+error|psql:.*:\s+error", RegexOptions.IgnoreCase)]
    private static partial Regex ErrorRegex();

    [GeneratedRegex(@"\bWARNING\b|pg_restore:\s+warning", RegexOptions.IgnoreCase)]
    private static partial Regex WarningRegex();

    [GeneratedRegex(@"(?:SQLSTATE|estado SQL|error code)\s*[:=]?\s*([0-9A-Z]{5})", RegexOptions.IgnoreCase)]
    private static partial Regex SqlStateRegex();
}
