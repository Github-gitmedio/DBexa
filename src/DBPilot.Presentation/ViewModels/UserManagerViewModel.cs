using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Application.Explorer;
using DBPilot.Application.Sql;
using DBPilot.Domain.Entities;
using DBPilot.Domain.ValueObjects;
using DBPilot.Presentation.Services;
using DBPilot.Shared.Messaging;

namespace DBPilot.Presentation.ViewModels;

public partial class UserManagerViewModel : ObservableObject, IDocumentTabViewModel, IDatabaseContextDocument
{
    private readonly ICommandBus _commandBus;
    private CancellationTokenSource? _loadCancellation;
    public UserManagerViewModel(ICommandBus commandBus, DatabaseServer server, string database)
    {
        _commandBus = commandBus;
        Server = server;
        Database = database;
        FilteredItems = CollectionViewSource.GetDefaultView(Items);
        FilteredItems.Filter = item => item is RoleInfo role &&
            (string.IsNullOrWhiteSpace(SearchText) || role.Name.Contains(SearchText, StringComparison.OrdinalIgnoreCase));
    }
    public string Title => $"{Database} (Usuarios y roles)";
    public DatabaseServer Server { get; }
    public string Database { get; }
    public DatabaseConnection ContextConnection => Server.Connection;
    public string ContextDatabase => Database;
    public string? ContextObject => null;
    public ObservableCollection<RoleInfo> Items { get; } = [];
    public ICollectionView FilteredItems { get; }
    public ObservableCollection<RoleInfo> AvailableRoles { get; } = [];
    [ObservableProperty] private RoleInfo? _selectedRole;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _statusText = "Listo para administrar usuarios y roles.";
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string _searchText = string.Empty;
    public int UserCount => Items.Count(x => x.CanLogin);
    public int RoleCount => Items.Count(x => !x.CanLogin);

    partial void OnSearchTextChanged(string value) => FilteredItems.Refresh();

    [RelayCommand]
    public async Task RefreshAsync()
    {
        _loadCancellation?.Cancel(); _loadCancellation?.Dispose();
        _loadCancellation = new CancellationTokenSource(); var ct = _loadCancellation.Token;
        IsLoading = true; ErrorMessage = null; StatusText = "Leyendo usuarios y roles de PostgreSQL…";
        try
        {
            var users = _commandBus.SendAsync(new LoadUsersCommand(Server.Connection, Database), ct);
            var roles = _commandBus.SendAsync(new LoadRolesCommand(Server.Connection, Database), ct);
            await Task.WhenAll(users, roles);
            var all = (await users).Concat(await roles).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            Items.Clear(); AvailableRoles.Clear();
            foreach (var item in all) { Items.Add(item); AvailableRoles.Add(item); }
            OnPropertyChanged(nameof(UserCount)); OnPropertyChanged(nameof(RoleCount));
            StatusText = $"Actualizado: {UserCount} usuario(s) · {RoleCount} rol(es).";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { StatusText = "Actualización cancelada."; }
        catch (Exception ex) { ErrorMessage = ex.Message; StatusText = "No se pudieron cargar los usuarios y roles."; }
        finally { IsLoading = false; }
    }

    public RoleEditorViewModel CreateEditor(RoleInfo? role = null) => new(role, AvailableRoles);
    public async Task<bool> ApplyAsync(RoleEditorViewModel editor)
    {
        if (!editor.TryValidate(out var error)) { ErrorMessage = error; return false; }
        try
        {
            StatusText = editor.ExistingRole is null ? "Creando usuario o rol…" : "Actualizando usuario o rol…";
            var results = await _commandBus.SendAsync(new ExecuteScriptCommand(Server.Connection, new QueryText(editor.BuildScript()), Database));
            var failure = results.FirstOrDefault(x => x.ErrorMessage is not null);
            if (failure?.ErrorMessage is not null) { ErrorMessage = failure.ErrorMessage; StatusText = "No se aplicaron los cambios."; return false; }
            await RefreshAsync(); return true;
        }
        catch (Exception ex) { ErrorMessage = ex.Message; StatusText = "No se aplicaron los cambios."; return false; }
    }
    public async Task DeleteSelectedAsync()
    {
        if (SelectedRole is null) return;
        if (AppDialog.Show($"¿Eliminar el rol «{SelectedRole.Name}»? PostgreSQL rechazará la acción si posee objetos o dependencias.", "Eliminar usuario o rol", AppDialogButtons.YesNo, AppDialogKind.Warning) != AppDialogResult.Yes) return;
        try { await _commandBus.SendAsync(new ExecuteScriptCommand(Server.Connection, new QueryText($"DROP ROLE {Quote(SelectedRole.Name)};"), Database)); await RefreshAsync(); }
        catch (Exception ex) { ErrorMessage = ex.Message; StatusText = "No se pudo eliminar el rol."; }
    }
    [RelayCommand] private void CancelLoad() => _loadCancellation?.Cancel();
    internal static string Quote(string value) => $"\"{value.Replace("\"", "\"\"")}\"";
}

public sealed partial class RoleEditorViewModel : ObservableObject
{
    private readonly IReadOnlyList<RoleInfo> _available;
    public RoleEditorViewModel(RoleInfo? existingRole, IEnumerable<RoleInfo> available)
    {
        ExistingRole = existingRole; _available = available.ToArray();
        Name = existingRole?.Name ?? string.Empty; CanLogin = existingRole?.CanLogin ?? true;
        IsSuperuser = existingRole?.IsSuperuser ?? false; CanCreateDatabase = existingRole?.CanCreateDatabase ?? false;
        CanCreateRole = existingRole?.CanCreateRole ?? false; CanReplicate = existingRole?.CanReplicate ?? false;
        CanBypassRowSecurity = existingRole?.CanBypassRowSecurity ?? false; InheritsPrivileges = existingRole?.InheritsPrivileges ?? true;
        ConnectionLimit = existingRole?.ConnectionLimit ?? -1; ValidUntil = existingRole?.ValidUntil;
        Memberships = new ObservableCollection<RoleMembershipItem>(_available.Where(x => x.Name != Name).Select(x => new RoleMembershipItem(x.Name, existingRole?.MemberOf?.Contains(x.Name, StringComparer.OrdinalIgnoreCase) == true)));
    }
    public RoleInfo? ExistingRole { get; }
    public bool IsNew => ExistingRole is null;
    public string Script => BuildScript();
    public ObservableCollection<RoleMembershipItem> Memberships { get; }
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private bool _canLogin;
    [ObservableProperty] private string _password = string.Empty;
    [ObservableProperty] private string _confirmPassword = string.Empty;
    [ObservableProperty] private bool _isSuperuser;
    [ObservableProperty] private bool _canCreateDatabase;
    [ObservableProperty] private bool _canCreateRole;
    [ObservableProperty] private bool _canReplicate;
    [ObservableProperty] private bool _canBypassRowSecurity;
    [ObservableProperty] private bool _inheritsPrivileges = true;
    [ObservableProperty] private int _connectionLimit = -1;
    [ObservableProperty] private DateTime? _validUntil;
    public bool TryValidate(out string error)
    {
        if (string.IsNullOrWhiteSpace(Name)) { error = "El nombre es obligatorio."; return false; }
        if (Password != ConfirmPassword) { error = "La confirmación de contraseña no coincide."; return false; }
        if (ConnectionLimit < -1) { error = "El límite de conexiones debe ser -1 o mayor."; return false; }
        error = string.Empty; return true;
    }
    public string BuildScript()
    {
        var identifier = UserManagerViewModel.Quote(Name);
        var attributes = $"{(CanLogin ? "LOGIN" : "NOLOGIN")} {(IsSuperuser ? "SUPERUSER" : "NOSUPERUSER")} " +
            $"{(CanCreateDatabase ? "CREATEDB" : "NOCREATEDB")} {(CanCreateRole ? "CREATEROLE" : "NOCREATEROLE")} " +
            $"{(CanReplicate ? "REPLICATION" : "NOREPLICATION")} {(CanBypassRowSecurity ? "BYPASSRLS" : "NOBYPASSRLS")} " +
            $"{(InheritsPrivileges ? "INHERIT" : "NOINHERIT")} CONNECTION LIMIT {ConnectionLimit}" +
            (string.IsNullOrWhiteSpace(Password) ? string.Empty : $" PASSWORD '{Password.Replace("'", "''")}'") +
            (ValidUntil is null ? " VALID UNTIL 'infinity'" : $" VALID UNTIL '{ValidUntil.Value:yyyy-MM-dd HH:mm:ss}'");
        var lines = new List<string> { ExistingRole is null ? $"CREATE ROLE {identifier} WITH {attributes};" : $"ALTER ROLE {identifier} WITH {attributes};" };
        var old = ExistingRole?.MemberOf ?? [];
        foreach (var membership in Memberships.Where(x => x.IsSelected && !old.Contains(x.Name, StringComparer.OrdinalIgnoreCase))) lines.Add($"GRANT {UserManagerViewModel.Quote(membership.Name)} TO {identifier};");
        foreach (var membership in Memberships.Where(x => !x.IsSelected && old.Contains(x.Name, StringComparer.OrdinalIgnoreCase))) lines.Add($"REVOKE {UserManagerViewModel.Quote(membership.Name)} FROM {identifier};");
        return string.Join(Environment.NewLine, lines);
    }
}
public partial class RoleMembershipItem(string name, bool isSelected) : ObservableObject { public string Name { get; } = name; [ObservableProperty] private bool _isSelected = isSelected; }
public delegate UserManagerViewModel UserManagerViewModelFactory(DatabaseServer server, string database);
