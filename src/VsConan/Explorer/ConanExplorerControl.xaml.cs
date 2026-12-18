using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualStudio.Shell;

namespace VsConan.Explorer;

/// <summary>
/// The content of the Conan Explorer tool window. The tree supports a selection of several items:
/// Ctrl+click adds or removes an item, and Shift+click selects the items between the last item
/// clicked and this one. The view model is <see cref="ConanExplorer"/>.
/// </summary>
internal partial class ConanExplorerControl : UserControl
{
    private readonly ConanExplorer _explorer;
    private readonly Action<Point> _showContextMenu;
    private ExplorerNode? _anchor;
    private bool _extendingSelection;
    private bool? _sideBySide;

    public ConanExplorerControl(ConanExplorer explorer, Action<Point> showContextMenu)
    {
        _explorer = explorer;
        _showContextMenu = showContextMenu;
        DataContext = explorer;
        InitializeComponent();

        Loaded += (_, _) => _explorer.Start();
        SizeChanged += (_, _) => ApplyLayout(ActualWidth > ActualHeight * 1.2);
        Tree.SelectedItemChanged += OnSelectedItemChanged;
        Tree.PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
        Tree.PreviewMouseRightButtonDown += OnPreviewMouseRightButtonDown;
        Tree.MouseRightButtonUp += OnMouseRightButtonUp;
        Tree.PreviewKeyDown += OnPreviewKeyDown;
        Tree.MouseDoubleClick += OnMouseDoubleClick;
        ApplyLayout(sideBySide: false);
    }

    /// <summary>True when the keyboard focus is in the tree, so that Copy and Delete act on the selection.</summary>
    public bool TreeHasFocus => Tree.IsKeyboardFocusWithin;

    private void ApplyLayout(bool sideBySide)
    {
        if (_sideBySide == sideBySide) return;
        _sideBySide = sideBySide;

        Body.RowDefinitions.Clear();
        Body.ColumnDefinitions.Clear();
        if (sideBySide)
        {
            Body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star), MinWidth = 120 });
            Body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star), MinWidth = 120 });
            Splitter.Width = 4;
            Splitter.Height = double.NaN;
            Splitter.ResizeDirection = GridResizeDirection.Columns;
        }
        else
        {
            Body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3, GridUnitType.Star), MinHeight = 80 });
            Body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Star), MinHeight = 80 });
            Splitter.Width = double.NaN;
            Splitter.Height = 4;
            Splitter.ResizeDirection = GridResizeDirection.Rows;
        }

        Splitter.HorizontalAlignment = HorizontalAlignment.Stretch;
        Splitter.VerticalAlignment = VerticalAlignment.Stretch;
        UIElement[] parts = { Tree, Splitter, DetailsPane };
        for (var index = 0; index < parts.Length; index++)
        {
            Grid.SetRow(parts[index], sideBySide ? 0 : index);
            Grid.SetColumn(parts[index], sideBySide ? index : 0);
        }
    }

    private void OnSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_extendingSelection) return;

        var node = e.NewValue as ExplorerNode;
        _anchor = node;
        _explorer.SetSelection(node, node is null ? Array.Empty<ExplorerNode>() : new[] { node });
    }

    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var modifiers = Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift);
        if (modifiers == ModifierKeys.None) return;
        if (FindAncestor<ToggleButton>(e.OriginalSource as DependencyObject) is not null) return; // the expander
        if (ItemAt(e.OriginalSource) is not { } item || item.DataContext is not ExplorerNode node) return;

        List<ExplorerNode> selection;
        if ((modifiers & ModifierKeys.Shift) != 0 && _anchor is not null)
        {
            var visible = ExplorerNode.Visible(_explorer.Roots).ToList();
            var from = visible.IndexOf(_anchor);
            var to = visible.IndexOf(node);
            selection = from < 0 || to < 0
                ? new List<ExplorerNode> { node }
                : visible.GetRange(Math.Min(from, to), Math.Abs(to - from) + 1);
            if ((modifiers & ModifierKeys.Control) != 0)
            {
                selection = _explorer.Selection.Concat(selection).ToList();
            }
        }
        else
        {
            selection = _explorer.Selection.ToList();
            if (!selection.Remove(node)) selection.Add(node);
            _anchor = node;
        }

        // The primary item (which the details pane shows) is the clicked item, unless Ctrl+click took it out of the selection.
        var primary = selection.Contains(node) ? node : selection.LastOrDefault();
        _extendingSelection = true;
        try
        {
            if (primary is not null) primary.IsSelected = true;
            else node.IsSelected = false;
            item.Focus();
        }
        finally
        {
            _extendingSelection = false;
        }

        _explorer.SetSelection(primary, selection);
        e.Handled = true;
    }

    private void OnPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (ItemAt(e.OriginalSource) is not { } item || item.DataContext is not ExplorerNode node) return;

        // Right-click on an item outside the selection selects only that item, as in Solution Explorer.
        if (!_explorer.Selection.Contains(node))
        {
            node.IsSelected = true;
            if (!_explorer.Selection.Contains(node))
            {
                // It was already the tree's selected item, so the tree did not raise SelectedItemChanged.
                _anchor = node;
                _explorer.SetSelection(node, new[] { node });
            }
        }

        item.Focus();
        e.Handled = true;
    }

    private void OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (ItemAt(e.OriginalSource) is null) return;
        _showContextMenu(PointToScreen(e.GetPosition(this)));
        e.Handled = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Apps || (key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift))
        {
            var item = Keyboard.FocusedElement as TreeViewItem;
            var header = item is null ? null : FindDescendant<Border>(item);
            UIElement target = (UIElement?)header ?? Tree;
            var size = target.RenderSize;
            _showContextMenu(target.PointToScreen(new Point(Math.Min(24, size.Width), Math.Min(size.Height, 20))));
            e.Handled = true;
        }
        else if (key == Key.Delete && Keyboard.Modifiers == ModifierKeys.None)
        {
            // Visual Studio usually sends Delete to the window as Edit.Delete (see ConanExplorerWindow).
            _ = _explorer.RemoveAsync();
            e.Handled = true;
        }
        else if (key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None
            && (Keyboard.FocusedElement as TreeViewItem)?.DataContext is ExplorerNode node && _explorer.Activate(node))
        {
            e.Handled = true;
        }
        else if (key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            // Visual Studio usually sends Ctrl+C to the window as Edit.Copy.
            _explorer.CopyReference();
            e.Handled = true;
        }
    }

    private void OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (e.ChangedButton != MouseButton.Left) return;
        if (FindAncestor<ToggleButton>(e.OriginalSource as DependencyObject) is not null) return; // the expander
        if (ItemAt(e.OriginalSource) is { DataContext: ExplorerNode node } && _explorer.Activate(node))
        {
            e.Handled = true;
        }
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if ((sender as FrameworkContentElement)?.DataContext is DetailRow row && row.CanOpen)
        {
            _explorer.OpenPath(row.Value);
        }
    }

    private static TreeViewItem? ItemAt(object source) => FindAncestor<TreeViewItem>(source as DependencyObject);

    private static T? FindAncestor<T>(DependencyObject? element)
        where T : DependencyObject
    {
        while (element is not null and not T)
        {
            element = element is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(element)
                : LogicalTreeHelper.GetParent(element);
        }

        return element as T;
    }

    private static T? FindDescendant<T>(DependencyObject element)
        where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
        {
            var child = VisualTreeHelper.GetChild(element, index);
            if (child is T found) return found;
            if (FindDescendant<T>(child) is { } deeper) return deeper;
        }

        return null;
    }
}

/// <summary>Collapsed for null (or, with <see cref="Invert"/>, for a value), otherwise visible.</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        (value is null) == Invert ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
