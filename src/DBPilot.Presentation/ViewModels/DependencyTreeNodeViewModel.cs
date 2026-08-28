using System.Collections.ObjectModel;

namespace DBPilot.Presentation.ViewModels;

/// <summary>Nodo jerárquico del navegador de dependencias: esquema, categoría, objeto o subobjeto.</summary>
public sealed class DependencyTreeNodeViewModel
{
    public string Name { get; init; } = string.Empty;
    public string Kind { get; init; } = "Objeto";
    public string QualifiedName { get; init; } = string.Empty;
    public string? Definition { get; init; }
    public string Direction { get; init; } = string.Empty;
    public bool IsExpanded { get; set; } = true;
    public DependencyRowViewModel? Source { get; init; }
    public ObservableCollection<DependencyTreeNodeViewModel> Children { get; } = [];
    public bool IsGroup => Source is null;
    public string CountLabel => Children.Count == 0 ? string.Empty : $"({Children.Count})";

    public string PreviewText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Definition))
                return Definition!;
            if (Source is not null)
                return $"-- Objeto: {QualifiedName}\n-- Tipo: {Kind}\n-- Relación: {Direction}";
            return $"-- {Name}\n-- {Children.Count} elemento(s) agrupados en este nodo.";
        }
    }
}

/// <summary>Construye esquema → categoría → objeto padre → subobjeto de forma determinista.</summary>
public static class DependencyTreeBuilder
{
    public static IReadOnlyList<DependencyTreeNodeViewModel> Build(
        IEnumerable<DependencyRowViewModel> dependencies,
        string direction)
    {
        return dependencies
            .Where(item => string.Equals(item.Direction, direction, StringComparison.OrdinalIgnoreCase))
            .GroupBy(item => item.Schema, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase)
            .Select(schemaGroup => BuildSchema(schemaGroup.Key, schemaGroup))
            .ToList();
    }

    private static DependencyTreeNodeViewModel BuildSchema(
        string schema,
        IEnumerable<DependencyRowViewModel> dependencies)
    {
        var root = new DependencyTreeNodeViewModel
        {
            Name = schema,
            Kind = "Esquema",
            QualifiedName = schema
        };

        foreach (var categoryGroup in dependencies
                     .GroupBy(item => CategoryOf(item), StringComparer.OrdinalIgnoreCase)
                     .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
        {
            var category = new DependencyTreeNodeViewModel
            {
                Name = categoryGroup.Key,
                Kind = categoryGroup.Key,
                QualifiedName = schema
            };

            foreach (var dependency in categoryGroup
                         .Where(item => string.IsNullOrWhiteSpace(item.ParentName))
                         .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
                category.Children.Add(Leaf(dependency));

            foreach (var parentGroup in categoryGroup
                         .Where(item => !string.IsNullOrWhiteSpace(item.ParentName))
                         .GroupBy(item => item.ParentName!, StringComparer.OrdinalIgnoreCase)
                         .OrderBy(group => group.Key, StringComparer.OrdinalIgnoreCase))
            {
                var first = parentGroup.First();
                var parent = new DependencyTreeNodeViewModel
                {
                    Name = parentGroup.Key,
                    Kind = ParentKind(categoryGroup.Key),
                    QualifiedName = $"{schema}.{parentGroup.Key}",
                    Direction = first.Direction,
                    Definition = first.Definition
                };
                foreach (var dependency in parentGroup.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
                    parent.Children.Add(Leaf(dependency));
                category.Children.Add(parent);
            }

            root.Children.Add(category);
        }

        return root;
    }

    private static DependencyTreeNodeViewModel Leaf(DependencyRowViewModel source) => new()
    {
        Name = source.Name,
        Kind = source.Kind,
        QualifiedName = source.QualifiedName,
        Direction = source.Direction,
        Definition = source.Definition,
        Source = source
    };

    private static string CategoryOf(DependencyRowViewModel item) =>
        string.IsNullOrWhiteSpace(item.Category) ? FallbackCategory(item.Kind) : item.Category;

    private static string FallbackCategory(string kind)
    {
        var value = kind.ToLowerInvariant();
        if (value.Contains("vista")) return "Vistas";
        if (value.Contains("secuencia")) return "Secuencias";
        if (value.Contains("trigger")) return "Triggers";
        if (value.Contains("func")) return "Funciones";
        if (value.Contains("ndice")) return "Índices";
        if (value.Contains("tipo")) return "Tipos";
        return "Tablas";
    }

    private static string ParentKind(string category) => category.ToLowerInvariant() switch
    {
        var value when value.Contains("tabla") => "Tabla",
        var value when value.Contains("trigger") => "Tabla",
        var value when value.Contains("vista") => "Vista",
        _ => "Objeto"
    };
}
