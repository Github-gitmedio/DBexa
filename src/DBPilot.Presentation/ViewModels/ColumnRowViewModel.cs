using CommunityToolkit.Mvvm.ComponentModel;
using DBPilot.Domain.Entities;

namespace DBPilot.Presentation.ViewModels;

/// <summary>Editable row backing one grid line in the table editor's Columns tab.</summary>
public partial class ColumnRowViewModel : ObservableObject
{
    private readonly int _ordinalPosition;
    private readonly Func<string, DataTypeDefinition?> _lookupDataType;
    private readonly Func<string, bool> _lookupIsUnique;

    public ColumnRowViewModel(DatabaseColumn column, Func<string, DataTypeDefinition?> lookupDataType,
        Func<string, bool> lookupIsUnique,
        IReadOnlyList<ForeignKeyColumnReference>? foreignKeys = null,
        bool isNew = false)
    {
        _lookupDataType = lookupDataType;
        _lookupIsUnique = lookupIsUnique;
        IsNew = isNew;
        Original = isNew ? null : Clone(column);
        _ordinalPosition = column.OrdinalPosition;

        _name = column.Name;
        _dataType = column.DataType;
        _maxLength = column.MaxLength;
        _numericPrecision = column.NumericPrecision;
        _numericScale = column.NumericScale;
        _isNullable = column.IsNullable;
        _defaultValue = column.DefaultValue;
        _isIdentity = column.IsIdentity;
        _isPrimaryKey = column.IsPrimaryKey;
        _comment = column.Comment;
        ForeignKeys = foreignKeys ?? [];

        // A PK column is implicitly unique - the badge is reserved for UNIQUE constraints/indexes
        // that aren't already covered by the key icon, so the two never double up on one column.
        _isUnique = !_isPrimaryKey && lookupIsUnique(column.Name);

        UpdateDataTypeApplicability();
    }

    public static ColumnRowViewModel CreateNew(Func<string, DataTypeDefinition?> lookupDataType, Func<string, bool> lookupIsUnique) =>
        new(new DatabaseColumn { Name = "new_column", DataType = "text", IsNullable = true }, lookupDataType, lookupIsUnique, isNew: true);

    public bool IsNew { get; }
    public DatabaseColumn? Original { get; }
    public IReadOnlyList<ForeignKeyColumnReference> ForeignKeys { get; }
    public bool IsForeignKey => ForeignKeys.Count > 0;
    public string ForeignKeyTooltip => IsForeignKey
        ? "Clave foránea" + Environment.NewLine + string.Join(Environment.NewLine, ForeignKeys.Select(item => item.DisplayText))
        : string.Empty;

    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _dataType = string.Empty;
    [ObservableProperty] private int? _maxLength;
    [ObservableProperty] private int? _numericPrecision;
    [ObservableProperty] private int? _numericScale;
    [ObservableProperty] private bool _isNullable;
    [ObservableProperty] private string? _defaultValue;
    [ObservableProperty] private bool _isIdentity;
    [ObservableProperty] private bool _isPrimaryKey;

    /// <summary>Part of a UNIQUE constraint/index, resolved once from the loaded table's indexes. Display-only, like <see cref="IsPrimaryKey"/>.</summary>
    [ObservableProperty] private bool _isUnique;
    [ObservableProperty] private string? _comment;

    /// <summary>Whether the selected data type's catalog entry allows a length, e.g. varchar(n). Unknown/custom types default to allowed.</summary>
    [ObservableProperty] private bool _isLengthApplicable = true;

    /// <summary>Whether the selected data type's catalog entry allows precision, e.g. numeric(p, s).</summary>
    [ObservableProperty] private bool _isPrecisionApplicable = true;

    /// <summary>Whether the selected data type's catalog entry allows scale, e.g. numeric(p, s).</summary>
    [ObservableProperty] private bool _isScaleApplicable = true;

    [ObservableProperty] private bool _isNullableApplicable = true;
    [ObservableProperty] private bool _isIdentityApplicable;
    [ObservableProperty] private bool _isDefaultApplicable = true;

    /// <summary>Tooltip/description of the currently selected data type, resolved from the catalog.</summary>
    [ObservableProperty] private string? _dataTypeDescription;

    private static readonly HashSet<string> SerialTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "serial", "bigserial", "smallserial", "serial2", "serial4", "serial8"
    };

    private static readonly HashSet<string> IdentityEligibleTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "smallint", "integer", "bigint", "int", "int2", "int4", "int8"
    };

    partial void OnDataTypeChanged(string value) => UpdateDataTypeApplicability();

    private void UpdateDataTypeApplicability()
    {
        var definition = _lookupDataType(DataType);

        IsLengthApplicable = definition?.SupportsLength ?? true;
        IsPrecisionApplicable = definition?.SupportsPrecision ?? true;
        IsScaleApplicable = definition?.SupportsScale ?? true;
        DataTypeDescription = definition?.Description;

        if (!IsLengthApplicable) MaxLength = null;
        if (!IsPrecisionApplicable) NumericPrecision = null;
        if (!IsScaleApplicable) NumericScale = null;

        var isSerial = MatchesType(definition, SerialTypes);
        var isIdentityEligible = MatchesType(definition, IdentityEligibleTypes);

        IsNullableApplicable = !isSerial;
        IsIdentityApplicable = isIdentityEligible;
        IsDefaultApplicable = !isSerial;

        if (!IsNullableApplicable) IsNullable = false;
        if (!IsIdentityApplicable) IsIdentity = false;
        if (!IsDefaultApplicable) DefaultValue = null;
    }

    private static bool MatchesType(DataTypeDefinition? definition, HashSet<string> names) =>
        definition is not null && (names.Contains(definition.Name) || definition.Aliases.Any(names.Contains));

    /// <summary>A scratch copy for the edit dialog to mutate freely - Cancel just discards it, Save copies its fields back via <see cref="CopyEditableFieldsFrom"/>.</summary>
    public ColumnRowViewModel CloneForEditing() =>
        new(ToDomain(), _lookupDataType, _lookupIsUnique, ForeignKeys, isNew: IsNew);

    /// <summary>Applies the edit dialog's scratch values onto this (real, grid-bound) row, through the real property setters so <see cref="IsDirty"/> keeps comparing against <see cref="Original"/> correctly.</summary>
    public void CopyEditableFieldsFrom(ColumnRowViewModel other)
    {
        Name = other.Name;
        DataType = other.DataType;
        MaxLength = other.MaxLength;
        NumericPrecision = other.NumericPrecision;
        NumericScale = other.NumericScale;
        IsNullable = other.IsNullable;
        DefaultValue = other.DefaultValue;
        IsIdentity = other.IsIdentity;
        Comment = other.Comment;
    }

    public DatabaseColumn ToDomain() => new()
    {
        Name = Name,
        DataType = DataType,
        MaxLength = MaxLength,
        NumericPrecision = NumericPrecision,
        NumericScale = NumericScale,
        IsNullable = IsNullable,
        DefaultValue = DefaultValue,
        IsIdentity = IsIdentity,
        IsPrimaryKey = IsPrimaryKey,
        Comment = Comment,
        OrdinalPosition = _ordinalPosition
    };

    public bool IsDirty => !IsNew && Original is not null && !Equals(Original, ToDomain());

    private static bool Equals(DatabaseColumn a, DatabaseColumn b) =>
        a.Name == b.Name && a.DataType == b.DataType && a.MaxLength == b.MaxLength &&
        a.NumericPrecision == b.NumericPrecision && a.NumericScale == b.NumericScale &&
        a.IsNullable == b.IsNullable && a.DefaultValue == b.DefaultValue &&
        a.IsIdentity == b.IsIdentity && a.Comment == b.Comment;

    private static DatabaseColumn Clone(DatabaseColumn c) => new()
    {
        Name = c.Name,
        DataType = c.DataType,
        MaxLength = c.MaxLength,
        NumericPrecision = c.NumericPrecision,
        NumericScale = c.NumericScale,
        IsNullable = c.IsNullable,
        DefaultValue = c.DefaultValue,
        IsIdentity = c.IsIdentity,
        IsPrimaryKey = c.IsPrimaryKey,
        Comment = c.Comment,
        OrdinalPosition = c.OrdinalPosition
    };
}
