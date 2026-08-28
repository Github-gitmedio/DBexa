using CommunityToolkit.Mvvm.ComponentModel;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using System.Text;

namespace DBPilot.Presentation.ViewModels;

/// <summary>Editable row backing one grid line in the table editor's Constraints tab.</summary>
public partial class ConstraintRowViewModel : ObservableObject
{
    public ConstraintRowViewModel(DatabaseConstraint constraint, bool isNew = false)
    {
        IsNew = isNew;
        Original = isNew ? null : Clone(constraint);

        _name = constraint.Name;
        _type = constraint.Type;
        _columnsText = string.Join(", ", constraint.Columns);
        _referencedTable = constraint.ReferencedTable;
        _referencedColumnsText = constraint.ReferencedColumns is null ? null : string.Join(", ", constraint.ReferencedColumns);
        _checkExpression = constraint.CheckExpression;
        _updateAction = constraint.UpdateAction;
        _deleteAction = constraint.DeleteAction;
        _definition = constraint.Definition;
        _isValidated = constraint.IsValidated;
        _isDeferrable = constraint.IsDeferrable;
        _isInitiallyDeferred = constraint.IsInitiallyDeferred;
        _matchType = constraint.MatchType ?? "SIMPLE";
        _isInherited = constraint.IsInherited;
    }

    public static ConstraintRowViewModel CreateNew() =>
        new(new DatabaseConstraint { Name = "new_constraint", Type = ConstraintType.Unique }, isNew: true);

    public bool IsNew { get; }
    public DatabaseConstraint? Original { get; }

    public IEnumerable<ConstraintType> ConstraintTypes { get; } = Enum.GetValues<ConstraintType>();

    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private ConstraintType _type;
    [ObservableProperty] private string _columnsText = string.Empty;
    [ObservableProperty] private string? _referencedTable;
    [ObservableProperty] private string? _referencedColumnsText;
    [ObservableProperty] private string? _checkExpression;
    [ObservableProperty] private string? _updateAction;
    [ObservableProperty] private string? _deleteAction;
    [ObservableProperty] private bool _isValidated = true;
    [ObservableProperty] private bool _isDeferrable;
    [ObservableProperty] private bool _isInitiallyDeferred;
    [ObservableProperty] private string _matchType = "SIMPLE";
    [ObservableProperty] private bool _isInherited;

    /// <summary>Raw engine-native definition (e.g. "EXCLUDE USING gist (...)"). Overrides the structured fields when set.</summary>
    [ObservableProperty] private string? _definition;

    [ObservableProperty] private bool _isMarkedForDeletion;

    public static IReadOnlyList<string> ForeignKeyActions { get; } =
        ["NO ACTION", "RESTRICT", "CASCADE", "SET NULL", "SET DEFAULT"];
    public static IReadOnlyList<string> MatchTypes { get; } = ["SIMPLE", "FULL"];

    public bool IsForeignKey => Type == ConstraintType.ForeignKey;
    public bool IsCheck => Type == ConstraintType.Check;
    public bool IsNotNull => Type == ConstraintType.NotNull;
    public bool SupportsValidation => Type is ConstraintType.ForeignKey or ConstraintType.Check;
    public string DisplayType => Type switch
    {
        ConstraintType.PrimaryKey => "PRIMARY KEY",
        ConstraintType.ForeignKey => "FOREIGN KEY",
        ConstraintType.Unique => "UNIQUE",
        ConstraintType.Check => "CHECK",
        ConstraintType.NotNull => "NOT NULL",
        ConstraintType.Exclusion => "EXCLUDE",
        _ => Type.ToString().ToUpperInvariant()
    };
    public string ColumnsSummary => string.IsNullOrWhiteSpace(ColumnsText) ? "—" : ColumnsText;
    public string RelationSummary => IsForeignKey
        ? $"{ReferencedTable ?? "—"} ({ReferencedColumnsText ?? "—"})"
        : "—";
    public string ActionSummary => IsForeignKey
        ? $"UPDATE {UpdateAction ?? "NO ACTION"} · DELETE {DeleteAction ?? "NO ACTION"}"
        : "—";
    public string ValidationStatus => IsMarkedForDeletion ? "Pendiente de eliminar"
        : IsNew ? "Pendiente de crear"
        : IsValidated ? "Validada" : "No validada";
    public bool HasProblem => !string.IsNullOrWhiteSpace(ProblemSummary);
    public string? ProblemSummary
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Name)) return "El nombre es obligatorio.";
            var columns = SplitList(ColumnsText);
            if (Type is not ConstraintType.Check && columns.Count == 0)
                return "Debe seleccionar al menos una columna.";
            if (IsForeignKey)
            {
                var referenced = SplitList(ReferencedColumnsText ?? string.Empty);
                if (string.IsNullOrWhiteSpace(ReferencedTable)) return "Falta la tabla referenciada.";
                if (referenced.Count == 0) return "Faltan las columnas referenciadas.";
                if (columns.Count != referenced.Count) return "La cantidad de columnas locales y referenciadas no coincide.";
            }
            if (IsCheck && string.IsNullOrWhiteSpace(CheckExpression)) return "La expresión CHECK es obligatoria.";
            if (!IsValidated) return "PostgreSQL marca esta restricción como NOT VALID.";
            if (IsInherited) return "La restricción es heredada; debe administrarse desde la tabla que la define.";
            return null;
        }
    }

    partial void OnTypeChanged(ConstraintType value) => StructuredDefinitionChanged();
    partial void OnColumnsTextChanged(string value) => StructuredDefinitionChanged();
    partial void OnReferencedTableChanged(string? value) => StructuredDefinitionChanged();
    partial void OnReferencedColumnsTextChanged(string? value) => StructuredDefinitionChanged();
    partial void OnCheckExpressionChanged(string? value) => StructuredDefinitionChanged();
    partial void OnUpdateActionChanged(string? value) => StructuredDefinitionChanged();
    partial void OnDeleteActionChanged(string? value) => StructuredDefinitionChanged();
    partial void OnIsDeferrableChanged(bool value) => StructuredDefinitionChanged();
    partial void OnIsInitiallyDeferredChanged(bool value) => StructuredDefinitionChanged();
    partial void OnMatchTypeChanged(string value) => StructuredDefinitionChanged();
    partial void OnIsValidatedChanged(bool value) => NotifyComputedProperties();
    partial void OnIsMarkedForDeletionChanged(bool value) => NotifyComputedProperties();

    private void StructuredDefinitionChanged()
    {
        // Una definición cargada desde pg_get_constraintdef es sólo la fotografía original.
        // En cuanto cambia un campo estructurado debe regenerarse, de lo contrario el DDL
        // conservaría silenciosamente la definición antigua.
        if (Definition is not null)
            Definition = null;
        NotifyComputedProperties();
    }

    private void NotifyComputedProperties()
    {
        OnPropertyChanged(nameof(IsForeignKey));
        OnPropertyChanged(nameof(IsCheck));
        OnPropertyChanged(nameof(IsNotNull));
        OnPropertyChanged(nameof(SupportsValidation));
        OnPropertyChanged(nameof(DisplayType));
        OnPropertyChanged(nameof(ColumnsSummary));
        OnPropertyChanged(nameof(RelationSummary));
        OnPropertyChanged(nameof(ActionSummary));
        OnPropertyChanged(nameof(ValidationStatus));
        OnPropertyChanged(nameof(HasProblem));
        OnPropertyChanged(nameof(ProblemSummary));
    }

    public DatabaseConstraint ToDomain()
    {
        var columns = SplitList(ColumnsText);
        var referencedColumns = ReferencedColumnsText is null ? null : SplitList(ReferencedColumnsText);

        return new DatabaseConstraint
        {
            Name = Name,
            Type = Type,
            Columns = columns,
            ReferencedTable = ReferencedTable,
            ReferencedColumns = referencedColumns,
            CheckExpression = Type == ConstraintType.Check ? CheckExpression : null,
            UpdateAction = UpdateAction,
            DeleteAction = DeleteAction,
            IsValidated = IsValidated,
            IsDeferrable = IsDeferrable,
            IsInitiallyDeferred = IsInitiallyDeferred,
            MatchType = MatchType,
            IsInherited = IsInherited,
            Definition = string.IsNullOrWhiteSpace(Definition)
                ? BuildDefinition(columns, referencedColumns)
                : Definition
        };
    }

    public bool IsDirty
    {
        get
        {
            if (IsNew || Original is null) return false;
            var current = ToDomain();
            return Original.Name != current.Name || Original.Type != current.Type ||
                   !Original.Columns.SequenceEqual(current.Columns) ||
                   Original.ReferencedTable != current.ReferencedTable ||
                   !(Original.ReferencedColumns ?? []).SequenceEqual(current.ReferencedColumns ?? []) ||
                   Original.CheckExpression != current.CheckExpression ||
                   Original.UpdateAction != current.UpdateAction ||
                   Original.DeleteAction != current.DeleteAction ||
                   Original.IsDeferrable != current.IsDeferrable ||
                   Original.IsInitiallyDeferred != current.IsInitiallyDeferred ||
                   !string.Equals(Original.MatchType ?? "SIMPLE", current.MatchType ?? "SIMPLE", StringComparison.OrdinalIgnoreCase);
        }
    }

    private string BuildDefinition(List<string> columns, List<string>? referencedColumns)
    {
        var quotedColumns = string.Join(", ", columns.Select(Quote));

        return Type switch
        {
            ConstraintType.PrimaryKey => $"PRIMARY KEY ({quotedColumns})",
            ConstraintType.Unique => $"UNIQUE ({quotedColumns})",
            ConstraintType.Check => $"CHECK ({CheckExpression})",
            ConstraintType.NotNull => "NOT NULL",
            ConstraintType.ForeignKey => BuildForeignKeyDefinition(quotedColumns, referencedColumns),
            _ => string.Empty
        };
    }

    private string BuildForeignKeyDefinition(string quotedColumns, List<string>? referencedColumns)
    {
        var refCols = referencedColumns is null ? string.Empty : string.Join(", ", referencedColumns.Select(Quote));
        var match = string.IsNullOrWhiteSpace(MatchType) || MatchType.Equals("SIMPLE", StringComparison.OrdinalIgnoreCase)
            ? string.Empty
            : $" MATCH {MatchType}";
        var clause = $"FOREIGN KEY ({quotedColumns}) REFERENCES {QuoteIdentifierPath(ReferencedTable ?? string.Empty)} ({refCols}){match}";

        if (!string.IsNullOrWhiteSpace(UpdateAction)) clause += $" ON UPDATE {UpdateAction}";
        if (!string.IsNullOrWhiteSpace(DeleteAction)) clause += $" ON DELETE {DeleteAction}";
        if (IsDeferrable)
            clause += IsInitiallyDeferred ? " DEFERRABLE INITIALLY DEFERRED" : " DEFERRABLE INITIALLY IMMEDIATE";
        if (!IsValidated) clause += " NOT VALID";

        return clause;
    }

    private static string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"")}\"";

    /// <summary>
    /// Quotes a possibly schema-qualified PostgreSQL name while respecting already quoted
    /// components, including escaped quotes and dots inside a quoted identifier.
    /// </summary>
    private static string QuoteIdentifierPath(string identifierPath)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var quoted = false;

        for (var i = 0; i < identifierPath.Length; i++)
        {
            var character = identifierPath[i];
            if (character == '"')
            {
                if (quoted && i + 1 < identifierPath.Length && identifierPath[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (character == '.' && !quoted)
            {
                parts.Add(current.ToString().Trim());
                current.Clear();
            }
            else
            {
                current.Append(character);
            }
        }

        parts.Add(current.ToString().Trim());
        return string.Join(".", parts.Select(Quote));
    }

    private static List<string> SplitList(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static DatabaseConstraint Clone(DatabaseConstraint c) => new()
    {
        Name = c.Name,
        Type = c.Type,
        Columns = [..c.Columns],
        ReferencedTable = c.ReferencedTable,
        ReferencedColumns = c.ReferencedColumns is null ? null : [..c.ReferencedColumns],
        CheckExpression = c.CheckExpression,
        UpdateAction = c.UpdateAction,
        DeleteAction = c.DeleteAction,
        Definition = c.Definition,
        IsValidated = c.IsValidated,
        IsDeferrable = c.IsDeferrable,
        IsInitiallyDeferred = c.IsInitiallyDeferred,
        MatchType = c.MatchType,
        IsInherited = c.IsInherited
    };

    public ConstraintRowViewModel CloneForEditing() =>
        new(ToDomain(), isNew: IsNew);

    public void CopyEditableValuesFrom(ConstraintRowViewModel source)
    {
        Name = source.Name;
        Type = source.Type;
        ColumnsText = source.ColumnsText;
        ReferencedTable = source.ReferencedTable;
        ReferencedColumnsText = source.ReferencedColumnsText;
        CheckExpression = source.CheckExpression;
        UpdateAction = source.UpdateAction;
        DeleteAction = source.DeleteAction;
        IsDeferrable = source.IsDeferrable;
        IsInitiallyDeferred = source.IsInitiallyDeferred;
        MatchType = source.MatchType;
        Definition = source.Definition;
    }
}
