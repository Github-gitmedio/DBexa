namespace DBPilot.Domain.Entities;

/// <summary>Definición y propiedades comunes de un objeto navegable del catálogo.</summary>
public sealed record DatabaseObjectDefinition(
    string Schema,
    string Name,
    string ObjectKind,
    string Definition,
    string? Owner = null,
    string? Comment = null,
    long? SizeBytes = null,
    string? Properties = null);

/// <summary>Índice PostgreSQL con su DDL original, método y estado operativo.</summary>
public sealed record DatabaseIndexInfo(
    string Schema,
    string Table,
    string Name,
    string AccessMethod,
    bool IsUnique,
    bool IsPrimary,
    bool IsValid,
    string Definition,
    string? Predicate = null,
    string? Tablespace = null,
    long? SizeBytes = null);

/// <summary>Partición hija y expresión de límites tal como la expone PostgreSQL.</summary>
public sealed record TablePartitionInfo(
    string Schema,
    string Name,
    string ParentSchema,
    string ParentName,
    string BoundDefinition,
    bool IsPartitioned,
    long? EstimatedRows = null,
    long? SizeBytes = null);

/// <summary>Política de seguridad por fila asociada a una tabla.</summary>
public sealed record RowSecurityPolicyInfo(
    string Schema,
    string Table,
    string Name,
    bool IsPermissive,
    string Command,
    IReadOnlyList<string> Roles,
    string? UsingExpression,
    string? CheckExpression);

/// <summary>Sesión de servidor visible en pg_stat_activity.</summary>
public sealed record DatabaseSessionInfo(
    int ProcessId,
    string Database,
    string User,
    string? Application,
    string? ClientAddress,
    string State,
    DateTime? ConnectedAt,
    DateTime? TransactionStartedAt,
    DateTime? QueryStartedAt,
    string? WaitEventType,
    string? WaitEvent,
    string Query,
    bool IsBlocking);

/// <summary>Indicadores operativos de una base de datos.</summary>
public sealed record DatabaseStatisticsInfo(
    string Database,
    long SizeBytes,
    int ActiveConnections,
    long TransactionsCommitted,
    long TransactionsRolledBack,
    long BlocksRead,
    long BlocksHit,
    long TemporaryFiles,
    long TemporaryBytes,
    DateTime? StatisticsResetAt);

/// <summary>Bloqueo actual del servidor y sesión que lo mantiene o espera.</summary>
public sealed record DatabaseLockInfo(
    int? ProcessId,
    string LockType,
    string Mode,
    bool Granted,
    string? Relation,
    int? Page,
    short? Tuple,
    string? TransactionId,
    string? VirtualTransactionId,
    DateTime? WaitStartedAt,
    string? User,
    string? Query);

/// <summary>Parámetro de configuración expuesto por pg_settings, incluida su procedencia.</summary>
public sealed record DatabaseSettingInfo(
    string Name,
    string Value,
    string? Unit,
    string Category,
    string Description,
    string Context,
    string ValueType,
    string Source,
    bool PendingRestart,
    string? BootValue,
    string? ResetValue,
    string? Minimum,
    string? Maximum,
    IReadOnlyList<string> EnumValues);

/// <summary>Objeto de catálogo a nivel de servidor con DDL recreable cuando es seguro exponerlo.</summary>
public sealed record ServerCatalogObjectInfo(
    string Kind,
    string Name,
    string? Owner,
    string? Definition,
    string? Properties,
    string? Comment = null);
