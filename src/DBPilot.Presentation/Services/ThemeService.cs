using System.Windows;
using AvalonDock;
using AvalonDock.Themes;
using MaterialDesignThemes.Wpf;

namespace DBPilot.Presentation.Services;

/// <summary>
/// Keeps MahApps (ControlzEx), Material Design, AvalonDock and our own DESIGN.md palette
/// (Themes/DarkPalette.xaml / LightPalette.xaml) in sync, since the app layers all of
/// these and each one owns its own independent theme state.
/// </summary>
public class ThemeService : IThemeService
{
    private const string DarkPalettePath = "themes/darkpalette.xaml";
    private const string LightPalettePath = "themes/lightpalette.xaml";

    private DockingManager? _dockingManager;

    public bool IsDarkTheme { get; private set; } = true;

    public void ApplyTheme(bool isDark)
    {
        IsDarkTheme = isDark;

        ControlzEx.Theming.ThemeManager.Current.ChangeTheme(
            System.Windows.Application.Current, isDark ? "Dark.Steel" : "Light.Steel");

        var paletteHelper = new PaletteHelper();
        var theme = paletteHelper.GetTheme();
        theme.SetBaseTheme(isDark ? BaseTheme.Dark : BaseTheme.Light);
        paletteHelper.SetTheme(theme);

        SwapPalette(isDark);

        if (_dockingManager is not null)
            _dockingManager.Theme = isDark ? new Vs2013DarkTheme() : new Vs2013LightTheme();
    }

    public void RegisterDockingManager(DockingManager manager)
    {
        _dockingManager = manager;
        manager.Theme = IsDarkTheme ? new Vs2013DarkTheme() : new Vs2013LightTheme();
    }

    /// <summary>
    /// App.xaml only ever statically merges one of DarkPalette.xaml/LightPalette.xaml
    /// (whichever matches the default IsDarkTheme value) - so on toggle, this finds
    /// whichever one is currently merged and swaps it for the other at the same slot.
    /// </summary>
    private static void SwapPalette(bool isDark)
    {
        var wantedPath = isDark ? DarkPalettePath : LightPalettePath;
        var unwantedPath = isDark ? LightPalettePath : DarkPalettePath;

        var merged = System.Windows.Application.Current.Resources.MergedDictionaries;
        for (var i = 0; i < merged.Count; i++)
        {
            var source = merged[i].Source;
            if (source is null || !source.OriginalString.Replace('\\', '/').ToLowerInvariant().EndsWith(unwantedPath))
                continue;

            merged[i] = new ResourceDictionary { Source = new Uri(wantedPath, UriKind.Relative) };
            return;
        }
    }
}
