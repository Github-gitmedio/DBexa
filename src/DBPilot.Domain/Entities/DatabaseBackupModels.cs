namespace DBPilot.Domain.Entities;

public enum DatabaseBackupFormat
{
    Custom,
    PlainSql,
    Tar,
    Directory
}

public enum DatabaseBackupContent
{
    Complete,
    SchemaOnly,
    DataOnly
}

public enum DatabaseToolStage
{
    Validating,
    Preparing,
    BackingUp,
    Restoring,
    SwappingDatabase,
    Verifying,
    Completed
}

public enum DatabaseToolIssueSeverity
{
    Information,
    Warning,
    Error
}

public sealed record DatabaseToolProgress(
    DatabaseToolStage Stage,
    string Message,
    string? CurrentObject = null,
    double? Percentage = null,
    string? LogLine = null);

public sealed record DatabaseToolIssue(
    DatabaseToolIssueSeverity Severity,
    string Message,
    string? ObjectType = null,
    string? ObjectName = null,
    string? SqlState = null);

public sealed record DatabaseToolCompatibility(
    bool IsCompatible,
    int? ServerMajorVersion,
    int? ToolMajorVersion,
    int? DumpMajorVersion,
    IReadOnlyList<DatabaseToolIssue> Issues);

public sealed record DatabaseBackupOptions(
    string FilePath,
    DatabaseBackupFormat Format = DatabaseBackupFormat.Custom,
    bool IncludeBlobs = true,
    bool IncludePrivileges = true,
    bool IncludeOwner = true,
    DatabaseBackupContent Content = DatabaseBackupContent.Complete,
    int CompressionLevel = 6,
    int Jobs = 1,
    bool CreateDatabase = false,
    bool UseColumnInserts = false,
    IReadOnlyList<string>? Schemas = null,
    IReadOnlyList<string>? Tables = null,
    IReadOnlyList<string>? ExcludedSchemas = null,
    IReadOnlyList<string>? ExcludedTables = null,
    string? ToolDirectory = null,
    IProgress<DatabaseToolProgress>? Progress = null);

public sealed record DatabaseRestoreOptions(
    string FilePath,
    DatabaseBackupFormat Format = DatabaseBackupFormat.Custom,
    bool CleanBeforeRestore = true,
    bool ExitOnError = true,
    int Jobs = 1,
    bool IncludePrivileges = true,
    bool IncludeOwner = true,
    bool CreateDatabase = false,
    bool SingleTransaction = true,
    bool VerifyAfterRestore = true,
    bool AllowVersionMismatch = false,
    string? Role = null,
    IReadOnlyList<string>? Schemas = null,
    IReadOnlyList<string>? Tables = null,
    string? ToolDirectory = null,
    IProgress<DatabaseToolProgress>? Progress = null);

public sealed record DatabaseToolResult(
    bool Success,
    string Tool,
    string Message,
    string? Details = null,
    DatabaseToolCompatibility? Compatibility = null,
    IReadOnlyList<DatabaseToolIssue>? Issues = null,
    TimeSpan? Duration = null,
    long? OutputSizeBytes = null,
    bool VerificationSucceeded = false);
