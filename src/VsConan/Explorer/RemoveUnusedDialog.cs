using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using VsConan.Core;

namespace VsConan.Explorer;

/// <summary>
/// Finds the recipe revisions and binaries that no install used in a time limit (a dry run of
/// <c>conan remove --lru</c>), and shows them with their sizes. The user selects the items to remove.
/// Items that an install of the open folder uses are kept: they show, but the user cannot select them.
/// The dialog does not remove anything. The caller removes <see cref="SelectedItems"/>.
/// </summary>
internal sealed class RemoveUnusedDialog : DialogWindow
{
    private const int ParallelSizes = 4;

    private readonly JoinableTaskFactory _jtf;
    private readonly Func<ConanLruAge, CancellationToken, Task<IReadOnlyList<ConanUnusedItem>>> _find;
    private readonly Func<ConanUnusedItem, CancellationToken, Task<long?>> _sizeOf;
    private readonly CancellationTokenSource _closing = new();
    private readonly ComboBox _age;
    private readonly TextBlock _status;
    private readonly StackPanel _list;
    private readonly TextBlock _total;
    private readonly Button _remove;
    private readonly List<Row> _rows = new();
    private CancellationTokenSource _search = new();

    /// <param name="find">Finds the unused items for a time limit.</param>
    /// <param name="sizeOf">The bytes that the removal of an item frees, or null if they are not known.</param>
    /// <param name="hasFolder">True if a Conan project is open, so its packages are kept.</param>
    public RemoveUnusedDialog(
        JoinableTaskFactory jtf,
        Func<ConanLruAge, CancellationToken, Task<IReadOnlyList<ConanUnusedItem>>> find,
        Func<ConanUnusedItem, CancellationToken, Task<long?>> sizeOf,
        bool hasFolder)
    {
        _jtf = jtf;
        _find = find;
        _sizeOf = sizeOf;
        Title = "Remove Unused Conan Packages";
        Width = 640;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        HasMinimizeButton = false;
        HasMaximizeButton = false;
        DialogTheme.Apply(this);

        var panel = new StackPanel { Margin = new Thickness(12) };
        panel.Children.Add(new TextBlock
        {
            Text = "Conan finds the recipe revisions and binaries that no install or build used in the selected time. "
                + (hasFolder
                    ? "VsConan keeps the packages that the last install of the open folder used. "
                    : "No Conan project is open, so VsConan keeps no packages. ")
                + "Other projects can use the packages that you remove. Conan then downloads or builds them again.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        });

        var ageRow = new StackPanel { Orientation = Orientation.Horizontal };
        _age = new ComboBox { ItemsSource = ConanLruAge.Choices, SelectedItem = ConanLruAge.Default, MinWidth = 120 };
        var ageLabel = new Label { Content = "_Not used for:", Target = _age, Padding = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetLabeledBy(_age, ageLabel);
        AutomationProperties.SetAutomationId(_age, "Age");
        ageRow.Children.Add(ageLabel);
        ageRow.Children.Add(_age);
        panel.Children.Add(ageRow);

        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        AutomationProperties.SetAutomationId(_status, "Status");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        panel.Children.Add(_status);

        _list = new StackPanel();
        AutomationProperties.SetAutomationId(_list, "Items");
        panel.Children.Add(new ScrollViewer
        {
            Content = _list,
            MaxHeight = 320,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 4, 0, 0),
        });

        _total = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        AutomationProperties.SetAutomationId(_total, "Total");
        panel.Children.Add(_total);
        panel.Children.Add(DialogTheme.Warning(
            "You cannot undo the removal. Make sure that no other Conan command runs during the removal, for example in a terminal."));

        _remove = new Button { Content = "_Remove", MinWidth = 75, Margin = new Thickness(0, 0, 8, 0), IsEnabled = false };
        _remove.Click += (_, _) => DialogResult = true;
        var cancel = new Button { Content = "Cancel", IsCancel = true, IsDefault = true, MinWidth = 75 };
        AutomationProperties.SetAutomationId(_remove, "Remove");
        AutomationProperties.SetAutomationId(cancel, "Cancel");
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        buttons.Children.Add(_remove);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;

        _age.SelectionChanged += (_, _) => Search();
        Loaded += (_, _) =>
        {
            _age.Focus();
            Search();
        };
    }

    /// <summary>The items to remove, after the user clicks Remove. Kept items are never selected.</summary>
    public IReadOnlyList<ConanUnusedItem> SelectedItems =>
        _rows.Where(row => row.Box.IsChecked == true && !row.Item.Kept).Select(row => row.Item).ToList();

    /// <summary>The bytes that the removal of <see cref="SelectedItems"/> frees, as far as the dialog knows them.</summary>
    public long SelectedBytes => _rows.Where(row => row.Box.IsChecked == true && !row.Item.Kept).Sum(row => row.Bytes ?? 0);

    protected override void OnClosing(CancelEventArgs e)
    {
        _closing.Cancel();
        _search.Cancel();
        base.OnClosing(e);
    }

    private void Search()
    {
        _search.Cancel();
        _search = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        var cancellationToken = _search.Token;
        if (_age.SelectedItem is not ConanLruAge age) return;
        _jtf.RunAsync(() => SearchAsync(age, cancellationToken)).FileAndForget("VsConan/RemoveUnusedSearch");
    }

    private async Task SearchAsync(ConanLruAge age, CancellationToken cancellationToken)
    {
        await _jtf.SwitchToMainThreadAsync(cancellationToken);
        _rows.Clear();
        _list.Children.Clear();
        _status.Text = $"Finding the packages that were not used for {age.Label}...";
        Update();

        IReadOnlyList<ConanUnusedItem> items;
        try
        {
            items = await _find(age, cancellationToken);
            await _jtf.SwitchToMainThreadAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            await _jtf.SwitchToMainThreadAsync();
            if (cancellationToken.IsCancellationRequested) return;
            _status.Text = ex is Win32Exception
                ? $"Could not run 'conan': {ex.Message}. Make sure that Conan 2 is installed and on PATH."
                : "Conan could not find the unused packages:\n" + ex.Message;
            return;
        }

        foreach (var item in items)
        {
            var row = new Row(item);
            row.Box.Checked += (_, _) => Update();
            row.Box.Unchecked += (_, _) => Update();
            _rows.Add(row);
            _list.Children.Add(row.Box);
        }

        var kept = items.Count(item => item.Kept);
        _status.Text = items.Count == 0
            ? $"All the packages in the cache were used in the last {age.Label}."
            : $"{Count(items.Count, "item")} not used for {age.Label}."
                + (kept == 0 ? string.Empty : $" The open folder uses {kept} of them, so VsConan keeps them.");
        Update();

        // Measure the items a few at a time: each one needs a Conan command.
        using var gate = new SemaphoreSlim(ParallelSizes);
        await Task.WhenAll(_rows.Where(row => !row.Item.Kept).Select(async row =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var bytes = await _sizeOf(row.Item, cancellationToken).ConfigureAwait(false);
                await _jtf.SwitchToMainThreadAsync(cancellationToken);
                row.SetBytes(bytes);
                Update();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await _jtf.SwitchToMainThreadAsync();
                if (!cancellationToken.IsCancellationRequested) row.SetBytes(null);
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    private void Update()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var selected = _rows.Where(row => row.Box.IsChecked == true && !row.Item.Kept).ToList();
        _remove.IsEnabled = selected.Count > 0;
        if (selected.Count == 0)
        {
            _total.Text = _rows.Any(row => !row.Item.Kept) ? "Select the items to remove." : string.Empty;
            return;
        }

        var unknown = selected.Count(row => row.Bytes is null);
        _total.Text = $"Selected: {Count(selected.Count, "item")}, {ConanCacheSizes.Format(selected.Sum(row => row.Bytes ?? 0))}"
            + (unknown == 0 ? "." : $", and {Count(unknown, "item")} not measured yet.");
        _remove.Content = $"_Remove {Count(selected.Count, "Item")}";
    }

    private static string Count(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    /// <summary>A check box for one unused item. Its text has short revisions. Its tooltip and automation name have the full item.</summary>
    private sealed class Row
    {
        private readonly TextBlock _size;

        public Row(ConanUnusedItem item)
        {
            Item = item;
            var text = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, Text = Describe(item) };
            _size = new TextBlock { Margin = new Thickness(12, 0, 0, 0), Text = item.Kept ? "kept" : "..." };
            var content = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(_size, Dock.Right);
            content.Children.Add(_size);
            content.Children.Add(text);
            Box = new CheckBox
            {
                Content = content,
                IsChecked = !item.Kept,
                IsEnabled = !item.Kept,
                ToolTip = item.Item.ToString(),
                Margin = new Thickness(0, 2, 0, 2),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            AutomationProperties.SetName(Box, item.Item + (item.Kept ? " (kept)" : string.Empty));
        }

        public ConanUnusedItem Item { get; }

        public CheckBox Box { get; }

        public long? Bytes { get; private set; }

        public void SetBytes(long? bytes)
        {
            Bytes = bytes;
            _size.Text = bytes is { } value ? ConanCacheSizes.Format(value) : "size not known";
        }

        private static string Describe(ConanUnusedItem unused)
        {
            var item = unused.Item;
            static string Short(string? id) => id is { Length: > 8 } ? id.Substring(0, 8) : id ?? string.Empty;
            var text = $"{item.Reference}#{Short(item.RecipeRevision)}";
            if (unused.IsRecipe)
            {
                text += unused.Packages.Count switch
                {
                    0 => "  (recipe revision)",
                    1 => "  (recipe revision and 1 binary)",
                    var count => $"  (recipe revision and {count} binaries)",
                };
            }
            else
            {
                text += $":{Short(item.PackageId)}#{Short(item.PackageRevision)}  (binary)";
            }

            return unused.Kept ? text + " - used by the open folder" : text;
        }
    }
}
