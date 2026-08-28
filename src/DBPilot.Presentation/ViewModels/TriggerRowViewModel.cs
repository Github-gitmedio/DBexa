using CommunityToolkit.Mvvm.ComponentModel;
using DBPilot.Domain.Entities;

namespace DBPilot.Presentation.ViewModels;

/// <summary>
/// Fila de solo lectura para la pestaña "Triggers" del editor de tabla unificado.
/// Envuelve un <see cref="DatabaseTrigger"/> exponiendo strings planos para un binding
/// sencillo (Name/Schema son value objects en el dominio).
/// </summary>
public partial class TriggerRowViewModel : ObservableObject
{
    public TriggerRowViewModel(DatabaseTrigger trigger)
    {
        Name = trigger.Name;
        Schema = trigger.Schema;
        Event = trigger.TriggerEvent;
        IsEnabled = trigger.IsEnabled;
        Definition = trigger.Definition;
    }

    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _schema = string.Empty;
    [ObservableProperty] private string _event = string.Empty;
    [ObservableProperty] private bool _isEnabled = true;
    [ObservableProperty] private string _definition = string.Empty;
}
