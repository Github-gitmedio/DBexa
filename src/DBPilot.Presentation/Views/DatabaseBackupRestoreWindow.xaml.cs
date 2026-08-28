using DBPilot.Domain.Entities;
using DBPilot.Presentation.ViewModels;
using MahApps.Metro.Controls;
using Microsoft.Win32;
using System.IO;
using System.Windows;

namespace DBPilot.Presentation.Views;

public partial class DatabaseBackupRestoreWindow : MetroWindow
{
    private readonly DatabaseBackupRestoreViewModel _viewModel;

    public DatabaseBackupRestoreWindow(DatabaseBackupRestoreViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Title = $"{viewModel.OperationTitle} · {viewModel.Database}";
        viewModel.RequestBrowse += OnRequestBrowse;
        viewModel.RequestToolDirectory += OnRequestToolDirectory;
        viewModel.RequestClose += OnRequestClose;
        viewModel.LiveLogCleared += OnLiveLogCleared;
        viewModel.LiveLogBatchAvailable += OnLiveLogBatchAvailable;
        Closed += OnClosed;
    }

    private void OnLiveLogCleared(object? sender, EventArgs e) => LiveLogTextBox.Clear();

    private void OnLiveLogBatchAvailable(object? sender, DatabaseToolLogBatchEventArgs e)
    {
        LiveLogTextBox.AppendText(e.Text);
        LiveLogTextBox.ScrollToEnd();
    }

    private void OnRequestBrowse(object? sender, EventArgs e)
    {
        if (_viewModel.Format == DatabaseBackupFormat.Directory)
        {
            var folder = new OpenFolderDialog
            {
                Title = _viewModel.IsRestore
                    ? "Seleccione el directorio de respaldo PostgreSQL"
                    : "Seleccione el directorio donde se creará el respaldo"
            };
            if (folder.ShowDialog(this) == true)
                _viewModel.FilePath = _viewModel.IsRestore
                    ? folder.FolderName
                    : Path.Combine(folder.FolderName,
                        $"{_viewModel.Database}_{DateTime.Now:yyyyMMdd_HHmmss}");
            return;
        }

        if (_viewModel.IsRestore)
        {
            var open = new OpenFileDialog
            {
                Filter = "Respaldos PostgreSQL (*.backup;*.dump;*.tar;*.sql)|*.backup;*.dump;*.tar;*.sql|Todos los archivos (*.*)|*.*"
            };
            if (open.ShowDialog(this) == true)
            {
                _viewModel.FilePath = open.FileName;
                _viewModel.Format = FormatFromPath(open.FileName);
            }
            return;
        }

        var extension = _viewModel.Format switch
        {
            DatabaseBackupFormat.PlainSql => ".sql",
            DatabaseBackupFormat.Tar => ".tar",
            _ => ".backup"
        };
        var save = new SaveFileDialog
        {
            FileName = $"{_viewModel.Database}_{DateTime.Now:yyyyMMdd_HHmmss}{extension}",
            DefaultExt = extension,
            AddExtension = true,
            Filter = "Respaldo personalizado (*.backup)|*.backup|Script SQL (*.sql)|*.sql|Archivo TAR (*.tar)|*.tar"
        };
        if (save.ShowDialog(this) == true)
        {
            _viewModel.FilePath = save.FileName;
            _viewModel.Format = FormatFromPath(save.FileName);
        }
    }

    private void OnRequestToolDirectory(object? sender, EventArgs e)
    {
        var folder = new OpenFolderDialog { Title = "Seleccione la carpeta bin de PostgreSQL" };
        if (folder.ShowDialog(this) == true) _viewModel.ToolDirectory = folder.FolderName;
    }

    private void OnRequestClose(object? sender, EventArgs e) => Close();

    private void OnClosed(object? sender, EventArgs e)
    {
        _viewModel.RequestBrowse -= OnRequestBrowse;
        _viewModel.RequestToolDirectory -= OnRequestToolDirectory;
        _viewModel.RequestClose -= OnRequestClose;
        _viewModel.LiveLogCleared -= OnLiveLogCleared;
        _viewModel.LiveLogBatchAvailable -= OnLiveLogBatchAvailable;
        _viewModel.Dispose();
    }

    private static DatabaseBackupFormat FormatFromPath(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".sql" => DatabaseBackupFormat.PlainSql,
        ".tar" => DatabaseBackupFormat.Tar,
        _ => DatabaseBackupFormat.Custom
    };
}
