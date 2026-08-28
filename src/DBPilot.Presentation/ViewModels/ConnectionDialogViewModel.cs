using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Application.Connections;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Shared.Messaging;

namespace DBPilot.Presentation.ViewModels;

public partial class ConnectionDialogViewModel : ObservableObject
{
    private readonly ICommandBus _commandBus;
    private readonly Guid? _editingConnectionId;
    private readonly bool _isEditing;
    private readonly bool _hasExistingPassword;
    private readonly byte[]? _existingEncryptedPassword;
    private readonly DateTime? _existingCreatedDate;
    private readonly DateTime? _existingLastConnectedDate;
    private readonly Dictionary<string, string> _existingAdditionalParameters = [];

    public ConnectionDialogViewModel(ICommandBus commandBus)
    {
        _commandBus = commandBus;
    }

    /// <summary>
    /// Edit mode (asNewCopy: false) pre-fills every field from <paramref name="existing"/> and
    /// Save updates that same connection. Duplicate mode (asNewCopy: true) pre-fills the same
    /// fields but Save creates a brand-new connection instead - either way the password is left
    /// blank: DBPilot never decrypts a saved password back into a ViewModel, so the user must
    /// retype it only if they want to change/set it (ConnectionService.ApplyPassword already
    /// leaves EncryptedPassword untouched when PlainPassword is empty).
    /// </summary>
    public ConnectionDialogViewModel(ICommandBus commandBus, DatabaseConnection existing, bool asNewCopy)
    {
        _commandBus = commandBus;
        _isEditing = !asNewCopy;
        _editingConnectionId = asNewCopy ? null : existing.Id;
        _hasExistingPassword = existing.SavePassword && existing.EncryptedPassword is not null;
        _existingEncryptedPassword = existing.EncryptedPassword;
        _existingCreatedDate = asNewCopy ? null : existing.CreatedDate;
        _existingLastConnectedDate = asNewCopy ? null : existing.LastConnectedDate;
        _existingAdditionalParameters = new Dictionary<string, string>(existing.AdditionalParameters);

        _name = asNewCopy ? $"{existing.Name} (copia)" : existing.Name;
        _providerType = existing.ProviderType;
        _host = existing.Host;
        _port = existing.Port;
        _database = existing.Database ?? string.Empty;
        _username = existing.Username ?? string.Empty;
        _savePassword = existing.SavePassword;
    }

    public string Title => _isEditing ? "Editar conexión" : "Nueva conexión";

    /// <summary>Drives the "leave blank to keep the current password" hint in the view.</summary>
    public bool ShowKeepPasswordHint => _hasExistingPassword;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private DatabaseProviderType _providerType = DatabaseProviderType.PostgreSql;

    [ObservableProperty]
    private string _host = "localhost";

    [ObservableProperty]
    private int _port = 5432;

    [ObservableProperty]
    private string _database = string.Empty;

    [ObservableProperty]
    private string _username = string.Empty;

    [ObservableProperty]
    private string _password = string.Empty;

    [ObservableProperty]
    private bool _savePassword = true;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    public IReadOnlyList<DatabaseProviderType> ProviderTypes { get; } = Enum.GetValues<DatabaseProviderType>();

    public DatabaseConnection? SavedConnection { get; private set; }

    public event EventHandler? RequestClose;

    /// <summary>
    /// EncryptedPassword/CreatedDate/LastConnectedDate/AdditionalParameters all default to
    /// whatever the source connection already had (blank/now for a brand-new one) - Repository.Update
    /// does a full-entity overwrite, so any field this object doesn't carry forward would
    /// otherwise be silently wiped on save, not just the password.
    /// </summary>
    private DatabaseConnection BuildConnection() => new()
    {
        Id = _editingConnectionId ?? Guid.NewGuid(),
        Name = string.IsNullOrWhiteSpace(Name) ? $"{Host}/{Database}" : Name,
        ProviderType = ProviderType,
        Host = Host,
        Port = Port,
        Database = Database,
        Username = Username,
        SavePassword = SavePassword,
        EncryptedPassword = _existingEncryptedPassword,
        CreatedDate = _existingCreatedDate ?? DateTime.UtcNow,
        LastConnectedDate = _existingLastConnectedDate,
        AdditionalParameters = new Dictionary<string, string>(_existingAdditionalParameters)
    };

    [RelayCommand]
    private async Task TestAsync()
    {
        IsBusy = true;
        StatusMessage = "Probando conexión...";

        try
        {
            await _commandBus.SendAsync(new TestConnectionCommand(BuildConnection(), Password));
            StatusMessage = "Conexión exitosa.";
        }
        catch (Exception ex)
        {
            // DatabaseConnectionException envuelve el error real de Npgsql como InnerException;
            // mostramos ese detalle para que se vea la causa exacta (auth, SSL, GSS, etc.).
            var detail = ex.InnerException?.Message?.Trim() is { Length: > 0 } inner
                ? inner
                : ex.Message;
            StatusMessage = $"Conexión fallida: {detail}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        IsBusy = true;
        StatusMessage = "Guardando...";

        try
        {
            var plainPassword = string.IsNullOrEmpty(Password) ? null : Password;
            SavedConnection = _editingConnectionId is not null
                ? await _commandBus.SendAsync(new UpdateConnectionCommand(BuildConnection(), plainPassword))
                : await _commandBus.SendAsync(new CreateConnectionCommand(BuildConnection(), plainPassword));
            RequestClose?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            StatusMessage = $"No se pudo guardar la conexión: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(this, EventArgs.Empty);
}
