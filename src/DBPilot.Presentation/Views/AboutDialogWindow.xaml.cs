using DBPilot.Presentation.Services;
using MahApps.Metro.Controls;

namespace DBPilot.Presentation.Views;

public partial class AboutDialogWindow : MetroWindow
{
    private static readonly IReadOnlyList<ThirdPartyLibraryCredit> ThirdPartyLibraries =
    [
        new("AvalonEdit", "AvalonEdit Contributors / ICSharpCode", "MIT"),
        new("CommunityToolkit.Mvvm", "Microsoft", "MIT"),
        new("AvalonDock y tema VS2013", "Dirkster99 y colaboradores de AvalonDock", "Ms-PL"),
        new("MahApps.Metro", "Jan Karger, Dennis Daume, Brendan Forster, Paul Jenkins, Jake Ginnivan y Alex Mitchell", "MIT"),
        new("MaterialDesignThemes", "James Willock y colaboradores", "MIT"),
        new("GraphX", "panthernet y colaboradores", "Apache-2.0"),
        new("Npgsql", "Shay Rojansky, Nikita Kazmin y colaboradores de Npgsql", "PostgreSQL"),
        new("Entity Framework Core y Microsoft.Extensions", "Microsoft", "MIT"),
        new("Microsoft.Extensions.AI y OpenAI", "Microsoft", "MIT"),
        new("ClosedXML", "Jan Havlíček, Francois Botha, Aleksei Pankratev, Manuel de Leon y Amir Ghezelbash", "MIT"),
        new("DocumentFormat.OpenXml", "Microsoft", "MIT"),
        new("Serilog y sinks", "Microsoft y Serilog Contributors", "Apache-2.0")
    ];

    public AboutDialogWindow()
    {
        InitializeComponent();

        VersionText.Text = $"{LocalizationService.TranslateCurrent("Versión")} {GetApplicationVersion()}";
        CopyrightText.Text = $"© {DateTime.Now.Year} Gitmedio";
        ThirdPartyLibrariesList.ItemsSource = ThirdPartyLibraries;
    }

    public static string GetApplicationVersion()
    {
        var version = typeof(App).Assembly.GetName().Version ?? new Version(1, 0, 0);
        return version.Build >= 0
            ? $"{version.Major}.{version.Minor}.{version.Build}"
            : $"{version.Major}.{version.Minor}";
    }

    private void OnCloseClick(object sender, System.Windows.RoutedEventArgs e) => Close();
}

public sealed record ThirdPartyLibraryCredit(string Name, string Authors, string License);
