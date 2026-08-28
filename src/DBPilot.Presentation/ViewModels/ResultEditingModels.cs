using DBPilot.Domain.Entities;

namespace DBPilot.Presentation.ViewModels;

public enum ResultRowChangeKind { Insert, Update, Delete }

public sealed record ResultRowChange(
    ResultRowChangeKind Kind,
    IReadOnlyDictionary<string, object?> CurrentValues,
    IReadOnlyDictionary<string, object?> OriginalValues,
    IReadOnlyList<string> ChangedColumns);

public sealed record ResultEditOutcome(bool Success, string Message, QueryResult? Result = null);

/// <summary>
/// Contrato de edición asociado exclusivamente a un SELECT * simple con PK conocida.
/// Una consulta arbitraria, JOIN, agregado, vista o expresión nunca recibe este contrato.
/// </summary>
public sealed record ResultEditSource(
    string TargetTable,
    IReadOnlyList<string> KeyColumns,
    IReadOnlyList<string> EditableColumns,
    IReadOnlyList<string> InsertableColumns,
    Func<IReadOnlyList<ResultRowChange>, CancellationToken, Task<ResultEditOutcome>> ApplyChangesAsync,
    IReadOnlyDictionary<string, string>? ResultToSourceColumns = null);

public sealed record QuickResultAnalysisItem(string Label, string Value, double NumericValue);
