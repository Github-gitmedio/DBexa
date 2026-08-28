using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DBPilot.Presentation.ViewModels;

namespace DBPilot.Presentation.Views;

public partial class ObjectExplorerView : UserControl
{
    public ObjectExplorerView()
    {
        InitializeComponent();
    }

    private void OnTreeViewItemPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is TreeViewItem item)
            item.IsSelected = true;
    }

    private static readonly NodeKind[] KindsWithMenu =
        [NodeKind.Server,NodeKind.Database,NodeKind.Schema,NodeKind.TablesFolder,NodeKind.Table,
         NodeKind.View,NodeKind.MaterializedView,NodeKind.Function,NodeKind.Procedure,NodeKind.Trigger,
         NodeKind.Sequence,NodeKind.UserType,NodeKind.Domain,NodeKind.Extension,NodeKind.Language,
         NodeKind.Role,NodeKind.User,NodeKind.Column,NodeKind.Constraint,NodeKind.Index,NodeKind.Policy,
         NodeKind.Partition,NodeKind.Session,NodeKind.Lock,NodeKind.Setting,NodeKind.Statistics,NodeKind.Maintenance,
         NodeKind.Tablespace,NodeKind.ForeignDataWrapper,NodeKind.ForeignServer,NodeKind.EventTrigger,
         NodeKind.Publication,NodeKind.Subscription];

    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TreeNodeViewModel node } && !KindsWithMenu.Contains(node.Kind))
            e.Handled = true;
    }

    private void OnTablePropertiesClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.OpenTablePropertiesCommand.Execute(node);
    }

    private void OnEditDataClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.OpenEditDataCommand.Execute(node);
    }

    private void OnShowDiagramClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.ShowDiagramCommand.Execute(node);
    }

    private void OnRenameTableClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.RenameTableCommand.Execute(node);
    }

    private void OnDropTableClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.DropTableCommand.Execute(node);
    }

    private void OnTruncateTableClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.TruncateTableCommand.Execute(node);
    }

    private void OnGenerateScriptClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node, Tag: string tag } &&
            DataContext is ObjectExplorerViewModel viewModel && Enum.TryParse<TableScriptKind>(tag, out var kind))
            viewModel.GenerateTableScriptCommand.Execute((node, kind));
    }

    private void OnExportTableClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node, Tag: string tag } &&
            DataContext is ObjectExplorerViewModel viewModel && Enum.TryParse<TableExportFormat>(tag, out var format))
            viewModel.ExportTableCommand.Execute((node, format));
    }

    private void OnImportTableDataClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node, Tag: string tag } &&
            DataContext is ObjectExplorerViewModel viewModel && Enum.TryParse<TableImportFormat>(tag, out var format))
            viewModel.ImportTableDataCommand.Execute((node, format));
    }

    private void OnCopyTableNameClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.CopyTableNameCommand.Execute(node);
    }

    private void OnCopyFullTableNameClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.CopyFullTableNameCommand.Execute(node);
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.RefreshNodeCommand.Execute(node);
    }

    // ----- Conexión (Server) -----

    private void OnNewConnectionClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is ObjectExplorerViewModel viewModel)
            viewModel.NewConnectionCommand.Execute(null);
    }

    private void OnEditConnectionClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.EditConnectionCommand.Execute(node);
    }

    private void OnDuplicateConnectionClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.DuplicateConnectionCommand.Execute(node);
    }

    private void OnDeleteConnectionClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.DeleteConnectionCommand.Execute(node);
    }

    private void OnConnectServerClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.ConnectServerCommand.Execute(node);
    }

    private void OnDisconnectServerClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.DisconnectServerCommand.Execute(node);
    }

    private void OnTestServerConnectionClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.TestServerConnectionCommand.Execute(node);
    }

    // ----- Base de Datos -----

    private void OnNewDatabaseClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.NewDatabaseCommand.Execute(node);
    }

    private void OnRenameDatabaseClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.RenameDatabaseCommand.Execute(node);
    }

    private void OnDuplicateDatabaseClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.DuplicateDatabaseCommand.Execute(node);
    }

    private void OnDropDatabaseClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.DropDatabaseCommand.Execute(node);
    }

    private void OnBackupDatabaseClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.BackupDatabaseCommand.Execute(node);
    }

    private void OnRestoreDatabaseClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.RestoreDatabaseCommand.Execute(node);
    }

    private void OnGenerateDatabaseScriptClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.GenerateDatabaseScriptCommand.Execute(node);
    }

    private void OnDatabasePropertiesClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.DatabasePropertiesCommand.Execute(node);
    }

    // ----- Esquema -----

    private void OnNewSchemaClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.NewSchemaCommand.Execute(node);
    }

    private void OnRenameSchemaClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.RenameSchemaCommand.Execute(node);
    }

    private void OnDropSchemaClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.DropSchemaCommand.Execute(node);
    }

    private void OnTransferSchemaOwnerClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.TransferSchemaOwnerCommand.Execute(node);
    }

    private void OnSchemaPropertiesClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.SchemaPropertiesCommand.Execute(node);
    }

    // ----- Carpeta Tables -----

    private void OnNewTableClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.NewTableCommand.Execute(node);
    }

    private void OnImportTableClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: TreeNodeViewModel node } && DataContext is ObjectExplorerViewModel viewModel)
            viewModel.ImportTableCommand.Execute(node);
    }

    private void OnNodeMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2)
            return;

        if (sender is not FrameworkElement { DataContext: TreeNodeViewModel node } || DataContext is not ObjectExplorerViewModel viewModel)
            return;

        if(node.Kind==NodeKind.Table)
        {
            viewModel.OpenEditDataCommand.Execute(node);
            e.Handled = true;
        }
        else if(node.Kind is NodeKind.Lock or NodeKind.Setting or NodeKind.Session)
        {
            viewModel.ShowObjectPropertiesCommand.Execute(node);
            e.Handled=true;
        }
        else if(KindsWithMenu.Contains(node.Kind) && node.Kind is not (NodeKind.Statistics or NodeKind.Maintenance))
        {
            viewModel.OpenObjectDefinitionCommand.Execute(node);
            e.Handled=true;
        }
    }

    private void OnOpenObjectDefinitionClick(object sender,RoutedEventArgs e)
    {
        if(sender is MenuItem {DataContext:TreeNodeViewModel node}&&DataContext is ObjectExplorerViewModel vm)
            vm.OpenObjectDefinitionCommand.Execute(node);
    }

    private void OnObjectPropertiesClick(object sender,RoutedEventArgs e)
    {
        if(sender is MenuItem {DataContext:TreeNodeViewModel node}&&DataContext is ObjectExplorerViewModel vm)
            vm.ShowObjectPropertiesCommand.Execute(node);
    }

    private void OnGenerateDropObjectClick(object sender,RoutedEventArgs e)
    {
        if(sender is MenuItem {DataContext:TreeNodeViewModel node}&&DataContext is ObjectExplorerViewModel vm)
            vm.GenerateDropObjectCommand.Execute(node);
    }

    private void OnRefreshMaterializedViewClick(object sender,RoutedEventArgs e)
    {
        if(sender is MenuItem {DataContext:TreeNodeViewModel node}&&DataContext is ObjectExplorerViewModel vm)
            vm.RefreshMaterializedViewCommand.Execute(node);
    }

    private void OnCopyObjectNameClick(object sender,RoutedEventArgs e)
    {
        if(sender is MenuItem {DataContext:TreeNodeViewModel node}&&DataContext is ObjectExplorerViewModel vm)
            vm.CopyObjectNameCommand.Execute(node);
    }

    private void OnControlSessionClick(object sender,RoutedEventArgs e)
    {
        if(sender is MenuItem {DataContext:TreeNodeViewModel node,Tag:string action}&&DataContext is ObjectExplorerViewModel vm)
            vm.ControlSessionCommand.Execute((node,action=="Terminate"));
    }

    private async void OnRefreshParentClick(object sender,RoutedEventArgs e)
    {
        if(sender is MenuItem {DataContext:TreeNodeViewModel {Parent:not null} node})
            await node.Parent.RefreshAsync();
    }

    private void OnShowDatabaseStatisticsClick(object sender,RoutedEventArgs e)
    {
        if(sender is MenuItem {DataContext:TreeNodeViewModel node}&&DataContext is ObjectExplorerViewModel vm)
            vm.ShowDatabaseStatisticsCommand.Execute(node);
    }

    private void OnOpenMaintenanceScriptClick(object sender,RoutedEventArgs e)
    {
        if(sender is MenuItem {DataContext:TreeNodeViewModel node}&&DataContext is ObjectExplorerViewModel vm)
            vm.OpenMaintenanceScriptCommand.Execute(node);
    }

    private void OnOpenSettingScriptClick(object sender,RoutedEventArgs e)
    {
        if(sender is MenuItem {DataContext:TreeNodeViewModel node}&&DataContext is ObjectExplorerViewModel vm)
            vm.OpenSettingScriptCommand.Execute(node);
    }

    // Quick keys (per traeaexplo.txt's "Acciones rápidas"), scoped to Table nodes only.
    private void OnTreeViewPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TreeView treeView || treeView.SelectedItem is not TreeNodeViewModel { Kind: NodeKind.Table } node)
            return;
        if (DataContext is not ObjectExplorerViewModel viewModel)
            return;

        if (e.Key == Key.F2)
        {
            viewModel.RenameTableCommand.Execute(node);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete)
        {
            viewModel.DropTableCommand.Execute(node);
            e.Handled = true;
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            viewModel.CopyTableNameCommand.Execute(node);
            e.Handled = true;
        }
    }
}
