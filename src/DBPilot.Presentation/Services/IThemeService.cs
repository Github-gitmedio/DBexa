using AvalonDock;

namespace DBPilot.Presentation.Services;

public interface IThemeService
{
    bool IsDarkTheme { get; }

    void ApplyTheme(bool isDark);

    /// <summary>
    /// AvalonDock owns its own theme independently of MahApps/Material Design, so the
    /// DockingManager has to be told explicitly whenever the app theme changes.
    /// </summary>
    void RegisterDockingManager(DockingManager manager);
}
