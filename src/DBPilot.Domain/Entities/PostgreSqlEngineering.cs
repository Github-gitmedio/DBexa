namespace DBPilot.Domain.Entities;

public enum EngineeringDiagnosticSeverity { Information, Warning, Error }

public sealed record ServerSqlDiagnostic(
    string Code,
    EngineeringDiagnosticSeverity Severity,
    string Message,
    int? Position = null,
    string? Detail = null,
    string? Hint = null,
    int StatementIndex = 0);

public sealed record ServerSqlValidationResult(
    bool IsValid,
    int ServerVersion,
    IReadOnlyList<ServerSqlDiagnostic> Diagnostics,
    string ValidationMode);

public sealed record DatabaseSourceReference(
    string Kind,
    string Schema,
    string Name,
    string Identity,
    string Definition,
    int MatchCount);

public sealed record PlPgSqlRoutineDiagnostic(
    int Line,
    string Level,
    string Message,
    string? SqlState,
    string? Detail,
    string? Hint);

public sealed record PlPgSqlRoutineAnalysis(
    bool PlPgSqlCheckAvailable,
    bool DebuggerAvailable,
    string CapabilityMessage,
    IReadOnlyList<PlPgSqlRoutineDiagnostic> Diagnostics,
    IReadOnlyList<string> Variables);

/// <summary>Estado observable de una sesión real de pldbgapi.</summary>
public enum PlPgSqlDebugState
{
    Unavailable,
    Starting,
    Paused,
    Running,
    Completed,
    Failed,
    Cancelled
}

public enum PlPgSqlDebugCommand
{
    Continue,
    StepInto,
    StepOver,
    StepOut
}

/// <summary>
/// Capacidades comprobadas en el servidor. La presencia del nombre de la extensión no basta:
/// también se verifica que el API C esté publicado en el esquema de instalación.
/// </summary>
public sealed record PlPgSqlDebuggerCapabilities(
    bool ExtensionInstalled,
    bool ApiAvailable,
    bool SharedLibraryPreloaded,
    string? ExtensionName,
    string? ExtensionSchema,
    string? ExtensionVersion,
    int ProxyApiVersion,
    string Message)
{
    public bool CanStep => ExtensionInstalled && ApiAvailable;
}

public sealed record PlPgSqlDebugLocation(
    uint FunctionOid,
    int Line,
    string TargetName,
    string Source);

public sealed record PlPgSqlDebugStackFrame(
    int Level,
    string TargetName,
    uint FunctionOid,
    int Line,
    string Arguments);

public sealed record PlPgSqlDebugVariable(
    string Name,
    string VariableClass,
    int DeclarationLine,
    bool IsUnique,
    bool IsConstant,
    bool IsNotNull,
    uint DataTypeOid,
    string DataType,
    string? Value);

public sealed record PlPgSqlDebugBreakpoint(
    uint FunctionOid,
    int Line,
    string TargetName);

/// <summary>Fotografía inmutable que puede consumir la UI sin compartir conexiones Npgsql.</summary>
public sealed record PlPgSqlDebugSnapshot(
    Guid? SessionId,
    PlPgSqlDebugState State,
    PlPgSqlDebuggerCapabilities Capabilities,
    PlPgSqlDebugLocation? Location,
    IReadOnlyList<PlPgSqlDebugStackFrame> Stack,
    IReadOnlyList<PlPgSqlDebugVariable> Variables,
    IReadOnlyList<PlPgSqlDebugBreakpoint> Breakpoints,
    IReadOnlyList<string> Messages,
    string? ErrorMessage = null,
    QueryResult? InvocationResult = null)
{
    public bool CanControl => SessionId.HasValue && State is PlPgSqlDebugState.Paused;
}

public sealed record PlanOperatorStatistic(
    string Path,
    string NodeType,
    string Relation,
    double EstimatedRows,
    double ActualRows,
    double ActualTime,
    double ExclusiveTime,
    long SharedHitBlocks,
    long SharedReadBlocks,
    long TempReadBlocks,
    long TempWrittenBlocks,
    double EstimationFactor,
    IReadOnlyList<string> Problems);

public sealed record AdvancedIndexRecommendation(
    string Table,
    IReadOnlyList<string> KeyColumns,
    IReadOnlyList<string> IncludeColumns,
    string? Predicate,
    string Definition,
    double OriginalCost,
    double HypotheticalCost,
    double ImprovementPercentage,
    string Evidence,
    bool IsHypotheticallyValidated);

public sealed record SchemaColumnSnapshot(
    string Name,
    string DataType,
    bool IsNullable,
    string? DefaultValue,
    string? GeneratedExpression,
    int OrdinalPosition);

public sealed record SchemaObjectSnapshot(
    string Kind,
    string Schema,
    string Name,
    string Definition,
    IReadOnlyList<SchemaColumnSnapshot> Columns,
    IReadOnlyList<string> Constraints,
    IReadOnlyList<string> Indexes);

public sealed record DatabaseSchemaSnapshot(
    string Database,
    DateTime CapturedAtUtc,
    IReadOnlyList<SchemaObjectSnapshot> Objects);

public enum SchemaDifferenceKind { Added, Removed, Changed }

public sealed record SchemaDifference(
    SchemaDifferenceKind Kind,
    string ObjectKind,
    string Schema,
    string Name,
    string Summary,
    string SynchronizationSql);

public sealed record DataRowDifference(
    string Kind,
    string Key,
    IReadOnlyDictionary<string, object?>? Source,
    IReadOnlyDictionary<string, object?>? Target,
    IReadOnlyList<string> ChangedColumns);

public sealed record DataComparisonResult(
    long SourceRows,
    long TargetRows,
    bool IsTruncated,
    IReadOnlyList<DataRowDifference> Differences,
    string SynchronizationSql);
