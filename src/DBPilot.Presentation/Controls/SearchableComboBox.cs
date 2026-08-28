using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace DBPilot.Presentation.Controls;

/// <summary>
/// Editable ComboBox with live partial-match filtering and optional category grouping
/// (tiposdata.txt: the Data Type column picker, reusable for any grid with a large or
/// user-extended item list). It doesn't override DefaultStyleKey, so it automatically
/// picks up whatever implicit "TargetType=ComboBox" style/template is already in scope.
/// </summary>
public class SearchableComboBox : ComboBox
{
    public static readonly DependencyProperty GroupPropertyNameProperty =
        DependencyProperty.Register(nameof(GroupPropertyName), typeof(string), typeof(SearchableComboBox),
            new PropertyMetadata("Category", OnGroupPropertyNameChanged));

    public static readonly DependencyProperty SearchAliasesPathProperty =
        DependencyProperty.Register(nameof(SearchAliasesPath), typeof(string), typeof(SearchableComboBox),
            new PropertyMetadata(null, OnSearchAliasesPathChanged));

    private string? _aliasesPropertyName;
    private System.Reflection.PropertyInfo? _aliasesPropertyInfo;
    private Type? _aliasesPropertyDeclaringType;
    static SearchableComboBox()
    {
        IsEditableProperty.OverrideMetadata(typeof(SearchableComboBox), new FrameworkPropertyMetadata(true));
        IsTextSearchEnabledProperty.OverrideMetadata(typeof(SearchableComboBox), new FrameworkPropertyMetadata(false));
        StaysOpenOnEditProperty.OverrideMetadata(typeof(SearchableComboBox), new FrameworkPropertyMetadata(true));
    }

    /// <summary>Property name to group items by (e.g. "Category"). Empty/null disables grouping.</summary>
    public string? GroupPropertyName
    {
        get => (string?)GetValue(GroupPropertyNameProperty);
        set => SetValue(GroupPropertyNameProperty, value);
    }

    /// <summary>Property name of an IEnumerable&lt;string&gt; on each item (e.g. "Aliases") to also match against while typing.</summary>
    public string? SearchAliasesPath
    {
        get => (string?)GetValue(SearchAliasesPathProperty);
        set => SetValue(SearchAliasesPathProperty, value);
    }

    protected override void OnItemsSourceChanged(IEnumerable oldValue, IEnumerable newValue)
    {
        // Filter the ItemCollection view in place. Replacing ItemsSource here detaches its
        // binding when a dialog assigns DataContext after InitializeComponent, which used
        // to leave the searchable combo permanently empty.
        base.OnItemsSourceChanged(oldValue, newValue);
        ApplyGrouping();
        ApplyFilter(null);
    }

    protected override void OnDropDownOpened(EventArgs e)
    {
        base.OnDropDownOpened(e);

        // Reopening after a committed selection (without further typing) should show the
        // full catalog again, not just the narrow filter left over from picking that item.
        if (SelectedItem is not null && string.Equals(GetDisplayText(SelectedItem), Text, StringComparison.Ordinal))
            ApplyFilter(null);
    }

    private static void OnGroupPropertyNameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SearchableComboBox combo)
            combo.ApplyGrouping();
    }

    private static void OnSearchAliasesPathChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SearchableComboBox combo)
        {
            combo._aliasesPropertyName = e.NewValue as string;
            combo._aliasesPropertyInfo = null;
            combo._aliasesPropertyDeclaringType = null;
        }
    }

    private void ApplyGrouping()
    {
        Items.GroupDescriptions?.Clear();
        if (!string.IsNullOrWhiteSpace(GroupPropertyName))
            Items.GroupDescriptions?.Add(new PropertyGroupDescription(GroupPropertyName));
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property != TextProperty || !IsEditable)
            return;

        ApplyFilter(e.NewValue as string);
        if (!IsDropDownOpen && Items.Count > 0 && IsKeyboardFocusWithin)
            IsDropDownOpen = true;
    }

    private void ApplyFilter(string? searchText)
    {
        if (!Items.CanFilter) return;
        Items.Filter = string.IsNullOrWhiteSpace(searchText)
            ? null
            : item => item is not null && MatchesFilter(item, searchText);
        Items.Refresh();
    }

    private bool MatchesFilter(object item, string searchText)
    {
        var displayText = GetDisplayText(item);
        if (displayText is not null && displayText.Contains(searchText, StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (var alias in GetAliases(item))
        {
            if (alias is not null && alias.Contains(searchText, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private string? GetDisplayText(object? item)
    {
        if (item is null)
            return null;

        if (string.IsNullOrEmpty(DisplayMemberPath))
            return item.ToString();

        return item.GetType().GetProperty(DisplayMemberPath)?.GetValue(item) as string ?? item.ToString();
    }

    private IEnumerable<string> GetAliases(object item)
    {
        if (string.IsNullOrEmpty(_aliasesPropertyName))
            yield break;

        if (_aliasesPropertyInfo is null || _aliasesPropertyDeclaringType != item.GetType())
        {
            _aliasesPropertyInfo = item.GetType().GetProperty(_aliasesPropertyName);
            _aliasesPropertyDeclaringType = item.GetType();
        }

        if (_aliasesPropertyInfo?.GetValue(item) is IEnumerable<string> aliases)
        {
            foreach (var alias in aliases)
                yield return alias;
        }
    }
}
