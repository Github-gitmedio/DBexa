using System.Windows;
using DBPilot.Presentation.ViewModels;
using DBPilot.Presentation.Views;

namespace DBPilot.Presentation.Services;

public enum AppDialogButtons { Ok, OkCancel, YesNo, YesNoCancel }
public enum AppDialogKind { Information, Warning, Error, Question }
public enum AppDialogResult { None, Ok, Yes, No, Cancel }

/// <summary>
/// Punto único para avisos y confirmaciones con el lenguaje visual de DBexa.
/// Sustituye MessageBox sin perder la semántica Sí/No/Cancelar.
/// </summary>
public static class AppDialog
{
    public static AppDialogResult Show(
        string message,
        string title,
        AppDialogButtons buttons = AppDialogButtons.Ok,
        AppDialogKind kind = AppDialogKind.Information,
        Window? owner = null)
    {
        var translate = LocalizationService.TranslateCurrent;
        var (primary, secondary, cancel, showCancel) = buttons switch
        {
            AppDialogButtons.Ok => ("Aceptar", (string?)null, "Cancelar", false),
            AppDialogButtons.OkCancel => ("Aceptar", (string?)null, "Cancelar", true),
            AppDialogButtons.YesNo => ("Sí", "No", "Cancelar", false),
            AppDialogButtons.YesNoCancel => ("Sí", "No", "Cancelar", true),
            _ => ("Aceptar", (string?)null, "Cancelar", false)
        };

        primary = translate(primary);
        secondary = secondary is null ? null : translate(secondary);
        cancel = translate(cancel);
        var (icon, accent) = kind switch
        {
            AppDialogKind.Warning => ("AlertOutline", "#D97706"),
            AppDialogKind.Error => ("AlertCircleOutline", "#C53030"),
            AppDialogKind.Question => ("HelpCircleOutline", "#2F5FB3"),
            _ => ("InformationOutline", "#2F5FB3")
        };

        var viewModel = new ConfirmDialogViewModel(translate(title), translate(message), primary, icon, accent,
            secondary, cancel, showCancel);
        var window = new ConfirmDialogWindow(viewModel);
        var effectiveOwner = owner ?? ActiveOwner();
        if (effectiveOwner is { IsVisible: true } && !ReferenceEquals(effectiveOwner, window))
            window.Owner = effectiveOwner;
        window.ShowDialog();

        return viewModel.Result switch
        {
            ConfirmDialogResult.Confirmed when buttons is AppDialogButtons.YesNo or AppDialogButtons.YesNoCancel => AppDialogResult.Yes,
            ConfirmDialogResult.Confirmed => AppDialogResult.Ok,
            ConfirmDialogResult.Secondary => AppDialogResult.No,
            ConfirmDialogResult.Cancelled => AppDialogResult.Cancel,
            _ => AppDialogResult.None
        };
    }

    public static AppDialogResult Show(
        Window owner,
        string message,
        string title,
        AppDialogButtons buttons = AppDialogButtons.Ok,
        AppDialogKind kind = AppDialogKind.Information) =>
        Show(message, title, buttons, kind, owner);

    private static Window? ActiveOwner()
    {
        var application = System.Windows.Application.Current;
        if (application is null) return null;
        return application.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive)
               ?? application.MainWindow;
    }
}
