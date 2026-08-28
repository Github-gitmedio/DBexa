using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Application.Sql;
using DBPilot.Domain.ValueObjects;
using DBPilot.Presentation.Services;

namespace DBPilot.Presentation.ViewModels;

public enum SqlParameterDialogResult { Cancelled, Execute }

public sealed record SqlParameterTypeOption(SqlQueryParameterType Type, string Label);

public partial class SqlParameterValueViewModel : ObservableObject
{
    public SqlParameterValueViewModel(SqlParameterDefinition definition)
    {
        Definition = definition;
        _value = definition.DefaultValue ?? string.Empty;
        _selectedType = TypeOptions[0];
    }

    public SqlParameterDefinition Definition { get; }
    public string Name => Definition.DisplayName;
    public string Kind => Definition.Kind switch
    {
        SqlParameterMarkerKind.Named => "Nombrado",
        SqlParameterMarkerKind.Anonymous => "Posicional",
        _ => "Variable de script"
    };

    public static IReadOnlyList<SqlParameterTypeOption> TypeOptions { get; } =
    [
        new(SqlQueryParameterType.Auto, "Automático"),
        new(SqlQueryParameterType.Text, "Texto"),
        new(SqlQueryParameterType.Integer, "Integer"),
        new(SqlQueryParameterType.Bigint, "Bigint"),
        new(SqlQueryParameterType.Decimal, "Numeric"),
        new(SqlQueryParameterType.Boolean, "Boolean"),
        new(SqlQueryParameterType.Date, "Date"),
        new(SqlQueryParameterType.Timestamp, "Timestamp"),
        new(SqlQueryParameterType.TimestampWithTimeZone, "Timestamp TZ"),
        new(SqlQueryParameterType.Uuid, "UUID"),
        new(SqlQueryParameterType.Json, "JSON/JSONB"),
        new(SqlQueryParameterType.Null, "NULL")
    ];

    [ObservableProperty] private string _value;
    [ObservableProperty] private SqlParameterTypeOption _selectedType;

    public void Apply(SavedSqlParameterValue saved)
    {
        Value = saved.Value ?? string.Empty;
        SelectedType = TypeOptions.First(option => option.Type == saved.Type);
    }
}

public partial class SqlParameterDialogViewModel : ObservableObject
{
    private readonly SqlParameterAnalysis _analysis;

    public SqlParameterDialogViewModel(
        SqlParameterAnalysis analysis,
        IReadOnlyList<SavedSqlParameterSet> savedSets)
    {
        _analysis = analysis;
        foreach (var definition in analysis.Definitions.Where(item => item.RequiresPrompt))
            Parameters.Add(new SqlParameterValueViewModel(definition));
        foreach (var set in savedSets) SavedSets.Add(set);
        _saveSetName = savedSets.FirstOrDefault()?.Name ?? string.Empty;
        if (savedSets.FirstOrDefault() is { } first) SelectedSet = first;
    }

    public ObservableCollection<SqlParameterValueViewModel> Parameters { get; } = [];
    public ObservableCollection<SavedSqlParameterSet> SavedSets { get; } = [];
    public IReadOnlyList<SqlParameterTypeOption> TypeOptions => SqlParameterValueViewModel.TypeOptions;

    [ObservableProperty] private SavedSqlParameterSet? _selectedSet;
    [ObservableProperty] private string _saveSetName;
    [ObservableProperty] private string? _validationError;

    public SqlParameterDialogResult Result { get; private set; }
    public bool ShouldSaveSet => !string.IsNullOrWhiteSpace(SaveSetName);
    public event EventHandler? RequestClose;

    partial void OnSelectedSetChanged(SavedSqlParameterSet? value)
    {
        if (value is null) return;
        SaveSetName = value.Name;
        foreach (var row in Parameters)
            if (value.Values.TryGetValue(row.Definition.Key, out var saved)) row.Apply(saved);
    }

    public IReadOnlyDictionary<string, SqlParameterInput> BuildInputs() => Parameters.ToDictionary(
        row => row.Definition.Key,
        row => new SqlParameterInput(row.Value, row.SelectedType.Type),
        StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, SavedSqlParameterValue> BuildSavedValues() => Parameters.ToDictionary(
        row => row.Definition.Key,
        row => new SavedSqlParameterValue(row.Value, row.SelectedType.Type),
        StringComparer.OrdinalIgnoreCase);

    [RelayCommand]
    private void Execute()
    {
        try { _analysis.Prepare(BuildInputs()); }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            ValidationError = $"Revise los valores y tipos: {ex.Message}";
            return;
        }
        Result = SqlParameterDialogResult.Execute;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(this, EventArgs.Empty);
}
