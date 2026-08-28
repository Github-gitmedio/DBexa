using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Domain.Enums;

namespace DBPilot.Presentation.ViewModels;

public enum ConstraintEditDialogResult { Cancelled, Saved }

public partial class ConstraintColumnOption(string name, bool isSelected = false) : ObservableObject
{
    public string Name { get; } = name;
    [ObservableProperty] private bool _isSelected = isSelected;
}

/// <summary>Formulario seguro para crear/editar PK, FK, UNIQUE, CHECK y NOT NULL.</summary>
public partial class ConstraintEditDialogViewModel : ObservableObject
{
    private readonly IReadOnlyList<ConstraintRowViewModel> _siblings;
    private readonly ConstraintRowViewModel? _editing;
    private readonly Func<string, Task<IReadOnlyList<string>>> _loadReferencedColumns;
    private readonly string _tableName;
    private bool _syncing;
    private bool _updatingAutomaticName;
    private bool _automaticNameEnabled;
    private string? _lastAutomaticName;

    public ConstraintEditDialogViewModel(
        ConstraintRowViewModel row,
        IEnumerable<string> localColumns,
        IEnumerable<string> availableTables,
        IReadOnlyList<ConstraintRowViewModel> siblings,
        Func<string, Task<IReadOnlyList<string>>> loadReferencedColumns,
        ConstraintRowViewModel? editing = null,
        string? tableName = null)
    {
        Row = row;
        _siblings = siblings;
        _editing = editing;
        _loadReferencedColumns = loadReferencedColumns;
        _tableName = string.IsNullOrWhiteSpace(tableName) ? "tabla" : tableName;
        _automaticNameEnabled = editing is null &&
            (string.IsNullOrWhiteSpace(Row.Name) || string.Equals(Row.Name, "new_constraint", StringComparison.OrdinalIgnoreCase));
        AvailableTables = new ObservableCollection<string>(availableTables);
        _referencedTableSearchText = Row.ReferencedTable;
        _selectedReferencedTable = Row.ReferencedTable;

        var selectedLocal = Split(Row.ColumnsText);
        foreach (var column in localColumns)
        {
            var option = new ConstraintColumnOption(column, selectedLocal.Contains(column));
            option.PropertyChanged += OnLocalColumnChanged;
            LocalColumns.Add(option);
        }

        Row.PropertyChanged += OnRowPropertyChanged;
        RegenerateConstraintName();
        if (Row.IsForeignKey && !string.IsNullOrWhiteSpace(Row.ReferencedTable))
            _ = ReloadReferencedColumnsAsync();
    }

    public ConstraintRowViewModel Row { get; }
    public ObservableCollection<ConstraintColumnOption> LocalColumns { get; } = [];
    public ObservableCollection<ConstraintColumnOption> ReferencedColumns { get; } = [];
    public ObservableCollection<string> AvailableTables { get; }
    public IReadOnlyList<ConstraintType> ConstraintTypes { get; } =
        [ConstraintType.PrimaryKey, ConstraintType.ForeignKey, ConstraintType.Unique,
         ConstraintType.Check, ConstraintType.NotNull];
    public IReadOnlyList<string> ForeignKeyActions => ConstraintRowViewModel.ForeignKeyActions;
    public IReadOnlyList<string> MatchTypes => ConstraintRowViewModel.MatchTypes;
    public string Title => _editing is null ? "Nueva restricción" : $"Editar restricción: {_editing.Name}";
    public bool IsAutomaticNameEnabled => _automaticNameEnabled;
    public string AutomaticNameStatus => _automaticNameEnabled
        ? "Nombre PostgreSQL generado automáticamente"
        : "Nombre personalizado";

    [ObservableProperty] private string? _validationError;
    [ObservableProperty] private bool _isLoadingReferencedColumns;
    [ObservableProperty] private string? _referencedTableSearchText;
    [ObservableProperty] private string? _selectedReferencedTable;

    public ConstraintEditDialogResult Result { get; private set; } = ConstraintEditDialogResult.Cancelled;
    public event EventHandler? RequestClose;

    partial void OnSelectedReferencedTableChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        ReferencedTableSearchText = value;
        if (!string.Equals(Row.ReferencedTable, value, StringComparison.OrdinalIgnoreCase))
            Row.ReferencedTable = value;
    }

    partial void OnReferencedTableSearchTextChanged(string? value)
    {
        // Typing only filters the local catalog. Commit to the model once the text is an
        // exact table name, or when SelectedItem changes after the user picks a result.
        var exactMatch = AvailableTables.FirstOrDefault(table =>
            string.Equals(table, value?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (exactMatch is null) return;

        if (!string.Equals(SelectedReferencedTable, exactMatch, StringComparison.Ordinal))
            SelectedReferencedTable = exactMatch;
        else if (!string.Equals(Row.ReferencedTable, exactMatch, StringComparison.OrdinalIgnoreCase))
            Row.ReferencedTable = exactMatch;
    }

    private void OnLocalColumnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ConstraintColumnOption.IsSelected) || _syncing) return;
        if (Row.IsNotNull && sender is ConstraintColumnOption { IsSelected: true } selected)
        {
            _syncing = true;
            foreach (var option in LocalColumns.Where(option => !ReferenceEquals(option, selected)))
                option.IsSelected = false;
            _syncing = false;
        }
        Row.ColumnsText = string.Join(", ", LocalColumns.Where(x => x.IsSelected).Select(x => x.Name));
        RegenerateConstraintName();
    }

    private async void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConstraintRowViewModel.ReferencedTable))
        {
            if (!string.Equals(ReferencedTableSearchText, Row.ReferencedTable, StringComparison.Ordinal))
                ReferencedTableSearchText = Row.ReferencedTable;
            if (!string.Equals(SelectedReferencedTable, Row.ReferencedTable, StringComparison.Ordinal))
                SelectedReferencedTable = Row.ReferencedTable;
            await ReloadReferencedColumnsAsync();
        }
        else if (e.PropertyName == nameof(ConstraintRowViewModel.Type))
        {
            if (Row.IsNotNull)
            {
                var selected = LocalColumns.Where(x => x.IsSelected).Skip(1).ToList();
                foreach (var extra in selected) extra.IsSelected = false;
            }
            RegenerateConstraintName();
        }
        else if (e.PropertyName == nameof(ConstraintRowViewModel.Name) && !_updatingAutomaticName &&
                 !string.Equals(Row.Name, _lastAutomaticName, StringComparison.Ordinal))
        {
            _automaticNameEnabled = false;
            OnPropertyChanged(nameof(IsAutomaticNameEnabled));
            OnPropertyChanged(nameof(AutomaticNameStatus));
        }
    }

    [RelayCommand]
    private void UseAutomaticName()
    {
        _automaticNameEnabled = true;
        OnPropertyChanged(nameof(IsAutomaticNameEnabled));
        OnPropertyChanged(nameof(AutomaticNameStatus));
        RegenerateConstraintName(force: true);
    }

    private void RegenerateConstraintName(bool force = false)
    {
        if (!_automaticNameEnabled && !force) return;

        var columns = LocalColumns.Where(option => option.IsSelected)
            .Select(option => NormalizeIdentifierPart(option.Name))
            .Where(value => value.Length > 0)
            .ToList();
        if (columns.Count == 0 && !Row.IsCheck) return;

        var table = NormalizeIdentifierPart(_tableName);
        var columnPart = string.Join("_", columns);
        var (prefix, suffix) = Row.Type switch
        {
            ConstraintType.PrimaryKey => (table, "_pkey"),
            ConstraintType.ForeignKey => ($"{table}_{columnPart}", "_fkey"),
            ConstraintType.Unique => ($"{table}_{columnPart}", "_key"),
            ConstraintType.Check => (columns.Count == 0 ? table : $"{table}_{columnPart}", "_check"),
            ConstraintType.NotNull => ($"{table}_{columnPart}", "_not_null"),
            _ => ($"{table}_{columnPart}", "_constraint")
        };
        var generatedName = FitPostgresIdentifier(prefix.TrimEnd('_'), suffix);

        _updatingAutomaticName = true;
        try
        {
            _lastAutomaticName = generatedName;
            Row.Name = generatedName;
        }
        finally
        {
            _updatingAutomaticName = false;
        }
    }

    private static string NormalizeIdentifierPart(string value)
    {
        var builder = new StringBuilder(value.Length);
        var lastWasUnderscore = false;
        foreach (var character in value.Trim().Trim('"').ToLowerInvariant())
        {
            var accepted = char.IsLetterOrDigit(character) || character == '_';
            var normalized = accepted ? character : '_';
            if (normalized == '_' && lastWasUnderscore) continue;
            builder.Append(normalized);
            lastWasUnderscore = normalized == '_';
        }
        return builder.ToString().Trim('_');
    }

    private static string FitPostgresIdentifier(string prefix, string suffix)
    {
        const int maxIdentifierLength = 63;
        var candidate = prefix + suffix;
        if (candidate.Length <= maxIdentifierLength) return candidate;

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(candidate)))[..8].ToLowerInvariant();
        var prefixLength = Math.Max(1, maxIdentifierLength - suffix.Length - hash.Length - 1);
        return $"{prefix[..Math.Min(prefix.Length, prefixLength)].TrimEnd('_')}_{hash}{suffix}";
    }

    private async Task ReloadReferencedColumnsAsync()
    {
        ReferencedColumns.Clear();
        if (string.IsNullOrWhiteSpace(Row.ReferencedTable)) return;

        IsLoadingReferencedColumns = true;
        try
        {
            var selected = Split(Row.ReferencedColumnsText);
            var columns = await _loadReferencedColumns(Row.ReferencedTable);
            foreach (var column in columns)
            {
                var option = new ConstraintColumnOption(column, selected.Contains(column));
                option.PropertyChanged += OnReferencedColumnChanged;
                ReferencedColumns.Add(option);
            }
        }
        catch (Exception ex)
        {
            ValidationError = $"No se pudieron cargar las columnas relacionadas: {ex.Message}";
        }
        finally
        {
            IsLoadingReferencedColumns = false;
        }
    }

    private void OnReferencedColumnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConstraintColumnOption.IsSelected))
            Row.ReferencedColumnsText = string.Join(", ", ReferencedColumns.Where(x => x.IsSelected).Select(x => x.Name));
    }

    [RelayCommand]
    private void Save()
    {
        if (Row.IsForeignKey && !string.IsNullOrWhiteSpace(ReferencedTableSearchText))
        {
            var exactTable = AvailableTables.FirstOrDefault(table =>
                string.Equals(table, ReferencedTableSearchText.Trim(), StringComparison.OrdinalIgnoreCase));
            if (exactTable is not null)
                Row.ReferencedTable = exactTable;
        }
        Row.Name = Row.Name.Trim();
        Row.ColumnsText = string.Join(", ", LocalColumns.Where(x => x.IsSelected).Select(x => x.Name));
        if (Row.IsForeignKey && ReferencedColumns.Count > 0 && string.IsNullOrWhiteSpace(Row.ReferencedColumnsText))
            Row.ReferencedColumnsText = string.Join(", ", ReferencedColumns.Where(x => x.IsSelected).Select(x => x.Name));

        ValidationError = Validate();
        if (ValidationError is not null) return;

        Result = ConstraintEditDialogResult.Saved;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    private string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Row.Name)) return "El nombre de la restricción es obligatorio.";
        if (_siblings.Any(item => !ReferenceEquals(item, _editing) &&
            string.Equals(item.Name, Row.Name, StringComparison.OrdinalIgnoreCase) && !item.IsMarkedForDeletion))
            return $"Ya existe una restricción llamada «{Row.Name}».";
        if (Row.Type == ConstraintType.PrimaryKey && _siblings.Any(item =>
            !ReferenceEquals(item, _editing) && item.Type == ConstraintType.PrimaryKey && !item.IsMarkedForDeletion))
            return "La tabla ya tiene una PRIMARY KEY.";
        if (Row.IsCheck && string.IsNullOrWhiteSpace(Row.CheckExpression))
            return "La expresión CHECK es obligatoria.";
        if (!Row.IsCheck && LocalColumns.All(x => !x.IsSelected))
            return "Seleccione al menos una columna local.";
        if (Row.IsNotNull && LocalColumns.Count(x => x.IsSelected) != 1)
            return "NOT NULL sólo puede aplicarse a una columna por operación.";
        if (Row.IsForeignKey)
        {
            var typedTable = ReferencedTableSearchText?.Trim();
            var isKnownTable = AvailableTables.Any(table =>
                string.Equals(table, typedTable, StringComparison.OrdinalIgnoreCase));
            var keepsExistingTable = !string.IsNullOrWhiteSpace(typedTable) &&
                string.Equals(typedTable, Row.ReferencedTable, StringComparison.OrdinalIgnoreCase);
            if (!isKnownTable && !keepsExistingTable)
                return "Seleccione una tabla referenciada válida del listado.";
            if (string.IsNullOrWhiteSpace(Row.ReferencedTable)) return "Seleccione la tabla referenciada.";
            var localCount = LocalColumns.Count(x => x.IsSelected);
            var referencedCount = Split(Row.ReferencedColumnsText).Count;
            if (referencedCount == 0) return "Seleccione las columnas referenciadas.";
            if (localCount != referencedCount)
                return "La cantidad y el orden de columnas locales y referenciadas deben coincidir.";
        }
        return Row.ProblemSummary;
    }

    [RelayCommand]
    private void Cancel()
    {
        Result = ConstraintEditDialogResult.Cancelled;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    private static HashSet<string> Split(string? text) =>
        (text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
