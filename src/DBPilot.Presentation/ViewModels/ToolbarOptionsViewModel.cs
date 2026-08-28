using CommunityToolkit.Mvvm.ComponentModel;
using DBPilot.Presentation.Services;

namespace DBPilot.Presentation.ViewModels;

/// <summary>
/// Estado observable de la visibilidad de comandos de la barra principal.
/// Separado de MainViewModel para que la aplicación de preferencias no afecte
/// documentos, conexiones ni comandos ya existentes.
/// </summary>
public partial class ToolbarOptionsViewModel : ObservableObject
{
    [ObservableProperty] private bool _showNewConnection = true;
    [ObservableProperty] private bool _showNewQuery = true;
    [ObservableProperty] private bool _showOpen = true;
    [ObservableProperty] private bool _showSave = true;
    [ObservableProperty] private bool _showExecute = true;
    [ObservableProperty] private bool _showExplain = true;
    [ObservableProperty] private bool _showValidate = true;
    [ObservableProperty] private bool _showStop = true;
    [ObservableProperty] private bool _showHistory = true;
    [ObservableProperty] private bool _showServerStatus = true;
    [ObservableProperty] private bool _showUserManager = true;
    [ObservableProperty] private bool _showRefreshExplorer = true;

    public ToolbarOptionsViewModel(EditorPreferences preferences) => Apply(preferences);

    public void Apply(EditorPreferences preferences)
    {
        ShowNewConnection = preferences.ShowToolbarNewConnection;
        ShowNewQuery = preferences.ShowToolbarNewQuery;
        ShowOpen = preferences.ShowToolbarOpen;
        ShowSave = preferences.ShowToolbarSave;
        ShowExecute = preferences.ShowToolbarExecute;
        ShowExplain = preferences.ShowToolbarExplain;
        ShowValidate = preferences.ShowToolbarValidate;
        ShowStop = preferences.ShowToolbarStop;
        ShowHistory = preferences.ShowToolbarHistory;
        ShowServerStatus = preferences.ShowToolbarServerStatus;
        ShowUserManager = preferences.ShowToolbarUserManager;
        ShowRefreshExplorer = preferences.ShowToolbarRefreshExplorer;
    }
}
