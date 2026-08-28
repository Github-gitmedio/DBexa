using CommunityToolkit.Mvvm.ComponentModel;

namespace DBPilot.Presentation.ViewModels;

/// <summary>
/// Fila de la pestaña "Permissions": agrega, por grantee (rol), los privilegios que tiene
/// sobre la tabla y genera el DDL <c>GRANT</c> equivalente. Solo lectura en esta fase.
/// </summary>
public partial class PrivilegeRowViewModel : ObservableObject
{
    public PrivilegeRowViewModel(string grantee, IReadOnlyList<string> privileges, bool isGrantable, string schema, string table)
    {
        Grantee = grantee;
        Privileges = privileges;
        PrivilegesText = string.Join(", ", privileges);
        IsGrantable = isGrantable;

        // PUBLIC es una palabra clave, no un identificador: no se entrecomilla.
        var target = grantee == "PUBLIC" ? "PUBLIC" : QuoteIdent(grantee);
        GrantDdl = $"GRANT {PrivilegesText} ON TABLE {QuoteIdent(schema)}.{QuoteIdent(table)} TO {target}"
                   + (isGrantable ? " WITH GRANT OPTION;" : ";");
    }

    public string Grantee { get; }
    public IReadOnlyList<string> Privileges { get; }
    [ObservableProperty] private string _privilegesText = string.Empty;
    [ObservableProperty] private bool _isGrantable;
    [ObservableProperty] private string _grantDdl = string.Empty;

    private static string QuoteIdent(string name) => $"\"{name.Replace("\"", "\"\"")}\"";
}
