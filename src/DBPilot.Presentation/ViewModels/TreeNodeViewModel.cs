using CommunityToolkit.Mvvm.ComponentModel;
using System.Collections.ObjectModel;

namespace DBPilot.Presentation.ViewModels;

public enum NodeKind
{
    Server, Database, SchemaFolder, Schema, ObjectFolder, TablesFolder, Table, View, Function, Procedure, Trigger,
    Sequence, MaterializedView, UserType, Domain, Extension, Language, Role, User,
    ColumnsFolder, Column, ConstraintsFolder, Constraint, IndexesFolder, Index,
    PoliciesFolder, Policy, PartitionsFolder, Partition, SessionsFolder, Session,
    LocksFolder, Lock, SettingsFolder, Setting, Statistics, Maintenance, Error,
    Tablespace, ForeignDataWrapper, ForeignServer, EventTrigger, Publication, Subscription
}

public enum TreeConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Error
}

/// <summary>
/// Generic, lazily-loaded Object Explorer node. A single reusable shape keeps the
/// SSMS-style hierarchy (Server > Database > Schema > Tables/Views/...) simple to render.
/// </summary>
public partial class TreeNodeViewModel : ObservableObject
{
    public TreeNodeViewModel(string title, NodeKind kind, Func<Task<IEnumerable<TreeNodeViewModel>>>? loadChildren = null, object? tag = null)
    {
        Title = title;
        Kind = kind;
        Tag = tag;
        _loadChildren = loadChildren;

        if (loadChildren is not null)
            Children.Add(LoadingPlaceholder);
    }

    private static TreeNodeViewModel LoadingPlaceholder => new("Cargando...", NodeKind.ObjectFolder);

    private readonly Func<Task<IEnumerable<TreeNodeViewModel>>>? _loadChildren;
    private bool _isLoaded;
    private string _activeFilter = string.Empty;

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private NodeKind _kind;

    [ObservableProperty]
    private bool _isExpanded;

    [ObservableProperty]
    private bool _isVisible = true;

    [ObservableProperty]
    private TreeConnectionState _connectionState = TreeConnectionState.Disconnected;

    public string ConnectionStatusText => ConnectionState switch
    {
        TreeConnectionState.Connecting => "Conectando…",
        TreeConnectionState.Connected => "Conectado",
        TreeConnectionState.Error => "Conexión perdida o no disponible",
        _ => "Desconectado"
    };

    partial void OnConnectionStateChanged(TreeConnectionState value) =>
        OnPropertyChanged(nameof(ConnectionStatusText));

    public bool IsLoaded => _isLoaded;

    public object? Tag { get; }

    public ObservableCollection<TreeNodeViewModel> Children { get; } = [];

    /// <summary>
    /// Agrega un hijo ya materializado conservando la relación de navegación. Se usa,
    /// entre otros casos, para construir árboles sintéticos de resultados sin activar
    /// los cargadores lazy del explorador principal.
    /// </summary>
    public void AddChild(TreeNodeViewModel child)
    {
        ArgumentNullException.ThrowIfNull(child);
        child.Parent = this;
        Children.Add(child);
    }

    async partial void OnIsExpandedChanged(bool value)
    {
        if (!value || _isLoaded || _loadChildren is null)
            return;
        await LoadChildrenAsync(showPlaceholder: false);
    }

    public TreeNodeViewModel? Parent { get; private set; }

    public async Task RefreshAsync()
    {
        if (_loadChildren is null)
        {
            if (Parent is not null)
                await Parent.RefreshAsync();
            return;
        }

        await LoadChildrenAsync(showPlaceholder: true);
    }

    private async Task LoadChildrenAsync(bool showPlaceholder)
    {
        if (_loadChildren is null) return;
        var serverRoot = FindServerRoot();
        if (serverRoot is not null && serverRoot.ConnectionState != TreeConnectionState.Connected)
            serverRoot.ConnectionState = TreeConnectionState.Connecting;
        _isLoaded = true;
        Children.Clear();
        if (showPlaceholder) Children.Add(LoadingPlaceholder);

        try
        {
            var children = await _loadChildren();
            Children.Clear();
            foreach (var child in children)
            {
                child.Parent = this;
                child.ApplyFilter(_activeFilter);
                Children.Add(child);
            }
            if (serverRoot is not null)
                serverRoot.ConnectionState = TreeConnectionState.Connected;
        }
        catch (Exception ex)
        {
            if (serverRoot is not null)
                serverRoot.ConnectionState = TreeConnectionState.Error;
            Children.Clear();
            Children.Add(new TreeNodeViewModel($"Error al cargar: {ex.Message}", NodeKind.Error));
        }

        ApplyFilter(_activeFilter);
    }

    private TreeNodeViewModel? FindServerRoot()
    {
        TreeNodeViewModel? current = this;
        while (current is not null && current.Kind != NodeKind.Server)
            current = current.Parent;
        return current;
    }

    public bool ApplyFilter(string? filter)
    {
        _activeFilter = filter?.Trim() ?? string.Empty;
        if (_activeFilter.Length == 0)
        {
            IsVisible = true;
            foreach (var child in Children) child.ApplyFilter(string.Empty);
            return true;
        }

        var selfMatches = Title.Contains(_activeFilter, StringComparison.CurrentCultureIgnoreCase);
        // No usar Any directamente: su cortocircuito dejaría sin filtrar a los hermanos
        // posteriores a la primera coincidencia.
        var childMatches = false;
        foreach (var child in Children)
            childMatches |= child.ApplyFilter(_activeFilter);
        IsVisible = selfMatches || childMatches || (!_isLoaded && _loadChildren is not null);
        return IsVisible;
    }
}
