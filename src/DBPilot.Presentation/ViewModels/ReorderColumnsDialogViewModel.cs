using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace DBPilot.Presentation.ViewModels;

/// <summary>
/// Cosmetic-only column reordering - Postgres has no ALTER TABLE to physically reorder columns
/// (that requires recreating the table), so this only ever changes the in-memory grid order, never
/// generates DDL.
/// </summary>
public partial class ReorderColumnsDialogViewModel : ObservableObject
{
    public ReorderColumnsDialogViewModel(IEnumerable<ColumnRowViewModel> columns)
    {
        Items = new ObservableCollection<ColumnRowViewModel>(columns);
        _selectedItem = Items.FirstOrDefault();
    }

    public ObservableCollection<ColumnRowViewModel> Items { get; }

    [ObservableProperty] private ColumnRowViewModel? _selectedItem;

    public bool Applied { get; private set; }

    public event EventHandler? RequestClose;

    [RelayCommand]
    private void MoveUp()
    {
        if (SelectedItem is null) return;
        var index = Items.IndexOf(SelectedItem);
        if (index > 0) Items.Move(index, index - 1);
    }

    [RelayCommand]
    private void MoveDown()
    {
        if (SelectedItem is null) return;
        var index = Items.IndexOf(SelectedItem);
        if (index >= 0 && index < Items.Count - 1) Items.Move(index, index + 1);
    }

    [RelayCommand]
    private void Ok()
    {
        Applied = true;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(this, EventArgs.Empty);
}
