using CommunityToolkit.Mvvm.ComponentModel;
using DBPilot.Domain.Entities;

namespace DBPilot.Presentation.ViewModels;

/// <summary>
/// Fila de solo lectura para la pestaña "Dependencies" del editor de tabla unificado.
/// Envuelve un <see cref="TableDependency"/> y expone un nombre cualificado para copiar.
/// </summary>
public partial class DependencyRowViewModel : ObservableObject
{
    public DependencyRowViewModel(TableDependency dependency)
    {
        Schema = dependency.Schema;
        Name = dependency.Name;
        Kind = dependency.Kind;
        Direction = dependency.Direction;
        Category = dependency.Category;
        ParentName = dependency.ParentName;
        Definition = dependency.Definition;
        QualifiedName = string.IsNullOrWhiteSpace(dependency.ParentName)
            ? $"{dependency.Schema}.{dependency.Name}"
            : $"{dependency.Schema}.{dependency.ParentName}.{dependency.Name}";
    }

    [ObservableProperty] private string _schema = string.Empty;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _kind = string.Empty;
    [ObservableProperty] private string _direction = string.Empty;
    [ObservableProperty] private string _qualifiedName = string.Empty;
    [ObservableProperty] private string _category = string.Empty;
    [ObservableProperty] private string? _parentName;
    [ObservableProperty] private string? _definition;
}
