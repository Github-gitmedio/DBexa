using System.ComponentModel;
using DBPilot.Domain.Entities;

namespace DBPilot.Presentation.ViewModels;

/// <summary>Common shape for anything that can live in the main document area (SQL editor, table editor, ...).</summary>
public interface IDocumentTabViewModel : INotifyPropertyChanged
{
    string Title { get; }
}

/// <summary>
/// Contexto opcional que un documento puede ofrecer al asistente sin acoplarlo a un
/// ViewModel concreto. No contiene credenciales en texto plano ni permite ejecutar SQL.
/// </summary>
public interface IDatabaseContextDocument
{
    DatabaseConnection? ContextConnection { get; }
    string? ContextDatabase { get; }
    string? ContextObject { get; }
}
