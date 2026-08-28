using System.Windows.Controls;
using System.Windows.Input;
using DBPilot.Domain.Entities;
using DBPilot.Presentation.ViewModels;

namespace DBPilot.Presentation.Views;

public partial class QueryHistoryView : UserControl
{
    public QueryHistoryView() => InitializeComponent();

    private void OnHistoryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is QueryHistoryViewModel viewModel && HistoryGrid.SelectedItem is QueryHistoryEntry entry)
            viewModel.ReexecuteHistoryCommand.Execute(entry);
    }

    private void OnFavoriteDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is QueryHistoryViewModel viewModel && FavoritesGrid.SelectedItem is FavoriteQuery favorite)
            viewModel.ReexecuteFavoriteCommand.Execute(favorite);
    }
}
