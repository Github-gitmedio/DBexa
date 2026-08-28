using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Application.Explorer;
using DBPilot.Domain.Entities;
using DBPilot.Shared.Messaging;

namespace DBPilot.Presentation.ViewModels;

public enum DropTableDialogResult { None, Confirmed }

/// <summary>
/// ViewModel del diálogo moderno de eliminación de tabla. Antes de confirmar, consulta
/// las dependencias de la tabla (objetos que la referencian y a los que referencia) para
/// que el usuario decida informado. El llamador ejecuta el DROP real tras Result = Confirmed.
/// </summary>
public partial class DropTableDialogViewModel : ObservableObject
{
    private readonly ICommandBus _commandBus;
    private readonly DatabaseConnection _connection;
    private readonly string _database;

    // Debe coincidir con las cadenas que emite PostgreSqlProvider.GetTableDependenciesAsync.
    private const string IncomingDirection = "Dependen de esta tabla";

    public DropTableDialogViewModel(ICommandBus commandBus, DatabaseConnection connection, string database, string schema, string table)
    {
        _commandBus = commandBus;
        _connection = connection;
        _database = database;
        Schema = schema;
        Table = table;
        QualifiedName = $"{schema}.{table}";

        Dependencies.CollectionChanged += OnDependenciesChanged;
        _ = LoadDependenciesAsync();
    }

    public string Schema { get; }
    public string Table { get; }
    public string QualifiedName { get; }

    /// <summary>Todas las dependencias (entrantes y salientes) tal como las devuelve el provider.</summary>
    public ObservableCollection<DependencyRowViewModel> Dependencies { get; } = [];

    /// <summary>Objetos que DEPENDEN de esta tabla (FK entrantes, vistas, funciones, ...) — son los que pueden bloquear o verse afectados por el DROP.</summary>
    public int DependentCount => Dependencies.Count(d => d.Direction == IncomingDirection);
    public bool HasBlocking => DependentCount > 0;
    public bool HasDependencies => Dependencies.Count > 0;

    [ObservableProperty] private bool _isLoading = true;
    [ObservableProperty] private string? _loadError;

    // Booleanos de visibilidad (evitan converters Invert/String en el XAML).
    public bool ShowLoading => IsLoading;
    public bool ShowError => !IsLoading && !string.IsNullOrEmpty(LoadError);
    public bool ShowContent => !IsLoading && string.IsNullOrEmpty(LoadError);
    public bool ShowSafe => ShowContent && !HasDependencies;
    public bool ShowList => ShowContent && HasDependencies;

    partial void OnIsLoadingChanged(bool value) => RefreshVisibility();
    partial void OnLoadErrorChanged(string? value) => RefreshVisibility();

    private void RefreshVisibility()
    {
        OnPropertyChanged(nameof(ShowLoading));
        OnPropertyChanged(nameof(ShowError));
        OnPropertyChanged(nameof(ShowContent));
        OnPropertyChanged(nameof(ShowSafe));
        OnPropertyChanged(nameof(ShowList));
    }

    public DropTableDialogResult Result { get; private set; } = DropTableDialogResult.None;

    public event EventHandler? RequestClose;

    private async Task LoadDependenciesAsync()
    {
        IsLoading = true;
        try
        {
            var deps = await _commandBus.SendAsync(new LoadTableDependenciesCommand(_connection, _database, Schema, Table));
            Dependencies.Clear();
            foreach (var dep in deps)
                Dependencies.Add(new DependencyRowViewModel(dep));
        }
        catch (Exception ex)
        {
            LoadError = $"No se pudieron comprobar las dependencias: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void OnDependenciesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(DependentCount));
        OnPropertyChanged(nameof(HasBlocking));
        OnPropertyChanged(nameof(HasDependencies));
        RefreshVisibility();
    }

    [RelayCommand]
    private void Confirm()
    {
        Result = DropTableDialogResult.Confirmed;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(this, EventArgs.Empty);
}
