using System.Globalization;
using System.Text;
using DBPilot.Domain.Entities;

namespace DBPilot.Presentation.ViewModels;

/// <summary>
/// Comparador inmutable del buscador del Explorador. Se mantiene separado del árbol
/// WPF para poder probar el ranking y ejecutar el filtrado en un hilo de trabajo.
/// </summary>
public static class ObjectExplorerSearchMatcher
{
    public static bool Matches(ExplorerCatalogObjectInfo item, string query) =>
        Rank(item, query) < int.MaxValue;

    public static int Rank(ExplorerCatalogObjectInfo item, string query)
    {
        var normalizedQuery = Normalize(query);
        if (normalizedQuery.Length == 0)
            return 0;

        var terms = normalizedQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var name = Normalize(item.Name);
        var qualifiedName = Normalize($"{item.Schema}.{item.Name}");
        var searchable = Normalize(string.Join(' ',
            item.Schema,
            item.Name,
            item.Kind,
            item.ParentName,
            item.IdentityArguments,
            item.Detail,
            FriendlyKind(item.Kind)));

        if (terms.Any(term => !searchable.Contains(term, StringComparison.Ordinal)))
            return int.MaxValue;

        if (name == normalizedQuery || qualifiedName == normalizedQuery)
            return 0;
        if (name.StartsWith(normalizedQuery, StringComparison.Ordinal))
            return 1;
        if (qualifiedName.StartsWith(normalizedQuery, StringComparison.Ordinal))
            return 2;
        if (name.Contains(normalizedQuery, StringComparison.Ordinal))
            return 3;
        if (qualifiedName.Contains(normalizedQuery, StringComparison.Ordinal))
            return 4;
        return 5;
    }

    private static string FriendlyKind(string kind) => kind switch
    {
        "Table" or "PartitionedTable" or "ForeignTable" => "tabla table",
        "View" => "vista view",
        "MaterializedView" => "vista materializada materialized view",
        "Function" => "funcion function",
        "Procedure" => "procedimiento procedure",
        "Trigger" => "disparador trigger",
        "Sequence" => "secuencia sequence",
        "Domain" => "dominio domain",
        "UserType" => "tipo type enum",
        "Index" => "indice index",
        "Constraint" => "restriccion constraint clave key",
        "Policy" => "politica policy rls",
        "Extension" => "extension",
        "Schema" => "esquema schema",
        "Column" => "columna column campo field",
        "Language" => "lenguaje language",
        "Role" => "rol role",
        "User" => "usuario user",
        "Tablespace" => "tablespace espacio de tablas",
        "ForeignDataWrapper" => "foreign data wrapper fdw",
        "ForeignServer" => "foreign server servidor externo",
        "EventTrigger" => "event trigger disparador de evento",
        "Publication" => "publicacion publication",
        "Subscription" => "suscripcion subscription",
        _ => kind
    };

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var decomposed = value.Trim().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        var previousWasSeparator = false;
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) == UnicodeCategory.NonSpacingMark)
                continue;

            if (character is '.' or '_' or '-' or '/' or '\\' || char.IsWhiteSpace(character))
            {
                if (!previousWasSeparator)
                    builder.Append(' ');
                previousWasSeparator = true;
                continue;
            }

            builder.Append(char.ToLowerInvariant(character));
            previousWasSeparator = false;
        }

        return builder.ToString().Trim();
    }
}
