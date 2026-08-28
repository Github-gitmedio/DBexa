using DBPilot.Application.Sql;
using DBPilot.Domain.Entities;
using DBPilot.Presentation.Behaviors;
using DBPilot.Presentation.Controls;
using DBPilot.Presentation.Helpers;
using DBPilot.Presentation.Highlighting;
using DBPilot.Presentation.Sql;
using DBPilot.Presentation.Sql.Diagnostics;
using DBPilot.Presentation.Sql.QuickFixes;
using DBPilot.Presentation.Sql.Semantics;
using DBPilot.Presentation.Services;
using DBPilot.Presentation.ViewModels;
using DocumentFormat.OpenXml.Bibliography;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Diagnostics;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Rendering;
using MaterialDesignThemes.Wpf;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace DBPilot.Presentation.Views;

public partial class SqlEditorView : UserControl
{
    private FoldingManager? _foldingManager;
    private CompletionWindow? _completionWindow;
    private CompletionWindow? _completionLoadingWindow;
    private StableCompletionFilterSession? _completionFilterSession;
    private ContextMenu? _quickFixMenu;
    private long _completionRequestVersion;
    private long _textRefreshVersion;
    private ToolTip? _toolTip;
    private SqlAliasHighlighter? _aliasHighlighter;
    private DiagnosticsService? _diagnostics;
    private SqlDiagnosticBackgroundRenderer? _diagnosticBackgroundRenderer;
    private readonly BookmarkMargin _bookmarkMargin = new();
    private SqlMultiCaretController? _multiCaret;
    private readonly Stack<int> _navigationBack = new();
    private readonly Stack<int> _navigationForward = new();
    private IReadOnlyList<SqlDocumentSymbol> _outlineSymbols = [];
    private bool _viewInitialized;
    private bool _connectionsRequested;
    private bool _restoreSelectionActionsAfterContextMenu;
    private SqlEditorViewModel? _semanticViewModel;

    public static readonly RoutedEvent SendSelectionToAssistantRequestedEvent = EventManager.RegisterRoutedEvent(
        nameof(SendSelectionToAssistantRequested),
        RoutingStrategy.Bubble,
        typeof(RoutedEventHandler),
        typeof(SqlEditorView));

    public event RoutedEventHandler SendSelectionToAssistantRequested
    {
        add => AddHandler(SendSelectionToAssistantRequestedEvent, value);
        remove => RemoveHandler(SendSelectionToAssistantRequestedEvent, value);
    }

    private enum ReferencedObjectKind { Table, View, Function, Procedure }

    private sealed record ReferencedDatabaseObject(
        ReferencedObjectKind Kind,
        string Schema,
        string Name,
        string? IdentityArguments = null);

    // True durante el TextChanged causado por Complete() al aceptar una sugerencia.
    // Impide que ese cambio reabra la ventana de autocompletado inmediatamente.
    private bool _suppressAutoTrigger;

    // Estado de búsqueda
    private List<(int Offset, int Length)> _searchResults = [];
    private int _currentResultIndex = -1;

    // Referencias a items del menú contextual que necesitan estado dinámico
    private MenuItem? _cmExecSel, _cmExecQuery;
    private MenuItem? _cmCut, _cmCopy, _cmPaste, _cmDelete;
    private MenuItem? _cmUndo, _cmRedo;
    private MenuItem? _cmGoToDef, _cmViewStruct, _cmViewCols, _cmOpenData;
    private MenuItem? _cmCopyName, _cmCopyFullName;
    private MenuItem? _cmFindUsages, _cmRenameSymbol;
    private MenuItem? _cmQuickFix;

    public string SelectedText => Editor.SelectedText;
    public int SelectedStartOffset => Editor.SelectionStart;

    public SqlEditorView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += (_, _) => HideSelectionActions();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (!_viewInitialized)
        {
            _viewInitialized = true;
            _foldingManager = FoldingManager.Install(Editor.TextArea);
            _aliasHighlighter = new SqlAliasHighlighter(Editor.Document);
            Editor.TextArea.TextView.LineTransformers.Add(_aliasHighlighter);
            Editor.TextArea.LeftMargins.Insert(0, _bookmarkMargin);

            // Sustituir el LineNumberMargin nativo por uno compacto con separación
            // configurable y divisor continuo de un píxel.
            var nativeLineNumber = Editor.TextArea.LeftMargins.OfType<LineNumberMargin>().FirstOrDefault();
            if (nativeLineNumber is not null)
            {
                var idx = Editor.TextArea.LeftMargins.IndexOf(nativeLineNumber);
                Editor.TextArea.LeftMargins[idx] = new SqlLineNumberMargin();
            }

            // La numeración debe ser el último canal, pegado al texto. El margen de
            // plegado se conserva a su izquierda, sin crear un espacio vacío entre
            // el separador de números y el primer carácter.
            var lineNumberMargin = Editor.TextArea.LeftMargins.OfType<LineNumberMargin>().FirstOrDefault();
            if (lineNumberMargin is not null)
            {
                Editor.TextArea.LeftMargins.Remove(lineNumberMargin);
                Editor.TextArea.LeftMargins.Add(lineNumberMargin);
            }
            // Reaplicar después de sustituir los márgenes nativos. La preferencia es global
            // y también la consumen los editores de scripts, permisos y triggers.
            AvalonEditTheme.ApplyCurrent(Editor);
            
            // Diagnósticos + squigglies: el fork de AvalonEdit expone una API nativa.
            // Install() conecta el renderer de subrayados ondulados y el margen de
            // marcadores; el DiagnosticManager hace debounce + snapshot y reanaliza
            // el documento en segundo plano al editar.
            _diagnostics = DiagnosticsService.Install(Editor);
            _diagnostics.RegisterProvider(new SqlAnalyzer(
                () => (DataContext as SqlEditorViewModel)?.Catalog,
                () => (DataContext as SqlEditorViewModel)?.GetCachedTableDetails() ?? [],
                (schema, relation, cancellationToken) => DataContext is not SqlEditorViewModel semanticViewModel
                    ? Task.FromResult<DatabaseTable?>(null)
                    : semanticViewModel.GetSemanticRelationDetailAsync(schema, relation, cancellationToken),
                () => (DataContext as SqlEditorViewModel)?.SemanticSearchPath));
            _diagnosticBackgroundRenderer = new SqlDiagnosticBackgroundRenderer(_diagnostics.Manager);
            Editor.TextArea.TextView.BackgroundRenderers.Insert(0, _diagnosticBackgroundRenderer);
            _multiCaret = new SqlMultiCaretController(Editor);
            Editor.TextArea.TextView.BackgroundRenderers.Add(_multiCaret);
            Editor.Options.EnableRectangularSelection = true;
            // Mantener selección rectangular, pero no extender una selección lineal
            // hasta el final visual de cada línea. Así el resaltado coincide punto a
            // punto con el texto elegido.
            Editor.Options.EnableVirtualSpace = false;

            // El margen izquierdo del editor se deja por DEFECTO (AvalonEdit: solo
            // números de línea + hueco nativo). Retiramos el DiagnosticsMargin que el fork
            // instala automáticamente, para no añadir ningún canal extra a la izquierda.
            // Los diagnósticos siguen visibles como squigglies y en el tooltip.
            var forkMargin = Editor.TextArea.LeftMargins.OfType<DiagnosticsMargin>().FirstOrDefault();
            if (forkMargin is not null)
                Editor.TextArea.LeftMargins.Remove(forkMargin);

            Editor.TextChanged += OnTextChanged;
            Editor.TextArea.PreviewLostKeyboardFocus += OnEditorPreviewLostKeyboardFocus;
            Editor.PreviewKeyDown += OnEditorPreviewKeyDown;
            Editor.PreviewTextInput += OnEditorPreviewTextInput;
            Editor.TextArea.TextView.PreviewMouseLeftButtonDown += OnEditorPreviewMouseLeftButtonDown;
            Editor.AddHandler(Mouse.PreviewMouseUpEvent,
                new MouseButtonEventHandler(OnEditorPreviewMouseLeftButtonUp), handledEventsToo: true);
            Editor.TextArea.SelectionChanged += OnEditorSelectionChanged;
            Editor.IsVisibleChanged += (_, args) =>
            {
                if (args.NewValue is false)
                    HideSelectionActions();
            };
            Editor.TextArea.TextView.MouseHover += OnTextViewMouseHover;
            Editor.TextArea.TextView.MouseHoverStopped += OnTextViewMouseHoverStopped;
            Editor.TextArea.TextView.VisualLinesChanged += OnEditorVisualLinesChanged;
            Editor.SizeChanged += OnEditorSizeChanged;
            if (Editor.Document.TextLength >= 8_000)
                _ = RefreshAfterBulkTextLoadAsync(Editor.Text, ++_textRefreshVersion);
            else
                UpdateFoldings();
            BuildEditorContextMenu();

            // Barra de búsqueda
            SearchBox.TextChanged += OnSearchBoxTextChanged;
            SearchBox.PreviewKeyDown += OnSearchBoxKeyDown;
            SearchNextBtn.Click += (_, _) => NavigateSearch(forward: true);
            SearchPrevBtn.Click += (_, _) => NavigateSearch(forward: false);
            SearchMatchCase.Click += OnSearchOptionToggled;
            SearchWholeWords.Click += OnSearchOptionToggled;
            SearchUseRegex.Click += OnSearchOptionToggled;
            SearchCloseBtn.Click += (_, _) => CloseSearchBar();
            OutlineSearchBox.TextChanged += (_, _) => RefreshOutlineTree();
        }

        RegisterSemanticViewModel(DataContext as SqlEditorViewModel);
        RequestLoadConnections();
        _ = RefreshSemanticContextAsync();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        RegisterSemanticViewModel(e.NewValue as SqlEditorViewModel);
        _ = RefreshSemanticContextAsync();
    }

    private void RegisterSemanticViewModel(SqlEditorViewModel? viewModel)
    {
        if (ReferenceEquals(_semanticViewModel, viewModel)) return;
        if (_semanticViewModel is not null)
        {
            _semanticViewModel.SemanticContextChanged -= OnSemanticContextChanged;
            _semanticViewModel.PropertyChanged -= OnEditorViewModelPropertyChanged;
            _semanticViewModel.ActiveQueryExecutions.CollectionChanged -= OnActiveQueryExecutionsChanged;
        }
        _semanticViewModel = viewModel;
        if (_semanticViewModel is not null)
        {
            _semanticViewModel.SemanticContextChanged += OnSemanticContextChanged;
            _semanticViewModel.PropertyChanged += OnEditorViewModelPropertyChanged;
            _semanticViewModel.ActiveQueryExecutions.CollectionChanged += OnActiveQueryExecutionsChanged;
        }
        RefreshExecutionIndicators();
    }

    private void OnActiveQueryExecutionsChanged(object? sender, NotifyCollectionChangedEventArgs e) =>
        _ = Dispatcher.BeginInvoke(new Action(RefreshExecutionIndicators),
            System.Windows.Threading.DispatcherPriority.Loaded);

    private void OnEditorViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SqlEditorViewModel.IsExecuting) or nameof(SqlEditorViewModel.IsExplainExecuting))
        {
            if (_semanticViewModel?.IsNonExplainExecuting == true)
                HideSelectionActions();
            _ = Dispatcher.BeginInvoke(
                new Action(RefreshExecutionIndicators),
                System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    private void OnEditorVisualLinesChanged(object? sender, EventArgs e) =>
        RefreshExecutionIndicators();

    private void OnEditorSizeChanged(object sender, SizeChangedEventArgs e) =>
        RefreshExecutionIndicators();

    private void RefreshExecutionIndicators()
    {
        if (_semanticViewModel is null || Editor.Document is null)
            return;

        var executions = _semanticViewModel.ActiveQueryExecutions.ToArray();
        try
        {
            var textView = Editor.TextArea.TextView;
            textView.EnsureVisualLines();
            foreach (var execution in executions)
            {
                var safeOffset = Math.Clamp(execution.StartOffset, 0, Editor.Document.TextLength);
                var line = Editor.Document.GetLineByOffset(safeOffset);
                if (textView.GetVisualLine(line.LineNumber) is null)
                {
                    execution.IsAnchorVisible = false;
                    continue;
                }

                var visual = textView.GetVisualPosition(
                    new TextViewPosition(line.LineNumber, 1),
                    VisualYPosition.LineMiddle);
                var anchor = textView.TranslatePoint(visual, Editor);
                execution.VisualTop = Math.Max(1, anchor.Y - 9);
                execution.VisualWidth = Math.Max(82, Editor.ActualWidth - 9);
                execution.IsAnchorVisible = true;
            }
        }
        catch (InvalidOperationException)
        {
            foreach (var execution in executions)
                execution.IsAnchorVisible = false;
        }
    }

    private void OnSemanticContextChanged(object? sender, EventArgs e)
    {
        // La definición pudo llegar desde el Explorador antes que el catálogo. Al
        // completarse, se liga inmediatamente contra el AST sin modificar el texto.
        _ = Dispatcher.InvokeAsync(() =>
        {
            _ = BuildCurrentSemanticModel();
            Editor.TextArea.TextView.Redraw();
        });
    }

    private async Task RefreshSemanticContextAsync()
    {
        if (!IsLoaded || DataContext is not SqlEditorViewModel viewModel)
            return;
        try
        {
            await viewModel.EnsureSemanticCatalogAsync();
            _ = BuildCurrentSemanticModel();
            Editor.TextArea.TextView.Redraw();
        }
        catch (OperationCanceledException)
        {
            // El cambio de conexión/base reemplaza el contexto; no es un error del editor.
        }
        catch
        {
            // La ejecución normal y el explorador mostrarán el error de conexión cuando
            // corresponda. El editor conserva sus funciones locales mientras tanto.
        }
    }

    private void RequestLoadConnections()
    {
        if (_connectionsRequested)
            return;

        if (DataContext is SqlEditorViewModel viewModel)
        {
            _connectionsRequested = true;
            _ = viewModel.LoadConnectionsCommand.ExecuteAsync(null);
        }
    }

    private void OnEditorPreviewLostKeyboardFocus(object? sender, KeyboardFocusChangedEventArgs e)
    {
        if (DataContext is SqlEditorViewModel viewModel)
            viewModel.SelectedSqlText = Editor.SelectedText;
    }

    private void OnEditorSelectionChanged(object? sender, EventArgs e)
    {
        if (DataContext is SqlEditorViewModel viewModel)
        {
            viewModel.SelectedSqlText = Editor.SelectedText;
            viewModel.SelectedSqlStartOffset = Editor.TextArea.Selection.IsEmpty
                ? Editor.CaretOffset
                : Editor.SelectionStart;
        }

        if (Editor.TextArea.Selection.IsEmpty)
        {
            HideSelectionActions();
            return;
        }

        // Mientras se arrastra, no mover la barra debajo del puntero. Se presenta al
        // soltar el botón; las selecciones realizadas con teclado se muestran aquí.
        if (Mouse.LeftButton != MouseButtonState.Pressed)
            ShowSelectionActions();
    }

    private void OnEditorPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || Editor.TextArea.Selection.IsEmpty)
            return;

        var pointerPosition = e.GetPosition(Editor);
        // Background garantiza que AvalonEdit termine de establecer el rango antes de
        // medir y mostrar la barra, incluso cuando el propio editor marca MouseUp handled.
        _ = Dispatcher.BeginInvoke(
            new Action(() => ShowSelectionActions(pointerPosition)),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    private void ShowSelectionActions(Point? pointerPosition = null)
    {
        if (Editor.TextArea.Selection.IsEmpty)
        {
            HideSelectionActions();
            return;
        }

        var anchor = pointerPosition ?? GetSelectionCaretPosition();

        // El ancho conocido de la barra es compacto; limitarla al viewport evita que
        // quede cortada al seleccionar texto junto al borde derecho o inferior.
        const double toolbarWidth = 145;
        const double toolbarHeight = 38;
        const double gap = 8;
        var availableWidth = Math.Max(toolbarWidth + 8, Editor.ActualWidth);
        var availableHeight = Math.Max(toolbarHeight + 8, Editor.ActualHeight);
        var left = anchor.X + gap;
        if (left + toolbarWidth > availableWidth - 4)
            left = anchor.X - toolbarWidth - gap;
        var top = anchor.Y + gap;
        if (top + toolbarHeight > availableHeight - 4)
            top = anchor.Y - toolbarHeight - gap;

        Canvas.SetLeft(SelectionActionsBar, Math.Max(4, Math.Min(left, availableWidth - toolbarWidth - 4)));
        Canvas.SetTop(SelectionActionsBar, Math.Max(4, Math.Min(top, availableHeight - toolbarHeight - 4)));
        SelectionActionsBar.Visibility = Visibility.Visible;
    }

    private Point GetSelectionCaretPosition()
    {
        try
        {
            var textView = Editor.TextArea.TextView;
            var position = textView.GetVisualPosition(
                new TextViewPosition(Editor.TextArea.Caret.Location),
                VisualYPosition.LineBottom);
            return textView.TranslatePoint(position, Editor);
        }
        catch (InvalidOperationException)
        {
            // Antes del primer render todavía no hay VisualLines; mantener una posición
            // segura permite que la selección programática también muestre la acción.
            return new Point(Math.Max(8, Editor.TextArea.Caret.VisualColumn * 7), 24);
        }
    }

    private void HideSelectionActions() => SelectionActionsBar.Visibility = Visibility.Collapsed;

    private void OnSendSelectionToAssistantClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(Editor.SelectedText))
            return;

        if (DataContext is SqlEditorViewModel viewModel)
        {
            viewModel.SelectedSqlText = Editor.SelectedText;
            viewModel.SelectedSqlStartOffset = Editor.SelectionStart;
        }

        HideSelectionActions();
        RaiseEvent(new RoutedEventArgs(SendSelectionToAssistantRequestedEvent, this));
    }

    private void OnSelectionCommentClick(object sender, RoutedEventArgs e)
    {
        HideSelectionActions();
        ToggleLineComments(uncomment: false);
        HideSelectionActions();
        Editor.Focus();
    }

    private void OnSelectionExecuteClick(object sender, RoutedEventArgs e)
    {
        HideSelectionActions();
        OnCmExecuteSelection(sender, e);
        Editor.Focus();
    }

    private void OnSelectionCopyClick(object sender, RoutedEventArgs e)
    {
        ApplicationCommands.Copy.Execute(null, Editor.TextArea);
        HideSelectionActions();
        Editor.Focus();
    }

    private void OnTextChanged(object? sender, EventArgs e)
    {
        // Invalida cualquier resolución de metadatos iniciada con una versión anterior
        // del documento. Una respuesta tardía nunca debe abrir un popup fuera de contexto.
        _completionRequestVersion++;
        var refreshVersion = ++_textRefreshVersion;

        // Al insertar una respuesta del asistente AvalonEdit recibe el documento completo en
        // un único cambio. Calcular plegados, outline y recoloreado dentro de ese evento
        // bloqueaba el formulario. La escritura normal conserva su comportamiento actual.
        if (AvalonEditBehavior.GetIsApplyingBoundText(Editor))
        {
            CloseCompletionWindow();
            _ = RefreshAfterBulkTextLoadAsync(Editor.Text, refreshVersion);
            return;
        }

        UpdateFoldings();
        if (OutlinePanel.Visibility == Visibility.Visible)
            RefreshOutline();

        // El resaltado de alias es semántico (depende del FROM/JOIN): al editar,
        // forzamos el recoloreado de toda el área visible para que los alias se
        // actualicen también en líneas distintas a la editada.
        if (_aliasHighlighter is not null)
            Editor.TextArea.TextView.Redraw();

        if (SearchBar.Visibility == Visibility.Visible)
        {
            _currentResultIndex = -1;
            UpdateSearchResults();
        }

        var caret = Editor.CaretOffset;
        if (caret < 1) return;

        var lastChar = Editor.Document.GetCharAt(caret - 1);

        // Espacio, nueva línea y retorno de carro: nunca disparan autocompletado.
        // Además, si el flag _suppressAutoTrigger quedó activo de una aceptación
        // anterior (p. ej. Enter que aceptó una sugerencia), lo limpiamos aquí
        // para que la próxima tecla en la nueva línea ya pueda disparar
        // sugerencias.  Complete() siempre inserta texto identificador (nunca
        // termina en whitespace), así que esto no interfiere con el suppress.
        if (lastChar is ' ' or '\n' or '\r')
        {
            CloseCompletionWindow();
            _suppressAutoTrigger = false;
            return;
        }

        // Ignorar el TextChanged que dispara Complete() al aceptar una sugerencia.
        if (_suppressAutoTrigger)
            return;

        // Punto → completar columnas de la tabla/alias inmediatamente
        if (lastChar == '.')
        {
            // La ventana abierta pertenece al identificador anterior. Si se reutiliza,
            // AvalonEdit intenta filtrar "alias." dentro de aquella lista y deja una
            // franja vacía. El punto siempre inicia un contexto de miembros nuevo.
            CloseCompletionWindow();
            ShowCompletion();
            return;
        }

        // Si la ventana ya está abierta AvalonEdit filtra solo. Después de que su
        // CollectionView se actualice, cerramos el popup si no quedó ningún elemento.
        if (_completionWindow is not null)
        {
            ScheduleCloseEmptyCompletion(_completionWindow);
            return;
        }

        // Auto-disparar al escribir el 2.º carácter de un identificador
        if (IsIdentifierChar(lastChar))
        {
            var pos = caret;
            var prefixLen = 0;
            while (pos > 0 && IsIdentifierChar(Editor.Document.GetCharAt(pos - 1)))
            { prefixLen++; pos--; }

            if (prefixLen >= 2 || (pos > 0 && Editor.Document.GetCharAt(pos - 1) == '.'))
                ShowCompletion();
        }
    }

    private void UpdateFoldings()
    {
        _foldingManager?.UpdateFoldings(SqlFoldingStrategy.BuildFoldings(Editor.Document), -1);
    }

    private async Task RefreshAfterBulkTextLoadAsync(string snapshot, long refreshVersion)
    {
        NewFolding[] foldings;
        try
        {
            foldings = await Task.Run(() =>
                SqlFoldingStrategy.BuildFoldings(new TextDocument(snapshot)));
        }
        catch
        {
            // El contenido ya está cargado; un fallo secundario de presentación no debe
            // impedir editarlo ni ejecutar la consulta.
            return;
        }

        if (refreshVersion != _textRefreshVersion || !IsLoaded)
            return;

        _foldingManager?.UpdateFoldings(foldings, -1);
        Editor.TextArea.TextView.Redraw();
        if (OutlinePanel.Visibility == Visibility.Visible)
            RefreshOutline();
    }

    private void OnEditorPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape && SelectionActionsBar.Visibility == Visibility.Visible)
        {
            HideSelectionActions();
            e.Handled = true;
            return;
        }

        if (key == Key.Enter && modifiers == ModifierKeys.Alt)
        {
            _ = ShowQuickFixesAsync();
            e.Handled = true;
            return;
        }

        switch (key)
        {
            case Key.Up when modifiers == (ModifierKeys.Control | ModifierKeys.Alt):
                e.Handled = _multiCaret?.AddAdjacent(below: false) == true;
                break;

            case Key.Down when modifiers == (ModifierKeys.Control | ModifierKeys.Alt):
                e.Handled = _multiCaret?.AddAdjacent(below: true) == true;
                break;

            case Key.Back when modifiers == ModifierKeys.None:
                e.Handled = _multiCaret?.Delete(backwards: true) == true;
                break;

            case Key.Delete when modifiers == ModifierKeys.None:
                e.Handled = _multiCaret?.Delete(backwards: false) == true;
                break;

            case Key.Return when modifiers == ModifierKeys.None && _multiCaret?.Count > 1:
                e.Handled = _multiCaret.Insert(Environment.NewLine);
                break;

            case Key.Left when modifiers == ModifierKeys.Alt:
                NavigateHistoryBack();
                e.Handled = true;
                break;

            case Key.Right when modifiers == ModifierKeys.Alt:
                NavigateHistoryForward();
                e.Handled = true;
                break;

            case Key.G when modifiers == ModifierKeys.Control:
                GoToLine();
                e.Handled = true;
                break;

            case Key.F12 when modifiers == ModifierKeys.Control:
                ToggleOutline(focusSearch: true);
                e.Handled = true;
                break;

            case Key.O when modifiers == (ModifierKeys.Control | ModifierKeys.Shift):
                ToggleOutline(focusSearch: true, forceOpen: true);
                e.Handled = true;
                break;

            case Key.F12 when modifiers == ModifierKeys.None:
                _ = GoToDefinitionAsync();
                e.Handled = true;
                break;

            case Key.F7 when modifiers == ModifierKeys.Alt:
                OnCmFindUsages(this, new RoutedEventArgs());
                e.Handled = true;
                break;

            case Key.F6 when modifiers == ModifierKeys.Shift:
                OnCmRenameSymbol(this, new RoutedEventArgs());
                e.Handled = true;
                break;

            case Key.F5:
                if (DataContext is SqlEditorViewModel executeViewModel)
                {
                    executeViewModel.SelectedSqlText = Editor.SelectedText;
                    _ = executeViewModel.ExecuteCommand.ExecuteAsync(null);
                }
                e.Handled = true;
                break;

            case Key.Space when modifiers == ModifierKeys.Control:
                // Ctrl+Espacio abre manualmente. Si ya hay ventana, la cierra primero
                // para que ShowCompletion() pueda abrir una nueva con el prefijo actual.
                if (_completionWindow is not null)
                    CloseCompletionWindow();
                ShowCompletion();
                e.Handled = true;
                break;

            // Espacio sin modificadores: cierra la ventana y deja que el espacio se
            // inserte normalmente. El autocompletado no debe reactivarse por el espacio.
            case Key.Space when modifiers == ModifierKeys.None:
                if (_completionWindow is not null)
                {
                    CloseCompletionWindow();
                    SuppressAutoTriggerNext();
                }
                break; // no marcar Handled: el espacio debe insertarse en el editor

            // Enter sin ventana abierta → nueva línea normal. AvalonEdit ya maneja
            // Enter cuando la ventana está abierta (acepta la sugerencia).
            // PreviewKeyDown (tunneling) se dispara ANTES de que el CompletionWindow
            // procese la tecla, así que activamos el suppress aquí para que el
            // TextChanged de Complete() no reabra inmediatamente otra ventana.
            case Key.Return when modifiers == ModifierKeys.None:
                if (_completionWindow is not null)
                    SuppressAutoTriggerNext();
                else
                    _suppressAutoTrigger = false;
                break; // no marcar Handled: AvalonEdit lo gestiona

            // Escape: cierra barra de búsqueda si está visible; si no, cierra el
            // autocompletado. AvalonEdit también cierra la ventana con Escape, pero
            // capturarlo aquí nos permite controlar el orden.
            case Key.Escape:
                if (_multiCaret?.Count > 1)
                {
                    _multiCaret.Clear();
                    e.Handled = true;
                }
                else if (SearchBar.Visibility == Visibility.Visible)
                {
                    CloseSearchBar();
                    e.Handled = true;
                }
                else if (_completionWindow is not null)
                {
                    CloseCompletionWindow();
                    e.Handled = true;
                }
                break;

            case Key.F when modifiers == (ModifierKeys.Control | ModifierKeys.Shift):
                if (DataContext is SqlEditorViewModel viewModel)
                    viewModel.FormatCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.F when modifiers == ModifierKeys.Control:
                OpenSearchBar();
                e.Handled = true;
                break;

            case Key.Tab when modifiers == ModifierKeys.None:
                // Tab: primero intentar expandir snippet; si no hay snippet y la
                // ventana de autocompletado está abierta, AvalonEdit usará Tab para
                // aceptar la sugerencia (comportamiento por defecto del CompletionWindow).
                if (_completionWindow is not null)
                {
                    if (TryExpandSnippet())
                        e.Handled = true;
                    else
                        SuppressAutoTriggerNext();
                }
                else if (TryExpandSnippet())
                    e.Handled = true;
                break;

            case Key.F2 when modifiers == ModifierKeys.Control:
                _bookmarkMargin.Toggle(Editor.TextArea.Caret.Line);
                e.Handled = true;
                break;

            case Key.F2 when modifiers == ModifierKeys.None:
                e.Handled = _bookmarkMargin.MoveToBookmark(Editor.TextArea, forward: true);
                break;

            case Key.F2 when modifiers == ModifierKeys.Shift:
                e.Handled = _bookmarkMargin.MoveToBookmark(Editor.TextArea, forward: false);
                break;
        }
    }

    // ── Búsqueda ──────────────────────────────────────────────────────────

    private void OpenSearchBar()
    {
        SearchBar.Visibility = Visibility.Visible;
        if (!string.IsNullOrEmpty(Editor.SelectedText))
            SearchBox.Text = Editor.SelectedText;
        UpdateSearchResults();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input,
            new Action(() => { SearchBox.Focus(); SearchBox.SelectAll(); }));
    }

    private void CloseSearchBar()
    {
        SearchBar.Visibility = Visibility.Collapsed;
        _searchResults.Clear();
        _currentResultIndex = -1;
        SearchMatchCount.Text = "";
        Editor.Focus();
    }

    private void OnSearchBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        _currentResultIndex = -1;
        UpdateSearchResults();
    }

    private void OnSearchBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            NavigateSearch(forward: e.KeyboardDevice.Modifiers != ModifierKeys.Shift);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CloseSearchBar();
            e.Handled = true;
        }
    }

    private void OnSearchOptionToggled(object sender, RoutedEventArgs e)
    {
        _currentResultIndex = -1;
        UpdateSearchResults();
    }

    private void UpdateSearchResults()
    {
        _searchResults.Clear();
        var pattern = SearchBox.Text;

        if (string.IsNullOrEmpty(pattern))
        {
            SearchMatchCount.Text = "";
            return;
        }

        try
        {
            var opts = (SearchMatchCase.IsChecked == true ? RegexOptions.None : RegexOptions.IgnoreCase)
                       | RegexOptions.Multiline;
            var regexPattern = SearchUseRegex.IsChecked == true
                ? pattern
                : SearchWholeWords.IsChecked == true
                    ? $@"\b{Regex.Escape(pattern)}\b"
                    : Regex.Escape(pattern);

            var regex = new Regex(regexPattern, opts);
            var text = Editor.Document.GetText(0, Editor.Document.TextLength);
            _searchResults = regex.Matches(text).Select(m => (m.Index, m.Length)).ToList();

            SearchMatchCount.Text = _searchResults.Count == 0
                ? "Sin resultados"
                : $"{_searchResults.Count} resultado{(_searchResults.Count == 1 ? "" : "s")}";
        }
        catch
        {
            SearchMatchCount.Text = SearchUseRegex.IsChecked == true ? "Patrón inválido" : "";
        }
    }

    private void NavigateSearch(bool forward)
    {
        if (_searchResults.Count == 0)
            return;

        if (_currentResultIndex < 0)
        {
            var caretOffset = Editor.CaretOffset;
            _currentResultIndex = _searchResults.FindIndex(r => r.Offset >= caretOffset);
            if (_currentResultIndex < 0)
                _currentResultIndex = forward ? 0 : _searchResults.Count - 1;
            else if (!forward)
                _currentResultIndex = Math.Max(0, _currentResultIndex - 1);
        }
        else
        {
            _currentResultIndex = forward
                ? (_currentResultIndex + 1) % _searchResults.Count
                : (_currentResultIndex - 1 + _searchResults.Count) % _searchResults.Count;
        }

        var (offset, length) = _searchResults[_currentResultIndex];
        NavigateTo(offset, length);

        SearchMatchCount.Text = $"{_currentResultIndex + 1} / {_searchResults.Count}";
    }

    // ── Autocompletado ────────────────────────────────────────────────────

    private void SuppressAutoTriggerNext()
    {
        _suppressAutoTrigger = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input,
            new Action(() => _suppressAutoTrigger = false));
    }

    private void ApplyThemeToCompletionWindow(CompletionWindow window)
    {
        var bg = TryFindResource("CompletionBackgroundBrush") as Brush
                       ?? new SolidColorBrush(Color.FromRgb(0x1E, 0x20, 0x20));
        var fg = TryFindResource("CompletionForegroundBrush") as Brush
                       ?? new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD4));
        var border = TryFindResource("CompletionBorderBrush") as Brush
                       ?? new SolidColorBrush(Color.FromRgb(0x43, 0x47, 0x52));

        window.Background = bg;
        window.Foreground = fg;
        window.BorderBrush = border;
        window.BorderThickness = new Thickness(1);
        window.MinWidth = 280;

        var list = window.CompletionList;
        list.Background = bg;
        list.Foreground = fg;

        var listBox = list.ListBox;
        listBox.Background = bg;
        listBox.Foreground = fg;
        listBox.BorderThickness = new Thickness(0);
        listBox.Padding = new Thickness(0, 2, 0, 2);
        listBox.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        if (TryFindResource("SqlCompletionListItemStyle") is Style itemStyle)
            listBox.ItemContainerStyle = itemStyle;
    }

    private void CloseCompletionWindow()
    {
        var window = _completionWindow;
        if (window is null)
            return;

        // Se limpia antes de Close para permitir que Ctrl+Espacio o un punto abran una
        // ventana nueva inmediatamente. El Closed tardío de la anterior no podrá borrarla.
        _completionWindow = null;
        if (ReferenceEquals(_completionLoadingWindow, window))
            _completionLoadingWindow = null;
        if (ReferenceEquals(_completionFilterSession?.Window, window))
        {
            _completionFilterSession.Dispose();
            _completionFilterSession = null;
        }
        window.Close();
    }

    private void ScheduleCloseEmptyCompletion(CompletionWindow window)
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
            new Action(() =>
            {
                if (!ReferenceEquals(_completionWindow, window) ||
                    ReferenceEquals(_completionLoadingWindow, window))
                    return;

                if (window.CompletionList.ListBox.Items.Count == 0)
                    CloseCompletionWindow();
            }));
    }

    private async void ShowCompletion()
    {
        if (_completionWindow is not null)
            return;

        var requestVersion = ++_completionRequestVersion;

        if (DataContext is not SqlEditorViewModel viewModel || viewModel.Catalog is null)
            return;

        var caret = Editor.CaretOffset;
        if (caret < 0 || caret > Editor.Document.TextLength)
            return;

        var docSnapshot = Editor.Document.Text;
        // Usamos el overload que analiza la SENTENCIA COMPLETA (no solo hacia atrás)
        // para que un alias definido después del caret (p. ej. en el FROM) se
        // resuelva al escribir "alias." en el SELECT.
        var context = SqlCompletionProvider.Analyze(
            docSnapshot,
            caret,
            viewModel.Catalog,
            viewModel.GetCachedTableDetails(),
            viewModel.SemanticSearchPath);

        // ── Acceso calificado ────────────────────────────────────────────────────
        // esquema.          → tablas/vistas/rutinas del esquema
        // alias.            → columnas de la relación visible
        // esquema.tabla.    → columnas de la relación cualificada
        List<SqlCompletionData>? dotMembers = null;
        if (context.Clause == SqlClause.DotMember && context.MemberOwner is not null)
        {
            if (context.QualifierKind == SqlCompletionQualifierKind.Schema)
            {
                dotMembers = SqlCompletionProvider.SchemaObjectSuggestions(
                    context, viewModel.Catalog).ToList();
            }
            else
            {
                var table = await ResolveOwnerTableAsync(viewModel, context, context.MemberOwner, caret);
                IReadOnlyList<string>? projectedColumns = null;
                var semanticRelation = context.SemanticModel?.ResolveVisibleRelation(
                    caret,
                    context.MemberOwner,
                    context.MemberOwnerQuoted);
                if (semanticRelation is { Cte: not null } or { DerivedScope: not null })
                    projectedColumns = semanticRelation.Columns.Select(column => column.Name).ToList();
                else
                    context.DerivedColumns.TryGetValue(context.MemberOwner, out projectedColumns);
                dotMembers = SqlCompletionProvider.MemberSuggestions(
                    table,
                    viewModel.Catalog,
                    projectedColumns,
                    includeFallbackFunctions:
                        context.QualifierKind == SqlCompletionQualifierKind.Unresolved).ToList();
            }
        }

        // Re-comprobar tras el await: el usuario pudo editar el documento, mover el
        // caret o abrir otra ventana. En cualquiera de esos casos este resultado es viejo.
        if (_completionWindow is not null || requestVersion != _completionRequestVersion ||
            Editor.CaretOffset != caret)
            return;

        // Actualizar posición por si el usuario siguió escribiendo durante el await
        caret = Editor.CaretOffset;

        // ── Elegir sugerencias base ───────────────────────────────────────────────
        var suggestions = context.Clause == SqlClause.DotMember
            ? dotMembers ?? []
            : SqlCompletionProvider.ObjectSuggestions(context, viewModel.Catalog).ToList();

        if (suggestions.Count == 0)
            return;

        // ── Deduplicar y ordenar ─────────────────────────────────────────────────
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prefix = GetPrefixAt(caret);

        var ordered = suggestions
            .Where(s => seen.Add(s.Text))
            .OrderByDescending(s => GetMatchScore(s.Text, prefix))
            .ThenByDescending(s => s.Priority)
            .ThenBy(s => s.Text, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ordered.Count == 0)
            return;

        var enrichmentTables = context.Clause is SqlClause.Select or SqlClause.Where or SqlClause.Join
            ? SqlCompletionProvider.ResolveFromTables(context, viewModel.Catalog).ToList()
            : [];

        // ── Calcular inicio del prefijo para reemplazar al completar ─────────────
        // Se calcula AQUÍ, tras todos los awaits, para que sea siempre exacto
        // independientemente de lo que haya escrito el usuario mientras esperábamos.
        // StartOffset le dice a AvalonEdit "borra desde aquí hasta el caret al insertar",
        // lo que garantiza que SEL→SELECT no deje "SELSELECT".
        var wordStart = caret;
        var docText = Editor.Document.Text;
        while (wordStart > 0 && IsIdentifierChar(docText[wordStart - 1]))
            wordStart--;

        // ── Abrir ventana con las sugerencias base ───────────────────────────────
        var window = new CompletionWindow(Editor.TextArea)
        {
            StartOffset = wordStart,
            // false → la ventana permanece abierta aunque el usuario borre el prefijo
            // completo y vuelva a escribir desde cero sin salir del identificador.
            CloseWhenCaretAtBeginning = false,
            MinWidth = 300
        };
        _completionWindow = window;
        if (enrichmentTables.Count > 0)
            _completionLoadingWindow = window;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_completionWindow, window))
                _completionWindow = null;
            if (ReferenceEquals(_completionLoadingWindow, window))
                _completionLoadingWindow = null;
            if (ReferenceEquals(_completionFilterSession?.Window, window))
            {
                _completionFilterSession.Dispose();
                _completionFilterSession = null;
            }
        };

        // PreviewMouseDoubleClick (tunneling) se dispara ANTES de
        // CompletionList.OnMouseDoubleClick → RequestInsertion, así que el
        // flag queda activo antes de que Complete() modifique el documento.
        window.CompletionList.ListBox.PreviewMouseDoubleClick
            += (_, _) => SuppressAutoTriggerNext();

        ApplyThemeToCompletionWindow(window);
        var stableFilter = new StableCompletionFilterSession(window);
        _completionFilterSession = stableFilter;

        foreach (var s in ordered)
            window.CompletionList.CompletionData.Add(s);

        window.Show();
        stableFilter.Refresh();
        ScheduleCloseEmptyCompletion(window);

        // ── Select/Where: agregar columnas de las tablas FROM en segundo plano ───
        try
        {
            foreach (var fromTable in enrichmentTables)
            {
                if (!ReferenceEquals(_completionWindow, window)) return;

                var detail = await viewModel.GetTableDetailAsync(fromTable.Schema, fromTable.Name);
                if (detail is null || !ReferenceEquals(_completionWindow, window)) continue;

                if (context.Clause == SqlClause.Join)
                {
                    var sourceAlias = context.Aliases.FirstOrDefault(pair =>
                    {
                        var resolved = SqlCompletionProvider.ResolveTable(viewModel.Catalog, pair.Value);
                        return resolved is not null &&
                               resolved.Schema.Equals(fromTable.Schema, StringComparison.OrdinalIgnoreCase) &&
                               resolved.Name.Equals(fromTable.Name, StringComparison.OrdinalIgnoreCase);
                    }).Key;
                    sourceAlias = string.IsNullOrWhiteSpace(sourceAlias) ? fromTable.Name : sourceAlias;
                    foreach (var relationship in SqlCompletionProvider.RelationshipSuggestions(detail, sourceAlias))
                        if (seen.Add(relationship.Text))
                            window.CompletionList.CompletionData.Add(relationship);
                    stableFilter.Refresh();
                    continue;
                }

                foreach (var col in SqlCompletionProvider.ColumnSuggestions(detail))
                    if (seen.Add(col.Text))
                        window.CompletionList.CompletionData.Add(col);
                stableFilter.Refresh();
            }
        }
        finally
        {
            if (ReferenceEquals(_completionLoadingWindow, window))
                _completionLoadingWindow = null;
            if (ReferenceEquals(_completionWindow, window))
            {
                stableFilter.Refresh();
                ScheduleCloseEmptyCompletion(window);
            }
        }
    }

    private void OnEditorPreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.Text) && _multiCaret?.Insert(e.Text) == true)
            e.Handled = true;
    }

    private void OnEditorPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            HideSelectionActions();

        if (Keyboard.Modifiers != (ModifierKeys.Control | ModifierKeys.Alt) || _multiCaret is null)
            return;
        var position = Editor.TextArea.TextView.GetPosition(e.GetPosition(Editor.TextArea.TextView));
        if (position is null) return;
        _multiCaret.AddAt(Editor.Document.GetOffset(position.Value.Location));
        e.Handled = true;
        Editor.Focus();
    }

    // Calcula la afinidad del texto con el prefijo: 3 = exacto, 2 = empieza con, 1 = contiene, 0 = ninguno
    private static int GetMatchScore(string text, string prefix)
    {
        if (prefix.Length == 0) return 0;
        if (text.Equals(prefix, StringComparison.OrdinalIgnoreCase)) return 3;
        if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return 2;
        if (text.Contains(prefix, StringComparison.OrdinalIgnoreCase)) return 1;
        return 0;
    }

    private string GetPrefixAt(int caretOffset)
    {
        var pos = caretOffset;
        var doc = Editor.Document.Text;
        while (pos > 0 && IsIdentifierChar(doc[pos - 1]))
            pos--;
        return doc[pos..caretOffset];
    }

    private static async Task<DatabaseTable?> ResolveOwnerTableAsync(
        SqlEditorViewModel viewModel, CompletionContext context, string owner, int caretOffset)
    {
        if (viewModel.Catalog is null)
            return null;

        // En esquema.tabla. el owner histórico contiene solamente "tabla". Resolver
        // primero la ruta completa evita confundirla con una tabla homónima de otro
        // esquema o con un alias visible.
        var qualified = SqlCompletionProvider.ResolveQualifiedRelation(viewModel.Catalog, context);
        if (qualified is not null)
            return await viewModel.GetSemanticRelationDetailAsync(
                qualified.Value.Schema, qualified.Value.Name);

        var semanticRelation = context.SemanticModel?.ResolveVisibleRelation(
            caretOffset,
            owner,
            context.MemberOwnerQuoted);
        if (semanticRelation?.Table is not null)
            return await viewModel.GetTableDetailAsync(semanticRelation.Table.Schema, semanticRelation.Table.Name);

        var reference = context.Aliases.TryGetValue(owner, out var aliased) ? aliased : owner;
        var tableInfo = SqlCompletionProvider.ResolveTable(viewModel.Catalog, reference);
        return tableInfo is null ? null : await viewModel.GetTableDetailAsync(tableInfo.Schema, tableInfo.Name);
    }

    // ── Tooltip de hover ──────────────────────────────────────────────────

    private async void OnTextViewMouseHover(object sender, MouseEventArgs e)
    {
        var textView = Editor.TextArea.TextView;
        var position = textView.GetPosition(e.GetPosition(textView));
        if (position is null)
            return;

        var offset = Editor.Document.GetOffset(position.Value.Location);

        // Prioridad 1: tooltip de diagnóstico (squiggle) bajo el cursor.
        if (TryShowDiagnosticToolTip(textView, offset))
        {
            e.Handled = true;
            return;
        }

        if (DataContext is not SqlEditorViewModel viewModel || viewModel.Catalog is null)
            return;

        var word = GetWordAt(offset);
        if (string.IsNullOrEmpty(word))
            return;

        var text = await BuildToolTipAsync(viewModel, offset, word);
        if (text is null)
            return;

        // Posicionar el tooltip justo debajo del inicio del identificador hoverado,
        // no en la posición del cursor del ratón.
        var wordStart = offset;
        while (wordStart > 0 && IsIdentifierChar(Editor.Document.GetCharAt(wordStart - 1)))
            wordStart--;

        var visualPos = textView.GetVisualPosition(
            new TextViewPosition(Editor.Document.GetLocation(wordStart)),
            VisualYPosition.LineBottom);

        EnsureToolTip();
        _toolTip!.Placement = PlacementMode.Relative;
        _toolTip.PlacementTarget = textView;
        _toolTip.HorizontalOffset = visualPos.X;
        _toolTip.VerticalOffset = visualPos.Y;
        _toolTip.Content = text;
        _toolTip.IsOpen = true;
        e.Handled = true;
    }

    // ── Tooltip de diagnósticos ──────────────────────────────────────────

    // Crea (una sola vez) el ToolTip y lo vincula al tema MaterialDesign mediante
    // DynamicResource: fondo, texto y borde se adaptan al alternar claro/oscuro.
    private ToolTip EnsureToolTip()
    {
        if (_toolTip is null)
        {
            _toolTip = new ToolTip
            {
                Padding = new Thickness(8),
                Placement = PlacementMode.Relative
            };
            _toolTip.SetResourceReference(BackgroundProperty, "MaterialDesignCardBackground");
            _toolTip.SetResourceReference(ForegroundProperty, "MaterialDesignBody");
            _toolTip.SetResourceReference(BorderBrushProperty, "MaterialDesignDivider");
        }
        return _toolTip;
    }

    private bool TryShowDiagnosticToolTip(TextView textView, int offset)
    {
        if (_diagnostics is null)
            return false;

        var diagnostics = _diagnostics.Manager.GetDiagnostics();
        if (diagnostics is null || diagnostics.Count == 0)
            return false;

        // Diagnóstico más severo que cubre el offset hoverado.
        Diagnostic? found = null;
        foreach (var d in diagnostics)
        {
            if (offset < d.StartOffset || offset >= d.EndOffset) continue;
            if (found is null || d.Severity < found.Severity) found = d;
        }
        if (found is null)
            return false;

        var spanStart = found.StartOffset;
        var visualPos = textView.GetVisualPosition(
            new TextViewPosition(Editor.Document.GetLocation(spanStart)),
            VisualYPosition.LineBottom);

        EnsureToolTip();
        _toolTip!.Placement = PlacementMode.Relative;
        _toolTip.PlacementTarget = textView;
        _toolTip.HorizontalOffset = visualPos.X;
        _toolTip.VerticalOffset = visualPos.Y;
        _toolTip.Content = BuildDiagnosticPanel(found);
        _toolTip.IsOpen = true;
        return true;
    }

    private FrameworkElement BuildDiagnosticPanel(Diagnostic d)
    {
        var color = SqlDiagnosticsVisuals.SeverityColor(d.Severity);
        var descriptor = SqlDiagnosticCatalog.Find(d.Code);

        var badge = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(color),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
            Child = new TextBlock
            {
                Text = SqlDiagnosticsVisuals.Glyph(d.Severity),
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        var text = new StackPanel { Orientation = Orientation.Vertical, MaxWidth = 480 };

        // ── Título (Título del catálogo o etiqueta de severidad) + código ──
        // Color de severidad: informativo e intencionalmente independiente del tema.
        var title = new TextBlock
        {
            Text = (descriptor?.Title ?? SqlDiagnosticsVisuals.Label(d.Severity))
                   + (string.IsNullOrEmpty(d.Code) ? "" : $"   ·   {d.Code}"),
            Foreground = new SolidColorBrush(color),
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        text.Children.Add(title);

        // ── Mensaje corto (instancia) ──
        var message = new TextBlock
        {
            Text = d.Message,
            FontWeight = FontWeights.Medium,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        message.SetResourceReference(TextBlock.ForegroundProperty, "MaterialDesignBody");
        text.Children.Add(message);

        // ── Descripción detallada (del catálogo) ──
        if (descriptor is not null && !string.IsNullOrWhiteSpace(descriptor.Description))
        {
            var desc = new TextBlock
            {
                Text = descriptor.Description,
                Opacity = 0.78,
                FontSize = 11,
                Margin = new Thickness(0, 4, 0, 0),
                TextWrapping = TextWrapping.Wrap
            };
            desc.SetResourceReference(TextBlock.ForegroundProperty, "MaterialDesignBody");
            text.Children.Add(desc);
        }

        // ── Posición línea/columna ──
        var loc = Editor.Document.GetLocation(d.StartOffset);
        var location = new TextBlock
        {
            Text = $"Línea {loc.Line}   ·   Columna {loc.Column}",
            Opacity = 0.6,
            FontSize = 11,
            Margin = new Thickness(0, 6, 0, 0)
        };
        location.SetResourceReference(TextBlock.ForegroundProperty, "MaterialDesignBody");
        text.Children.Add(location);

        // ── Quick fixes sugeridos ──
        var fixes = SqlDiagnosticCatalog.QuickFixesFor(d.Code);
        if (fixes.Count > 0)
        {
            var fixesPanel = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 6, 0, 0) };
            var header = new TextBlock
            {
                Text = "Correcciones sugeridas",
                Opacity = 0.6,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold
            };
            header.SetResourceReference(TextBlock.ForegroundProperty, "MaterialDesignBody");
            fixesPanel.Children.Add(header);

            foreach (var fix in fixes)
            {
                var item = new TextBlock
                {
                    Text = "💡  " + fix.Title + (string.IsNullOrWhiteSpace(fix.Description) ? "" : $" — {fix.Description}"),
                    FontSize = 11,
                    Margin = new Thickness(12, 2, 0, 0),
                    TextWrapping = TextWrapping.Wrap
                };
                item.SetResourceReference(TextBlock.ForegroundProperty, "MaterialDesignBody");
                fixesPanel.Children.Add(item);
            }
            text.Children.Add(fixesPanel);
        }

        var executableHint = new TextBlock
        {
            Text = "Alt+Enter   Mostrar y aplicar correcciones",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 8, 0, 0),
            Opacity = 0.88
        };
        executableHint.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryHueMidBrush");
        text.Children.Add(executableHint);

        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { badge, new System.Windows.Controls.Border { Padding = new Thickness(8, 0, 0, 0), Child = text } }
        };
    }

    private void OnTextViewMouseHoverStopped(object sender, MouseEventArgs e)
    {
        if (_toolTip is not null)
            _toolTip.IsOpen = false;
    }

    private async Task<string?> BuildToolTipAsync(SqlEditorViewModel viewModel, int offset, string word)
    {
        // Una referencia de columna se resuelve contra el AST y conserva la tabla
        // incluso dentro de CTE, JOIN y subconsultas correlacionadas.
        var relation = BuildCurrentSemanticModel()?.ResolveRelationAtOffset(offset);
        if (relation?.Table is not null && !relation.Syntax.NameParts.Any(part => part.Span.Contains(offset)))
        {
            var detail = await viewModel.GetTableDetailAsync(relation.Table.Schema, relation.Table.Name);
            var column = detail?.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, word, StringComparison.OrdinalIgnoreCase));
            if (column is not null)
                return $"{column.DataType}{(column.IsPrimaryKey ? "  ·  PK" : "")}{(column.IsNullable ? "  ·  NULL" : "  ·  NOT NULL")}{(string.IsNullOrWhiteSpace(column.Comment) ? "" : $"  ·  {column.Comment}")}";
        }

        if (!TryResolveReferencedObjectAtOffset(offset, out var resolved))
            return null;

        switch (resolved.Kind)
        {
            case ReferencedObjectKind.Table:
            {
                var detail = await viewModel.GetTableDetailAsync(resolved.Schema, resolved.Name);
                if (detail is null) return $"Tabla  {resolved.Schema}.{resolved.Name}";
                var columns = string.Join("\n", detail.Columns.Take(20).Select(c =>
                    $"  {c.Name}  {c.DataType}{(c.IsPrimaryKey ? "  [PK]" : "")}"));
                return $"Tabla  {resolved.Schema}.{resolved.Name}\n{columns}";
            }
            case ReferencedObjectKind.View:
                return $"Vista  {resolved.Schema}.{resolved.Name}";
            case ReferencedObjectKind.Function:
            {
                var function = viewModel.Catalog?.Functions.FirstOrDefault(item =>
                    string.Equals(item.Schema, resolved.Schema, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(item.Name, resolved.Name, StringComparison.OrdinalIgnoreCase));
                return function is null
                    ? $"Función  {resolved.Schema}.{resolved.Name}"
                    : $"Función  {resolved.Schema}.{resolved.Name}\nRetorna: {function.ReturnType}";
            }
            case ReferencedObjectKind.Procedure:
                return $"Procedimiento  {resolved.Schema}.{resolved.Name}";
            default:
                return null;
        }
    }

    private string GetWordAt(int offset)
    {
        var document = Editor.Document;
        if (offset < 0 || offset > document.TextLength)
            return string.Empty;

        // El lexer conoce identificadores entrecomillados y evita confundir texto dentro
        // de literales/comentarios con un objeto navegable.
        var token = Sql.Lexing.SqlLexer.Tokenize(document.Text)
            .FirstOrDefault(item => item.Start <= offset && offset <= item.End
                && item.Kind is Sql.Lexing.SqlTokenKind.Identifier
                    or Sql.Lexing.SqlTokenKind.QuotedIdentifier
                    or Sql.Lexing.SqlTokenKind.Keyword);
        if (token.Kind == Sql.Lexing.SqlTokenKind.QuotedIdentifier && token.Text.Length >= 2)
            return token.Text[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal);
        if (token.Kind is Sql.Lexing.SqlTokenKind.Identifier or Sql.Lexing.SqlTokenKind.Keyword)
            return token.Text;

        var start = offset;
        while (start > 0 && IsIdentifierChar(document.GetCharAt(start - 1)))
            start--;

        var end = offset;
        while (end < document.TextLength && IsIdentifierChar(document.GetCharAt(end)))
            end++;

        return document.GetText(start, end - start);
    }

    private static bool IsIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    // ── Snippets ──────────────────────────────────────────────────────────

    private bool TryExpandSnippet()
    {
        var document = Editor.Document;
        var end = Editor.CaretOffset;
        var start = end;

        while (start > 0)
        {
            var previous = document.GetCharAt(start - 1);
            if (!(char.IsLetterOrDigit(previous) || previous == '_'))
                break;
            start--;
        }

        if (start >= end)
            return false;

        var trigger = document.GetText(start, end - start);
        if (!SqlSnippets.Templates.TryGetValue(trigger, out var template))
            return false;

        document.Replace(start, end - start, template);
        Editor.CaretOffset = start + template.Length;
        Editor.Focus();
        return true;
    }

    // ── Marcadores ────────────────────────────────────────────────────────

    private void OnFindClick(object sender, RoutedEventArgs e) => OpenSearchBar();

    private void OnToggleBookmarkClick(object sender, RoutedEventArgs e) =>
        _bookmarkMargin.Toggle(Editor.TextArea.Caret.Line);

    private void OnNextBookmarkClick(object sender, RoutedEventArgs e) =>
        _bookmarkMargin.MoveToBookmark(Editor.TextArea, forward: true);

    private void OnPrevBookmarkClick(object sender, RoutedEventArgs e) =>
        _bookmarkMargin.MoveToBookmark(Editor.TextArea, forward: false);

    // ── Navegación y estructura del documento ─────────────────────────────

    private void OnNavigateBackClick(object sender, RoutedEventArgs e) => NavigateHistoryBack();
    private void OnNavigateForwardClick(object sender, RoutedEventArgs e) => NavigateHistoryForward();
    private void OnGoToLineClick(object sender, RoutedEventArgs e) => GoToLine();
    private void OnToggleOutlineClick(object sender, RoutedEventArgs e) => ToggleOutline(focusSearch: false);
    private void OnCloseOutlineClick(object sender, RoutedEventArgs e) => SetOutlineVisible(false);

    private void NavigateTo(int offset, int length = 0, bool recordCurrent = true)
    {
        offset = Math.Clamp(offset, 0, Editor.Document.TextLength);
        length = Math.Clamp(length, 0, Editor.Document.TextLength - offset);
        if (recordCurrent && Editor.CaretOffset != offset)
        {
            PushLocation(_navigationBack, Editor.CaretOffset);
            _navigationForward.Clear();
        }
        Editor.Select(offset, length);
        Editor.CaretOffset = offset;
        Editor.ScrollToLine(Editor.Document.GetLineByOffset(offset).LineNumber);
        Editor.Focus();
        UpdateNavigationButtons();
    }

    /// <summary>
    /// Lleva el editor a una ubicación reportada por PostgreSQL o por un diagnóstico.
    /// La selección de la porción restante de la línea hace visible el error sin cambiar
    /// el texto ni el estado de la consulta.
    /// </summary>
    public void NavigateToMessageLocation(int lineNumber, int columnNumber = 1)
    {
        if (Editor.Document.LineCount == 0 || lineNumber < 1 || lineNumber > Editor.Document.LineCount)
            return;

        var line = Editor.Document.GetLineByNumber(lineNumber);
        var offset = Math.Clamp(line.Offset + Math.Max(0, columnNumber - 1), line.Offset, line.EndOffset);
        NavigateTo(offset, Math.Max(0, line.EndOffset - offset));
    }

    private void NavigateHistoryBack()
    {
        if (_navigationBack.Count == 0) return;
        PushLocation(_navigationForward, Editor.CaretOffset);
        NavigateTo(_navigationBack.Pop(), recordCurrent: false);
    }

    private void NavigateHistoryForward()
    {
        if (_navigationForward.Count == 0) return;
        PushLocation(_navigationBack, Editor.CaretOffset);
        NavigateTo(_navigationForward.Pop(), recordCurrent: false);
    }

    private static void PushLocation(Stack<int> stack, int offset)
    {
        if (stack.TryPeek(out var current) && current == offset) return;
        stack.Push(offset);
        if (stack.Count <= 100) return;
        var retained = stack.Take(100).Reverse().ToArray();
        stack.Clear();
        foreach (var item in retained) stack.Push(item);
    }

    private void UpdateNavigationButtons()
    {
        NavigateBackButton.IsEnabled = _navigationBack.Count > 0;
        NavigateForwardButton.IsEnabled = _navigationForward.Count > 0;
    }

    private void GoToLine()
    {
        var current = Editor.TextArea.Caret.Line;
        var dialogViewModel = new TextInputDialogViewModel(
            "Ir a línea",
            $"Número de línea (1–{Editor.Document.LineCount})",
            current.ToString(System.Globalization.CultureInfo.InvariantCulture));
        new TextInputDialogWindow(dialogViewModel)
        {
            Owner = System.Windows.Application.Current?.MainWindow
        }.ShowDialog();
        if (dialogViewModel.Result != TextInputDialogResult.Saved) return;
        if (!int.TryParse(dialogViewModel.Value, out var line) || line < 1 || line > Editor.Document.LineCount)
        {
            AppDialog.Show($"Ingrese un número entre 1 y {Editor.Document.LineCount}.",
                "Línea no válida", AppDialogButtons.Ok, AppDialogKind.Warning);
            return;
        }
        NavigateTo(Editor.Document.GetLineByNumber(line).Offset);
    }

    private void ToggleOutline(bool focusSearch, bool forceOpen = false)
    {
        var visible = forceOpen || OutlinePanel.Visibility != Visibility.Visible;
        SetOutlineVisible(visible);
        if (visible && focusSearch)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input,
                new Action(() => { OutlineSearchBox.Focus(); OutlineSearchBox.SelectAll(); }));
    }

    private void SetOutlineVisible(bool visible)
    {
        OutlinePanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        OutlineSplitter.Visibility = OutlinePanel.Visibility;
        if (visible) RefreshOutline();
        else Editor.Focus();
    }

    private void RefreshOutline()
    {
        _outlineSymbols = SqlDocumentOutlineBuilder.Build(Editor.Document.Text);
        RefreshOutlineTree();
    }

    private void RefreshOutlineTree()
    {
        var filter = OutlineSearchBox.Text?.Trim();
        OutlineTree.ItemsSource = string.IsNullOrWhiteSpace(filter)
            ? _outlineSymbols
            : FilterSymbols(_outlineSymbols, filter);
    }

    private static IReadOnlyList<SqlDocumentSymbol> FilterSymbols(
        IEnumerable<SqlDocumentSymbol> symbols,
        string filter)
    {
        var result = new List<SqlDocumentSymbol>();
        foreach (var symbol in symbols)
        {
            var children = FilterSymbols(symbol.Children, filter);
            if (children.Count > 0 || symbol.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                   || symbol.Detail.Contains(filter, StringComparison.OrdinalIgnoreCase))
                result.Add(symbol with { Children = children });
        }
        return result;
    }

    private void OnOutlineSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is SqlDocumentSymbol symbol)
            NavigateTo(symbol.Span.Start, symbol.Span.Length);
    }

    // ── Menú contextual ──────────────────────────────────────────────────

    private void BuildEditorContextMenu()
    {
        var menu = new ContextMenu();

        _cmExecSel = Mi("Ejecutar selección", OnCmExecuteSelection, PackIconKind.Play);
        _cmExecQuery = Mi("Ejecutar consulta actual", OnCmExecuteCurrentQuery, PackIconKind.PlayCircle);
        menu.Items.Add(_cmExecSel);
        menu.Items.Add(_cmExecQuery);
        menu.Items.Add(new Separator());

        _cmCut = Mi("Cortar", OnCmCut, PackIconKind.ContentCut);
        _cmCopy = Mi("Copiar", OnCmCopy, PackIconKind.ContentCopy);
        _cmPaste = Mi("Pegar", OnCmPaste, PackIconKind.ContentPaste);
        _cmDelete = Mi("Eliminar", OnCmDelete, PackIconKind.DeleteOutline);
        menu.Items.Add(_cmCut);
        menu.Items.Add(_cmCopy);
        menu.Items.Add(_cmPaste);
        menu.Items.Add(_cmDelete);
        menu.Items.Add(new Separator());

        _cmUndo = Mi("Deshacer", OnCmUndo, PackIconKind.Undo);
        _cmRedo = Mi("Rehacer", OnCmRedo, PackIconKind.Redo);
        menu.Items.Add(_cmUndo);
        menu.Items.Add(_cmRedo);
        menu.Items.Add(new Separator());

        menu.Items.Add(Mi("Formatear SQL", OnCmFormatSql, PackIconKind.FormatAlignLeft));
        menu.Items.Add(Mi("Comentar", OnCmComment, PackIconKind.CommentTextOutline));
        menu.Items.Add(Mi("Descomentar", OnCmUncomment, PackIconKind.CommentRemoveOutline));
        _cmQuickFix = Mi("Correcciones rápidas...", OnCmQuickFix, PackIconKind.AutoFix);
        _cmQuickFix.InputGestureText = "Alt+Enter";
        menu.Items.Add(_cmQuickFix);
        menu.Items.Add(new Separator());

        _cmFindUsages = Mi("Buscar usos del símbolo", OnCmFindUsages, PackIconKind.Magnify);
        _cmRenameSymbol = Mi("Renombrar símbolo en el script...", OnCmRenameSymbol, PackIconKind.PencilOutline);
        _cmFindUsages.InputGestureText = "Alt+F7";
        _cmRenameSymbol.InputGestureText = "Shift+F6";
        menu.Items.Add(_cmFindUsages);
        menu.Items.Add(_cmRenameSymbol);
        var outline = Mi("Estructura y símbolos...", OnToggleOutlineClick, PackIconKind.FileTreeOutline);
        outline.InputGestureText = "Ctrl+F12";
        menu.Items.Add(outline);
        var goToLine = Mi("Ir a línea...", OnGoToLineClick, PackIconKind.FormatListNumbered);
        goToLine.InputGestureText = "Ctrl+G";
        menu.Items.Add(goToLine);
        menu.Items.Add(new Separator());

        // ── Acciones de tabla (sobre el identificador bajo el cursor) ──
        // Reutilizan las mismas funciones que el menú contextual del Explorador de Bases
        // de Datos: el editor resuelve (schema, table) y delega en los comandos del explorador.
        _cmGoToDef = Mi("Ir a definición", OnCmGoToDefinition, PackIconKind.ArrowTopLeft);
        _cmGoToDef.InputGestureText = "F12";
        _cmViewStruct = Mi("Ver estructura de la tabla", OnCmViewTableStructure, PackIconKind.Table);
        _cmViewCols = Mi("Ver columnas", OnCmViewColumns, PackIconKind.TableColumn);
        _cmOpenData = Mi("Abrir datos...", OnCmOpenData, PackIconKind.DatabaseEdit);
        menu.Items.Add(_cmGoToDef);
        menu.Items.Add(_cmViewStruct);
        menu.Items.Add(_cmViewCols);
        menu.Items.Add(_cmOpenData);
        menu.Items.Add(new Separator());

        _cmCopyName = Mi("Copiar nombre", OnCmCopyName, PackIconKind.ContentCopy);
        _cmCopyFullName = Mi("Copiar nombre completo", OnCmCopyQualifiedName, PackIconKind.ClipboardTextOutline);
        menu.Items.Add(_cmCopyName);
        menu.Items.Add(_cmCopyFullName);
        menu.Items.Add(new Separator());

        menu.Items.Add(Mi("Seleccionar todo", OnCmSelectAll, PackIconKind.SelectAll));

        menu.Opened += OnEditorContextMenuOpened;
        menu.Closed += OnEditorContextMenuClosed;
        Editor.TextArea.ContextMenu = menu;

        Editor.TextArea.PreviewMouseRightButtonDown += OnEditorRightClick;
    }

    private static MenuItem Mi(string header, RoutedEventHandler onClick, PackIconKind icon)
    {
        var item = new MenuItem
        {
            Header = header,
            Icon = new PackIcon { Kind = icon, Width = 16, Height = 16 }
        };
        item.Click += onClick;
        return item;
    }

    private void OnEditorRightClick(object sender, MouseButtonEventArgs e)
    {
        _restoreSelectionActionsAfterContextMenu =
            SelectionActionsBar.Visibility == Visibility.Visible &&
            !Editor.TextArea.Selection.IsEmpty;
        HideSelectionActions();

        var textView = Editor.TextArea.TextView;
        var pos = textView.GetPosition(e.GetPosition(textView));
        if (pos is null) return;

        var offset = Editor.Document.GetOffset(pos.Value.Location);
        var seg = Editor.TextArea.Selection.SurroundingSegment;

        if (seg is null || offset < seg.Offset || offset > seg.EndOffset)
        {
            Editor.TextArea.Caret.Offset = offset;
            Editor.TextArea.ClearSelection();
        }
    }

    private async void OnEditorContextMenuOpened(object sender, RoutedEventArgs e)
    {
        _restoreSelectionActionsAfterContextMenu |=
            SelectionActionsBar.Visibility == Visibility.Visible &&
            !Editor.TextArea.Selection.IsEmpty;
        HideSelectionActions();

        var hasSelection = !string.IsNullOrEmpty(Editor.SelectedText);
        var canUndo = Editor.Document.UndoStack.CanUndo;
        var canRedo = Editor.Document.UndoStack.CanRedo;

        _cmExecSel!.IsEnabled = hasSelection;
        _cmExecQuery!.IsEnabled = !string.IsNullOrWhiteSpace(GetCurrentStatement());
        _cmCut!.IsEnabled = hasSelection;
        _cmCopy!.IsEnabled = hasSelection;
        _cmPaste!.IsEnabled = System.Windows.Clipboard.ContainsText();
        _cmDelete!.IsEnabled = hasSelection;
        _cmUndo!.IsEnabled = canUndo;
        _cmRedo!.IsEnabled = canRedo;

        // Una definición abierta desde el explorador puede llegar antes de que el
        // catálogo termine de cargarse. Esperamos ese catálogo aquí para que el menú
        // no deshabilite falsamente una tabla/vista perfectamente válida.
        if (DataContext is SqlEditorViewModel semanticViewModel && semanticViewModel.Catalog is null)
        {
            try { await semanticViewModel.EnsureSemanticCatalogAsync(); }
            catch (OperationCanceledException) { }
            catch { /* el menú conserva las acciones locales si la conexión falla */ }
        }

        var resolvedTable = TryResolveTableAtCaret(out _, out _);
        var resolvedObject = TryResolveReferencedObjectAtOffset(Editor.CaretOffset, out _);
        _cmGoToDef!.IsEnabled = CanNavigateToLocalDefinition() || resolvedObject;
        _cmViewStruct!.IsEnabled = resolvedTable;
        _cmViewCols!.IsEnabled = resolvedTable;
        _cmOpenData!.IsEnabled = resolvedTable;
        _cmCopyName!.IsEnabled = resolvedTable;
        _cmCopyFullName!.IsEnabled = resolvedTable;

        var semanticModel = BuildCurrentSemanticModel();
        var usages = semanticModel?.FindUsages(Editor.CaretOffset) ?? [];
        _cmFindUsages!.IsEnabled = usages.Count > 0;
        _cmFindUsages.Header = usages.Count > 0
            ? $"Buscar usos del símbolo ({usages.Count})"
            : "Buscar usos del símbolo";
        _cmRenameSymbol!.IsEnabled = usages.Count > 0;
    }

    private void OnEditorContextMenuClosed(object sender, RoutedEventArgs e)
    {
        var restore = _restoreSelectionActionsAfterContextMenu;
        _restoreSelectionActionsAfterContextMenu = false;
        if (!restore || Editor.TextArea.Selection.IsEmpty)
            return;

        _ = Dispatcher.BeginInvoke(
            new Action(() =>
            {
                if (!Editor.TextArea.Selection.IsEmpty && Editor.TextArea.ContextMenu?.IsOpen != true)
                    ShowSelectionActions();
            }),
            System.Windows.Threading.DispatcherPriority.Background);
    }

    // ── Ejecución ────────────────────────────────────────────────────────

    private void OnCmExecuteSelection(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SqlEditorViewModel viewModel) return;
        viewModel.SelectedSqlText = Editor.SelectedText;
        viewModel.SelectedSqlStartOffset = Editor.SelectionStart;
        _ = viewModel.ExecuteCommand.ExecuteAsync(null);
    }

    private void OnCmExecuteCurrentQuery(object sender, RoutedEventArgs e)
    {
        if (DataContext is not SqlEditorViewModel viewModel) return;
        var statement = GetCurrentStatement();
        viewModel.SelectedSqlText = statement;
        var approximateStart = Math.Max(0, Editor.CaretOffset - statement.Length);
        viewModel.SelectedSqlStartOffset = Editor.Document.Text.IndexOf(
            statement, approximateStart, StringComparison.Ordinal) is var start && start >= 0
            ? start
            : approximateStart;
        _ = viewModel.ExecuteCommand.ExecuteAsync(null);
    }

    private string GetCurrentStatement()
    {
        return PostgresSqlScriptParser.GetStatementAt(Editor.Document.Text, Editor.CaretOffset);
    }

    // ── Edición ──────────────────────────────────────────────────────────

    private void OnCmCut(object sender, RoutedEventArgs e) =>
        ApplicationCommands.Cut.Execute(null, Editor.TextArea);

    private void OnCmCopy(object sender, RoutedEventArgs e) =>
        ApplicationCommands.Copy.Execute(null, Editor.TextArea);

    private void OnCmPaste(object sender, RoutedEventArgs e) =>
        ApplicationCommands.Paste.Execute(null, Editor.TextArea);

    private void OnCmDelete(object sender, RoutedEventArgs e) =>
        Editor.TextArea.Selection.ReplaceSelectionWithText(string.Empty);

    private void OnCmUndo(object sender, RoutedEventArgs e) => Editor.Undo();

    private void OnCmRedo(object sender, RoutedEventArgs e) => Editor.Redo();

    private void OnCmQuickFix(object sender, RoutedEventArgs e) => _ = ShowQuickFixesAsync();

    private async Task ShowQuickFixesAsync()
    {
        CloseCompletionWindow();
        if (_toolTip is not null) _toolTip.IsOpen = false;
        if (_quickFixMenu is not null) _quickFixMenu.IsOpen = false;

        var snapshot = Editor.Document.Text;
        var caret = Editor.CaretOffset;
        var version = _completionRequestVersion;
        var diagnostics = _diagnostics?.Manager.GetDiagnostics()?.ToList() ?? [];
        var semanticModel = await BuildCurrentSemanticModelAsync(snapshot);
        if (version != _completionRequestVersion || !string.Equals(snapshot, Editor.Document.Text, StringComparison.Ordinal))
            return;

        if (semanticModel is not null)
        {
            foreach (var semantic in semanticModel.Diagnostics)
            {
                if (diagnostics.Any(existing => existing.Code == semantic.Code
                                                && existing.StartOffset == semantic.Span.Start
                                                && existing.EndOffset == semantic.Span.End))
                    continue;
                var severity = semantic.Severity switch
                {
                    SqlSemanticDiagnosticSeverity.Error => DiagnosticSeverity.Error,
                    SqlSemanticDiagnosticSeverity.Warning => DiagnosticSeverity.Warning,
                    _ => DiagnosticSeverity.Info
                };
                diagnostics.Add(new Diagnostic(
                    semantic.Span.Start,
                    semantic.Span.End,
                    severity,
                    semantic.Message,
                    "SQL",
                    semantic.Code));
            }
        }

        var actions = SqlQuickFixProvider.GetActions(new SqlQuickFixContext(
            snapshot, caret, semanticModel, diagnostics));
        var menu = BuildQuickFixMenu(actions, snapshot);
        _quickFixMenu = menu;

        var textView = Editor.TextArea.TextView;
        var visualPosition = textView.GetVisualPosition(
            new TextViewPosition(Editor.TextArea.Caret.Location),
            VisualYPosition.LineBottom);
        menu.PlacementTarget = textView;
        menu.Placement = PlacementMode.Relative;
        menu.HorizontalOffset = visualPosition.X;
        menu.VerticalOffset = visualPosition.Y;
        menu.IsOpen = true;
    }

    private ContextMenu BuildQuickFixMenu(IReadOnlyList<SqlCodeAction> actions, string snapshot)
    {
        var menu = new ContextMenu { StaysOpen = false };
        if (actions.Count == 0)
        {
            menu.Items.Add(new MenuItem
            {
                Header = "No hay correcciones disponibles en esta posición",
                IsEnabled = false,
                Icon = new PackIcon { Kind = PackIconKind.InformationOutline, Width = 16, Height = 16 }
            });
        }
        else
        {
            SqlCodeActionKind? previousKind = null;
            foreach (var action in actions)
            {
                if (previousKind is not null && previousKind != action.Kind)
                    menu.Items.Add(new Separator());
                previousKind = action.Kind;
                var item = new MenuItem
                {
                    Header = action.Title,
                    ToolTip = action.Description,
                    Icon = new PackIcon
                    {
                        Kind = action.Kind switch
                        {
                            SqlCodeActionKind.QuickFix => PackIconKind.AutoFix,
                            SqlCodeActionKind.Generate => PackIconKind.CodeBraces,
                            _ => PackIconKind.PencilOutline
                        },
                        Width = 16,
                        Height = 16
                    }
                };
                item.Click += (_, _) => ApplyQuickFix(action, snapshot);
                menu.Items.Add(item);
            }
        }
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_quickFixMenu, menu)) _quickFixMenu = null;
            Editor.Focus();
        };
        return menu;
    }

    private void ApplyQuickFix(SqlCodeAction action, string expectedSnapshot)
    {
        if (!string.Equals(Editor.Document.Text, expectedSnapshot, StringComparison.Ordinal))
            return;
        var primary = action.Edits.OrderBy(edit => Math.Abs(edit.Span.Start - Editor.CaretOffset)).First();
        Editor.Document.BeginUpdate();
        try
        {
            foreach (var edit in action.Edits.OrderByDescending(edit => edit.Span.Start))
                Editor.Document.Replace(edit.Span.Start, edit.Span.Length, edit.NewText);
        }
        finally
        {
            Editor.Document.EndUpdate();
        }
        Editor.CaretOffset = Math.Min(Editor.Document.TextLength, primary.Span.Start + primary.NewText.Length);
        Editor.Focus();
    }

    private async Task<SqlSemanticModel?> BuildCurrentSemanticModelAsync(string snapshot)
    {
        if (DataContext is not SqlEditorViewModel viewModel || viewModel.Catalog is null)
            return null;
        try
        {
            return await SqlDatabaseSemanticAnalyzer.AnalyzeAsync(
                snapshot,
                viewModel.Catalog,
                viewModel.GetCachedTableDetails(),
                viewModel.GetSemanticRelationDetailAsync,
                viewModel.SemanticSearchPath);
        }
        catch
        {
            return BuildCurrentSemanticModel();
        }
    }

    private SqlSemanticModel? BuildCurrentSemanticModel()
    {
        if (DataContext is not SqlEditorViewModel viewModel || viewModel.Catalog is null)
            return null;
        try
        {
            return SqlSemanticModel.Bind(Editor.Document.Text, viewModel.Catalog, new SqlSemanticOptions
            {
                DetailedTables = viewModel.GetCachedTableDetails(),
                SearchPath = viewModel.SemanticSearchPath,
                ReportMissingObjects = false,
                ReportMissingFunctions = false
            });
        }
        catch
        {
            return null;
        }
    }

    private void OnCmFindUsages(object sender, RoutedEventArgs e)
    {
        var usages = BuildCurrentSemanticModel()?.FindUsages(Editor.CaretOffset);
        if (usages is not { Count: > 0 }) return;

        // Reutiliza la navegación del buscador, pero sus rangos proceden del binder:
        // nunca incluye coincidencias casuales dentro de strings o comentarios.
        SearchBox.Text = string.Empty;
        _searchResults = usages.Select(span => (span.Start, span.Length)).ToList();
        var next = _searchResults.FindIndex(item => item.Offset > Editor.CaretOffset);
        _currentResultIndex = next >= 0 ? next : 0;
        SearchBar.Visibility = Visibility.Visible;
        var selected = _searchResults[_currentResultIndex];
        NavigateTo(selected.Offset, selected.Length);
        SearchMatchCount.Text = $"Uso semántico {_currentResultIndex + 1} / {_searchResults.Count}";
    }

    private void OnCmRenameSymbol(object sender, RoutedEventArgs e)
    {
        var model = BuildCurrentSemanticModel();
        var edits = model?.FindUsages(Editor.CaretOffset);
        if (model is null || edits is not { Count: > 0 }) return;

        var currentSpan = edits.FirstOrDefault(span => span.Contains(Editor.CaretOffset));
        if (currentSpan.Length == 0) currentSpan = edits[0];
        var currentName = Editor.Document.GetText(currentSpan.Start, currentSpan.Length).Trim('"');
        var dialog = new TextInputDialogViewModel(
            "Renombrar símbolo SQL",
            "Nuevo nombre",
            currentName);
        new TextInputDialogWindow(dialog) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();
        if (dialog.Result != TextInputDialogResult.Saved) return;

        var replacements = model.CreateRenameEdits(Editor.CaretOffset, dialog.Value);
        if (replacements.Count == 0) return;
        Editor.Document.BeginUpdate();
        try
        {
            foreach (var edit in replacements.OrderByDescending(edit => edit.Span.Start))
                Editor.Document.Replace(edit.Span.Start, edit.Span.Length, edit.NewText);
        }
        finally
        {
            Editor.Document.EndUpdate();
        }
        Editor.CaretOffset = Math.Min(
            Editor.Document.TextLength,
            currentSpan.Start + replacements.First().NewText.Length);
        Editor.Focus();
    }

    // ── Formatear / Comentar ─────────────────────────────────────────────

    private void OnCmFormatSql(object sender, RoutedEventArgs e)
    {
        if (DataContext is SqlEditorViewModel viewModel)
            viewModel.FormatCommand.Execute(null);
    }

    private void OnCmComment(object sender, RoutedEventArgs e) =>
        ToggleLineComments(uncomment: false);

    private void OnCmUncomment(object sender, RoutedEventArgs e) =>
        ToggleLineComments(uncomment: true);

    private void ToggleLineComments(bool uncomment)
    {
        var doc = Editor.Document;
        var selection = Editor.TextArea.Selection;

        int startLine, endLine;
        if (selection.IsEmpty)
        {
            startLine = endLine = doc.GetLineByOffset(Editor.CaretOffset).LineNumber;
        }
        else
        {
            var seg = selection.SurroundingSegment;
            startLine = doc.GetLineByOffset(seg.Offset).LineNumber;
            endLine = doc.GetLineByOffset(seg.EndOffset).LineNumber;
        }

        Editor.BeginChange();
        try
        {
            for (var ln = startLine; ln <= endLine; ln++)
            {
                var line = doc.GetLineByNumber(ln);
                var lineText = doc.GetText(line);

                if (uncomment)
                {
                    var idx = lineText.IndexOf("--");
                    if (idx >= 0)
                        doc.Remove(line.Offset + idx, 2);
                }
                else
                {
                    doc.Insert(line.Offset, "--");
                }
            }
        }
        finally
        {
            Editor.EndChange();
        }
    }

    // ── Operaciones de tabla ─────────────────────────────────────────────
    // Cada handler resuelve (schema, table) bajo el cursor y delega en el comando
    // correspondiente del explorador (reutiliza la funcionalidad existente).

    private void InvokeTableAction(SqlEditorViewModel.EditorTableAction action)
    {
        if (!TryResolveTableAtCaret(out var schema, out var table)) return;
        if (DataContext is not SqlEditorViewModel viewModel) return;
        viewModel.TryInvokeTableAction(action, schema, table);
    }

    // "Ir a definición": resuelve primero el AST/catálogo de la definición actual.
    private async void OnCmGoToDefinition(object sender, RoutedEventArgs e) => await GoToDefinitionAsync();

    private bool CanNavigateToLocalDefinition()
        => TryGetLocalDefinition(out _, out _);

    private async Task GoToDefinitionAsync()
    {
        if (DataContext is SqlEditorViewModel viewModel && viewModel.Catalog is null)
        {
            try { await viewModel.EnsureSemanticCatalogAsync(); }
            catch (OperationCanceledException) { return; }
            catch { /* las definiciones locales siguen disponibles */ }
        }

        if (TryGetLocalDefinition(out var offset, out var length))
        {
            NavigateTo(offset, length);
            return;
        }

        if (!TryResolveReferencedObjectAtOffset(Editor.CaretOffset, out var referenced)
            || DataContext is not SqlEditorViewModel editor)
            return;

        if (referenced.Kind == ReferencedObjectKind.Table)
        {
            editor.TryInvokeTableAction(SqlEditorViewModel.EditorTableAction.ScriptCreate,
                referenced.Schema, referenced.Name);
            return;
        }

        var kind = referenced.Kind switch
        {
            ReferencedObjectKind.View => NodeKind.View,
            ReferencedObjectKind.Function => NodeKind.Function,
            ReferencedObjectKind.Procedure => NodeKind.Procedure,
            _ => NodeKind.Table
        };
        editor.TryInvokeObjectDefinition(kind, referenced.Schema, referenced.Name,
            referenced.IdentityArguments);
    }

    private bool TryGetLocalDefinition(out int offset, out int length)
    {
        offset = length = 0;
        var model = BuildCurrentSemanticModel();
        var relation = model?.ResolveRelationAtOffset(Editor.CaretOffset);
        if (relation?.Cte is { } cte)
        {
            offset = cte.Name.Span.Start;
            length = cte.Name.Span.Length;
            return true;
        }
        // Sólo los alias/CTE son definiciones locales. Las dos partes de
        // esquema.objeto pertenecen a la referencia externa y deben continuar hacia
        // la definición real del Explorador, no saltar al alias de la misma consulta.
        if (relation is not null
            && !relation.Syntax.NameParts.Any(part => part.Span.Contains(Editor.CaretOffset))
            && !relation.Name.Span.Contains(Editor.CaretOffset))
        {
            offset = relation.Name.Span.Start;
            length = relation.Name.Span.Length;
            return true;
        }

        var word = GetWordAt(Editor.CaretOffset);
        if (string.IsNullOrWhiteSpace(word)) return false;
        var routine = FlattenSymbols(SqlDocumentOutlineBuilder.Build(Editor.Document.Text))
            .FirstOrDefault(symbol => symbol.Kind == SqlDocumentSymbolKind.Routine
                                      && symbol.Name.Split('.').Last().Equals(word, StringComparison.OrdinalIgnoreCase)
                                      && !symbol.Span.Contains(Editor.CaretOffset));
        if (routine is null) return false;
        offset = routine.Span.Start;
        length = routine.Span.Length;
        return true;
    }

    private static IEnumerable<SqlDocumentSymbol> FlattenSymbols(IEnumerable<SqlDocumentSymbol> symbols)
    {
        foreach (var symbol in symbols)
        {
            yield return symbol;
            foreach (var child in FlattenSymbols(symbol.Children)) yield return child;
        }
    }

    // "Ver estructura" / "Ver columnas": abren el editor de tabla unificado existente
    // (pestaña Columnas: columnas, tipos, PK, restricciones, índices, etc.).
    private void OnCmViewTableStructure(object sender, RoutedEventArgs e) =>
        InvokeTableAction(SqlEditorViewModel.EditorTableAction.OpenStructure);

    private void OnCmViewColumns(object sender, RoutedEventArgs e) =>
        InvokeTableAction(SqlEditorViewModel.EditorTableAction.OpenColumns);

    private void OnCmOpenData(object sender, RoutedEventArgs e) =>
        InvokeTableAction(SqlEditorViewModel.EditorTableAction.OpenData);

    private void OnCmCopyName(object sender, RoutedEventArgs e) =>
        InvokeTableAction(SqlEditorViewModel.EditorTableAction.CopyName);

    private void OnCmCopyQualifiedName(object sender, RoutedEventArgs e) =>
        InvokeTableAction(SqlEditorViewModel.EditorTableAction.CopyFullName);

    private bool TryResolveTableAtCaret(out string schema, out string table)
    {
        schema = table = string.Empty;
        if (!TryResolveReferencedObjectAtOffset(Editor.CaretOffset, out var resolved)
            || resolved.Kind != ReferencedObjectKind.Table)
            return false;
        schema = resolved.Schema;
        table = resolved.Name;
        return true;
    }

    /// <summary>
    /// Resuelve el objeto bajo cualquier parte de una referencia. El AST es siempre la
    /// fuente principal (alias, CTE y scopes); el recorrido léxico sólo cubre SQL que el
    /// usuario todavía está escribiendo y por tanto no puede formar un nodo completo.
    /// </summary>
    private bool TryResolveReferencedObjectAtOffset(int offset, out ReferencedDatabaseObject resolved)
    {
        resolved = null!;
        if (DataContext is not SqlEditorViewModel viewModel || viewModel.Catalog is null)
            return false;

        var model = BuildCurrentSemanticModel();
        var relation = model?.ResolveRelationAtOffset(offset);
        if (relation?.Table is not null)
        {
            resolved = new ReferencedDatabaseObject(ReferencedObjectKind.Table,
                relation.Table.Schema, relation.Table.Name);
            return true;
        }
        if (relation?.View is not null)
        {
            resolved = new ReferencedDatabaseObject(ReferencedObjectKind.View,
                relation.View.Schema, relation.View.Name);
            return true;
        }

        var function = model?.Scopes.Values.SelectMany(scope => scope.FunctionBindings)
            .FirstOrDefault(binding => binding.Syntax.NameParts.Any(part => part.Span.Contains(offset)));
        if (function?.Selected is not null)
        {
            resolved = new ReferencedDatabaseObject(ReferencedObjectKind.Function,
                function.Selected.Schema, function.Selected.Name, function.Selected.IdentityArguments);
            return true;
        }

        if (!TryReadReferencePartsAtOffset(offset, out var parts, out var followedByOpenParen))
            return false;

        var schema = parts.Count > 1 ? parts[^2].Value : null;
        var name = parts[^1].Value;

        if (followedByOpenParen)
        {
            var routine = FindRoutine(viewModel, schema, name, parts[^1].IsQuoted);
            if (routine is not null)
            {
                resolved = routine;
                return true;
            }
        }

        var table = FindCatalogTable(viewModel, schema, name, parts[^1].IsQuoted,
            schema is not null && parts[^2].IsQuoted);
        if (table is not null)
        {
            resolved = new ReferencedDatabaseObject(ReferencedObjectKind.Table, table.Schema, table.Name);
            return true;
        }

        var view = FindCatalogView(viewModel, schema, name, parts[^1].IsQuoted,
            schema is not null && parts[^2].IsQuoted);
        if (view is not null)
        {
            resolved = new ReferencedDatabaseObject(ReferencedObjectKind.View, view.Schema, view.Name);
            return true;
        }

        var fallbackRoutine = FindRoutine(viewModel, schema, name, parts[^1].IsQuoted);
        if (fallbackRoutine is not null)
        {
            resolved = fallbackRoutine;
            return true;
        }
        return false;
    }

    private sealed record ReferencePart(string Value, bool IsQuoted);

    private bool TryReadReferencePartsAtOffset(int offset, out IReadOnlyList<ReferencePart> parts,
        out bool followedByOpenParen)
    {
        parts = [];
        followedByOpenParen = false;
        var tokens = Sql.Lexing.SqlLexer.Tokenize(Editor.Document.Text)
            .Where(token => token.Kind is not Sql.Lexing.SqlTokenKind.Whitespace
                and not Sql.Lexing.SqlTokenKind.Comment
                and not Sql.Lexing.SqlTokenKind.EndOfInput)
            .ToList();
        var index = tokens.FindIndex(token => token.Start <= offset && offset <= token.End
            && token.Kind is Sql.Lexing.SqlTokenKind.Identifier or Sql.Lexing.SqlTokenKind.QuotedIdentifier
                or Sql.Lexing.SqlTokenKind.Keyword);
        if (index < 0) return false;

        static bool IsIdentifier(Sql.Lexing.SqlToken token) => token.Kind is Sql.Lexing.SqlTokenKind.Identifier
            or Sql.Lexing.SqlTokenKind.QuotedIdentifier or Sql.Lexing.SqlTokenKind.Keyword;
        static ReferencePart ToPart(Sql.Lexing.SqlToken token)
        {
            var quoted = token.Kind == Sql.Lexing.SqlTokenKind.QuotedIdentifier;
            var value = quoted && token.Text.Length >= 2
                ? token.Text[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal)
                : token.Text;
            return new ReferencePart(value, quoted);
        }

        var first = index;
        while (first >= 2 && tokens[first - 1].IsPunctuation(".") && IsIdentifier(tokens[first - 2]))
            first -= 2;
        var last = index;
        while (last + 2 < tokens.Count && tokens[last + 1].IsPunctuation(".") && IsIdentifier(tokens[last + 2]))
            last += 2;

        var reference = new List<ReferencePart>();
        for (var i = first; i <= last; i += 2)
            reference.Add(ToPart(tokens[i]));
        if (reference.Count == 0) return false;
        parts = reference;
        followedByOpenParen = last + 1 < tokens.Count && tokens[last + 1].IsPunctuation("(");
        return true;
    }

    private static Domain.Entities.TableInfo? FindCatalogTable(SqlEditorViewModel viewModel, string? schema,
        string name, bool nameQuoted, bool schemaQuoted)
    {
        var candidates = viewModel.Catalog!.Tables.Where(table =>
            IdentifierMatches(name, table.Name, nameQuoted)
            && (schema is null || IdentifierMatches(schema, table.Schema, schemaQuoted))).ToList();
        if (schema is not null) return candidates.FirstOrDefault();
        foreach (var path in viewModel.SemanticSearchPath.Where(path => path != "$user"))
        {
            var visible = candidates.FirstOrDefault(table =>
                string.Equals(table.Schema, path, StringComparison.OrdinalIgnoreCase));
            if (visible is not null) return visible;
        }
        return candidates.Count == 1 ? candidates[0] : null;
    }

    private static Domain.Entities.ViewInfo? FindCatalogView(SqlEditorViewModel viewModel, string? schema,
        string name, bool nameQuoted, bool schemaQuoted)
    {
        var candidates = viewModel.Catalog!.Views.Where(view =>
            IdentifierMatches(name, view.Name, nameQuoted)
            && (schema is null || IdentifierMatches(schema, view.Schema, schemaQuoted))).ToList();
        if (schema is not null) return candidates.FirstOrDefault();
        foreach (var path in viewModel.SemanticSearchPath.Where(path => path != "$user"))
        {
            var visible = candidates.FirstOrDefault(view =>
                string.Equals(view.Schema, path, StringComparison.OrdinalIgnoreCase));
            if (visible is not null) return visible;
        }
        return candidates.Count == 1 ? candidates[0] : null;
    }

    private static ReferencedDatabaseObject? FindRoutine(SqlEditorViewModel viewModel, string? schema,
        string name, bool nameQuoted)
    {
        var function = viewModel.Catalog!.Functions.FirstOrDefault(item =>
            IdentifierMatches(name, item.Name, nameQuoted)
            && (schema is null || string.Equals(item.Schema, schema, StringComparison.OrdinalIgnoreCase)));
        if (function is not null)
            return new ReferencedDatabaseObject(ReferencedObjectKind.Function,
                function.Schema, function.Name, function.IdentityArguments);
        var procedure = viewModel.Catalog.Procedures.FirstOrDefault(item =>
            IdentifierMatches(name, item.Name, nameQuoted)
            && (schema is null || string.Equals(item.Schema, schema, StringComparison.OrdinalIgnoreCase)));
        return procedure is null ? null : new ReferencedDatabaseObject(ReferencedObjectKind.Procedure,
            procedure.Schema, procedure.Name, procedure.IdentityArguments);
    }

    private static bool IdentifierMatches(string value, string catalogName, bool quoted)
        => string.Equals(value, catalogName, quoted ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    // ── Seleccionar todo ─────────────────────────────────────────────────

    private void OnCmSelectAll(object sender, RoutedEventArgs e) => Editor.SelectAll();
}
