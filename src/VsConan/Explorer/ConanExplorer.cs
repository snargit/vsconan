using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TaskStatusCenter;
using Microsoft.VisualStudio.Threading;
using VsConan.Core;
using Task = System.Threading.Tasks.Task;

namespace VsConan.Explorer;

/// <summary>
/// The state and the actions of the Conan Explorer tool window: the local cache as a tree of recipe
/// names, references, recipe revisions, packages and package revisions, the details of the
/// selected node, and the commands on the selection. Conan runs in the open folder, as for the
/// other VsConan commands, so a .conanrc there selects the Conan home. With no folder open, it
/// runs in the user's profile folder. Members that are not async are for the UI thread.
/// </summary>
internal sealed class ConanExplorer : ObservableObject, IExplorerNodeOwner
{
    private const string ConanExecutable = "conan";

    private readonly AsyncPackage _package;
    private readonly ConanOutputPane _output;
    private readonly ConanController _controller;
    private readonly Dictionary<string, ExplorerNode> _names = new(StringComparer.Ordinal);

    private string? _folder;
    private string? _home;
    private string? _search;
    private bool _started;
    private bool _removing;
    private CancellationTokenSource _refresh = new();
    private CancellationTokenSource _details = new();
    private IReadOnlyList<ExplorerNode> _selection = Array.Empty<ExplorerNode>();
    private ExplorerNode? _primary;
    private NodeDetails? _detailsContent;
    private string _homeText = "Conan home: (not known yet)";
    private string _statusText = string.Empty;
    private string? _errorText;

    public ConanExplorer(AsyncPackage package, ConanOutputPane output, ConanController controller)
    {
        _package = package;
        _output = output;
        _controller = controller;
        _controller.CacheMayHaveChanged += () => _package.JoinableTaskFactory.RunAsync(RefreshIfStartedAsync).FileAndForget("VsConan/ExplorerRefresh");
    }

    /// <summary>The recipe names that match the search.</summary>
    public ObservableCollection<ExplorerNode> Roots { get; } = new();

    public string HomeText
    {
        get => _homeText;
        private set => Set(ref _homeText, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    /// <summary>A problem to show above the tree, such as Conan not on PATH. Null when there is none.</summary>
    public string? ErrorText
    {
        get => _errorText;
        private set => Set(ref _errorText, value);
    }

    public NodeDetails? Details
    {
        get => _detailsContent;
        private set => Set(ref _detailsContent, value);
    }

    public IReadOnlyList<ExplorerNode> Selection => _selection;

    /// <summary>The number of references that match the search, for the search box.</summary>
    public uint MatchCount => (uint)Roots.Sum(name => name.Children.Count);

    private ConanCli Cli => new(ConanExecutable, _folder ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>Loads the cache the first time the window shows.</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        _package.JoinableTaskFactory.RunAsync(RefreshAsync).FileAndForget("VsConan/ExplorerRefresh");
    }

    /// <summary>A folder opened (or null: it closed). Its .conanrc can select another Conan home.</summary>
    public void SetFolder(string? folder)
    {
        _folder = string.IsNullOrEmpty(folder) ? null : folder;
        _package.JoinableTaskFactory.RunAsync(RefreshIfStartedAsync).FileAndForget("VsConan/ExplorerRefresh");
    }

    private async Task RefreshIfStartedAsync()
    {
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (_started) await RefreshAsync();
    }

    /// <summary>
    /// Lists the cache again. Nodes for items that are still in the cache keep their expanded state,
    /// and expanded nodes load their children again.
    /// </summary>
    public async Task RefreshAsync()
    {
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        _refresh.Cancel();
        _refresh = CancellationTokenSource.CreateLinkedTokenSource(_package.DisposalToken);
        var cancellationToken = _refresh.Token;
        var cli = Cli;
        StatusText = "Reading the Conan cache...";

        try
        {
            var (home, references) = await Task.Run(async () =>
            {
                var conanHome = await cli.ConfigHomeAsync(cancellationToken).ConfigureAwait(false);
                return (conanHome, await cli.ListReferencesAsync(cancellationToken).ConfigureAwait(false));
            }, cancellationToken);

            await _package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            ErrorText = null;
            HomeText = "Conan home: " + home;
            if (!string.Equals(home, _home, StringComparison.OrdinalIgnoreCase))
            {
                // Another cache: nothing in the tree applies.
                _home = home;
                _names.Clear();
                Roots.Clear();
                SetSelection(null, Array.Empty<ExplorerNode>());
            }

            MergeReferences(references);
            ApplySearch(_search);
            StatusText = references.Count == 1 ? "1 reference" : $"{references.Count} references";
            PruneSelection(showDetails: true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
            StatusText = string.Empty;
            ErrorText = Describe(ex);
        }
    }

    private void MergeReferences(IReadOnlyList<string> references)
    {
        var groups = ConanPackageList.GroupByName(references);
        foreach (var name in _names.Keys.Except(groups.Select(group => group.Key)).ToList())
        {
            _names.Remove(name);
        }

        foreach (var group in groups)
        {
            if (!_names.TryGetValue(group.Key, out var nameNode))
            {
                nameNode = _names[group.Key] = ExplorerNode.Name(group.Key);
            }

            var fresh = group.Value.Select(reference => ExplorerNode.Reference(this, reference, ct => LoadRecipeRevisionsAsync(reference, ct))).ToList();
            var all = new ObservableCollection<ExplorerNode>(nameNode.AllReferences);
            ExplorerNode.Merge(all, fresh);
            nameNode.AllReferences.Clear();
            nameNode.AllReferences.AddRange(all);
        }
    }

    /// <summary>Shows the references that match <paramref name="search"/> (see <see cref="ConanPackageList.Matches"/>).</summary>
    public void ApplySearch(string? search)
    {
        _search = string.IsNullOrWhiteSpace(search) ? null : search;
        var names = new List<ExplorerNode>();
        foreach (var name in _names.Values.OrderBy(node => node.Key, StringComparer.OrdinalIgnoreCase))
        {
            var references = name.AllReferences.Where(node => ConanPackageList.Matches(node.Key, _search)).ToList();
            if (references.Count == 0) continue;

            ExplorerNode.Merge(name.Children, references);
            if (_search is not null) name.IsExpanded = true;
            names.Add(name);
        }

        ExplorerNode.Merge(Roots, names);
        RaisePropertyChanged(nameof(MatchCount));
    }

    void IExplorerNodeOwner.OnExpanded(ExplorerNode node)
    {
        if (node.Loader is null || node.IsLoaded || node.IsLoading) return;

        node.IsLoading = true;
        var cancellationToken = _refresh.Token;
        _package.JoinableTaskFactory.RunAsync(async () =>
        {
            IReadOnlyList<ExplorerNode> children;
            try
            {
                children = await Task.Run(() => node.Loader(cancellationToken), cancellationToken);
                if (children.Count == 0)
                {
                    children = new[] { ExplorerNode.Message(EmptyText(node.Kind), KnownMonikers.StatusInformation) };
                }
            }
            catch (OperationCanceledException)
            {
                await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
                node.IsLoading = false;

                // A refresh cancelled the load: load again for the refresh, unless VS is closing.
                if (node.IsExpanded && !_package.DisposalToken.IsCancellationRequested)
                {
                    ((IExplorerNodeOwner)this).OnExpanded(node);
                }

                return;
            }
            catch (Exception ex)
            {
                children = new[] { ExplorerNode.Message(Describe(ex), KnownMonikers.StatusError) };
            }

            await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
            node.IsLoading = false;
            node.IsLoaded = true;
            node.MergeChildren(children);
            PruneSelection(showDetails: false);
        }).FileAndForget("VsConan/ExplorerExpand");
    }

    private static string EmptyText(NodeKind kind) => kind switch
    {
        NodeKind.Reference => "No recipe revisions",
        NodeKind.RecipeRevision => "No packages (binaries) for this revision",
        _ => "No package revisions",
    };

    private async Task<IReadOnlyList<ExplorerNode>> LoadRecipeRevisionsAsync(string reference, CancellationToken cancellationToken)
    {
        var revisions = await Cli.ListRecipeRevisionsAsync(reference, cancellationToken).ConfigureAwait(false);
        return revisions
            .Select((revision, index) =>
            {
                var item = new ConanCacheItem(reference, revision.Id);
                return ExplorerNode.RecipeRevision(this, item, revision, index == 0, ct => LoadPackagesAsync(item, ct));
            })
            .ToList();
    }

    private async Task<IReadOnlyList<ExplorerNode>> LoadPackagesAsync(ConanCacheItem recipeRevision, CancellationToken cancellationToken)
    {
        var packages = await Cli.ListPackagesAsync(recipeRevision, cancellationToken).ConfigureAwait(false);
        return packages
            .Select(package =>
            {
                var item = recipeRevision.WithPackageId(package.PackageId);
                return ExplorerNode.PackageNode(this, item, package, ct => LoadPackageRevisionsAsync(item, ct));
            })
            .ToList();
    }

    private async Task<IReadOnlyList<ExplorerNode>> LoadPackageRevisionsAsync(ConanCacheItem package, CancellationToken cancellationToken)
    {
        var revisions = await Cli.ListPackageRevisionsAsync(package, cancellationToken).ConfigureAwait(false);
        return revisions
            .Select((revision, index) => ExplorerNode.PackageRevision(package.WithPackageRevision(revision.Id), revision, index == 0))
            .ToList();
    }

    /// <summary>
    /// Sets the selection: <paramref name="primary"/> is the focused node, which the details pane
    /// shows, and <paramref name="selection"/> has all the selected nodes.
    /// </summary>
    public void SetSelection(ExplorerNode? primary, IReadOnlyList<ExplorerNode> selection)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        foreach (var node in _selection) node.IsInSelection = false;
        _selection = selection.Where(node => node.IsCacheItem).Distinct().ToList();
        foreach (var node in _selection) node.IsInSelection = true;

        _primary = primary;
        ShowDetails(primary);
        UpdateCommandUI();
    }

    /// <summary>
    /// Makes Visual Studio query the state of the commands again. Without this, the toolbar can show the
    /// old state until the next user input, for example after automation changes the selection, or after a removal.
    /// </summary>
    private static void UpdateCommandUI()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (Package.GetGlobalService(typeof(SVsUIShell)) is IVsUIShell shell)
        {
            shell.UpdateCommandUI(0);
        }
    }

    /// <summary>Takes the nodes that are no longer in the tree (for example, removed items) out of the selection.</summary>
    private void PruneSelection(bool showDetails)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var inTree = new HashSet<ExplorerNode>(ExplorerNode.Visible(Roots));
        var primary = _primary is not null && inTree.Contains(_primary) ? _primary : null;
        if (primary != _primary || _selection.Any(node => !inTree.Contains(node)))
        {
            SetSelection(primary, _selection.Where(inTree.Contains).ToList());
        }
        else if (showDetails)
        {
            ShowDetails(_primary);
        }
    }

    private void ShowDetails(ExplorerNode? node)
    {
        _details.Cancel();
        _details = CancellationTokenSource.CreateLinkedTokenSource(_package.DisposalToken);
        if (_selection.Count > 1)
        {
            Details = new NodeDetails(
                $"{_selection.Count} items selected", string.Empty,
                new[] { new DetailSection("Selection", _selection.Select(selected => new DetailRow(KindText(selected.Kind), Describe(selected)))) });
            return;
        }

        if (node is null || !node.IsCacheItem)
        {
            Details = null;
            return;
        }

        var folders = new List<(DetailRow Row, ConanCacheItem Item, string? Folder)>();
        DetailRow Folder(string name, ConanCacheItem item, string? folder)
        {
            var row = new DetailRow(name, "...", isFolder: true);
            folders.Add((row, item, folder));
            return row;
        }

        var sections = new List<DetailSection>();
        var item = node.Item;
        switch (node.Kind)
        {
            case NodeKind.Name:
                sections.Add(new DetailSection("References", node.Children.Where(child => child.IsCacheItem).Select(child => new DetailRow("Reference", child.Key))));
                break;
            case NodeKind.Reference:
                sections.Add(new DetailSection("Recipe", ReferenceRows(item!)));
                sections.Add(new DetailSection("Folders of the latest revision", new[] { Folder("Recipe", item!, null) }));
                break;
            case NodeKind.RecipeRevision:
                sections.Add(new DetailSection("Recipe revision", ReferenceRows(item!).Concat(RevisionRows(node))));
                sections.Add(new DetailSection("Folders", new[]
                {
                    Folder("Recipe", item!, null),
                    Folder("Exported sources", item!, "export_source"),
                    Folder("Sources", item!, "source"),
                }));
                break;
            case NodeKind.Package:
                sections.Add(new DetailSection("Package", ReferenceRows(item!).Concat(new[]
                {
                    new DetailRow("Recipe revision", item!.RecipeRevision!),
                    new DetailRow("Package ID", item.PackageId!),
                })));
                sections.Add(new DetailSection("Settings", node.Package!.Settings.Select(pair => new DetailRow(pair.Key, pair.Value))));
                sections.Add(new DetailSection("Options", node.Package.Options.Select(pair => new DetailRow(pair.Key, pair.Value))));
                sections.Add(new DetailSection("Requirements in the package ID", node.Package.Requires.Select(require => new DetailRow("Requires", require))));
                sections.Add(new DetailSection("Folders of the latest revision", new[] { Folder("Package", item, null) }));
                break;
            case NodeKind.PackageRevision:
                sections.Add(new DetailSection("Package revision", ReferenceRows(item!).Concat(new[]
                {
                    new DetailRow("Recipe revision", item!.RecipeRevision!),
                    new DetailRow("Package ID", item.PackageId!),
                }).Concat(RevisionRows(node))));
                sections.Add(new DetailSection("Folders", new[]
                {
                    Folder("Package", item, null),
                    Folder("Build", item, "build"),
                }));
                break;
        }

        Details = new NodeDetails(node.Kind == NodeKind.Name ? node.Key : item!.ToString(), KindText(node.Kind), sections);
        if (folders.Count > 0)
        {
            var size = node.Kind is NodeKind.Package or NodeKind.PackageRevision ? new DetailRow("Size", "...") : null;
            if (size is not null) Details.Sections.Last().Rows.Add(size);
            _package.JoinableTaskFactory.RunAsync(() => FillFoldersAsync(node, folders, size, _details.Token)).FileAndForget("VsConan/ExplorerDetails");
        }
    }

    private static IEnumerable<DetailRow> ReferenceRows(ConanCacheItem item)
    {
        yield return new DetailRow("Reference", item.Reference);
    }

    private static IEnumerable<DetailRow> RevisionRows(ExplorerNode node)
    {
        yield return new DetailRow("Revision", node.Revision!.Id);
        if (node.Revision.Timestamp is { } timestamp)
        {
            yield return new DetailRow("Created", timestamp.ToLocalTime().ToString("f", CultureInfo.CurrentCulture));
        }

        yield return new DetailRow("Latest", node.IsLatest ? "Yes" : "No");
    }

    private async Task FillFoldersAsync(
        ExplorerNode node, List<(DetailRow Row, ConanCacheItem Item, string? Folder)> folders, DetailRow? size, CancellationToken cancellationToken)
    {
        var cli = Cli;
        foreach (var (row, item, folder) in folders)
        {
            string text;
            var exists = false;
            try
            {
                var path = await CachedAsync(node, "path:" + folder, () => cli.CachePathAsync(item, folder, cancellationToken));
                exists = Directory.Exists(path);
                text = exists ? path : path + " (not present)";
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                text = Describe(ex);
            }

            await _package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            row.Value = text;
            row.CanOpen = exists;
        }

        if (size is null) return;

        var packageFolder = folders[0].Row;
        if (!packageFolder.CanOpen)
        {
            size.Value = "-";
            return;
        }

        var folderPath = packageFolder.Value;
        try
        {
            var bytes = await CachedAsync(node, "size", () => Task.Run(() => FolderSize(folderPath).ToString(CultureInfo.InvariantCulture), cancellationToken));
            await _package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            size.Value = FormatSize(long.Parse(bytes, CultureInfo.InvariantCulture));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            size.Value = ex.Message;
        }
    }

    private async Task<string> CachedAsync(ExplorerNode node, string key, Func<Task<string>> get)
    {
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (node.CachedValues.TryGetValue(key, out var value)) return value;

        value = await Task.Run(get);
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        node.CachedValues[key] = value;
        return value;
    }

    private static long FolderSize(string folder) =>
        new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(file => file.Length);

    internal static string FormatSize(long bytes)
    {
        string[] units = { "bytes", "KB", "MB", "GB", "TB" };
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} bytes" : value.ToString(value < 10 ? "0.0" : "0", CultureInfo.CurrentCulture) + " " + units[unit];
    }

    private static string KindText(NodeKind kind) => kind switch
    {
        NodeKind.Name => "Recipe name",
        NodeKind.Reference => "Recipe",
        NodeKind.RecipeRevision => "Recipe revision",
        NodeKind.Package => "Package (binary)",
        NodeKind.PackageRevision => "Package revision",
        _ => string.Empty,
    };

    private static string Describe(ExplorerNode node) => node.Kind == NodeKind.Name ? node.Key : node.Item!.ToString();

    // The commands. The selection is a node of each kind, in any mix.

    public bool CanRemove => !_removing && _selection.Count > 0;

    public bool CanOpenFolder => _selection.Count == 1 && _selection[0].Kind != NodeKind.Name;

    public bool CanCopyReference => _selection.Count > 0;

    /// <summary>Copies the references of the selected items, one on each line.</summary>
    public void CopyReference()
    {
        if (!CanCopyReference) return;
        Clipboard.SetText(string.Join(Environment.NewLine, _selection.Select(Describe)));
    }

    /// <summary>Opens the cache folder of the selected item (the export folder of a recipe) in File Explorer.</summary>
    public async Task OpenFolderAsync()
    {
        var path = await SelectedFolderAsync();
        if (path is not null)
        {
            OpenPath(path);
        }
    }

    public async Task CopyPathAsync()
    {
        var path = await SelectedFolderAsync();
        if (path is not null)
        {
            await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
            Clipboard.SetText(path);
        }
    }

    public void OpenPath(string path)
    {
        if (!Directory.Exists(path)) return;
        Process.Start(new ProcessStartInfo("explorer.exe", "\"" + path + "\"") { UseShellExecute = false });
    }

    private async Task<string?> SelectedFolderAsync()
    {
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (!CanOpenFolder) return null;

        var node = _selection[0];
        var cli = Cli;
        try
        {
            var path = await CachedAsync(node, "path:", () => cli.CachePathAsync(node.Item!, null, _package.DisposalToken));
            if (Directory.Exists(path)) return path;
            await ShowMessageAsync($"The folder '{path}' does not exist.", OLEMSGICON.OLEMSGICON_INFO);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await ShowMessageAsync(Describe(ex), OLEMSGICON.OLEMSGICON_WARNING);
        }

        return null;
    }

    /// <summary>
    /// Removes the selected items from the cache, after the user confirms. A recipe name removes all
    /// its references that the tree shows. Progress shows in the Task Status Center, where the user
    /// can cancel it, and Conan's log goes to the Conan output pane.
    /// </summary>
    public async Task RemoveAsync()
    {
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (!CanRemove) return;

        if (_controller.IsBusy)
        {
            await ShowMessageAsync("VsConan is installing or building the open folder. Try again when it finishes.", OLEMSGICON.OLEMSGICON_INFO);
            return;
        }

        var items = ConanCacheItem.WithoutContained(_selection.SelectMany(node => node.Kind == NodeKind.Name
            ? node.Children.Where(child => child.IsCacheItem).Select(child => child.Item!)
            : new[] { node.Item! }));
        if (items.Count == 0) return;

        const int listed = 15;
        var list = string.Join(Environment.NewLine, items.Take(listed).Select(item => "    " + item));
        if (items.Count > listed) list += Environment.NewLine + $"    and {items.Count - listed} more";
        var question = (items.Count == 1
                ? "Remove this item from the Conan cache, with all its revisions and packages?"
                : $"Remove these {items.Count} items from the Conan cache, with all their revisions and packages?")
            + Environment.NewLine + Environment.NewLine + list + Environment.NewLine + Environment.NewLine
            + "You cannot undo this. Conan downloads or builds the packages again when a project needs them.";
        if (VsShellUtilities.ShowMessageBox(_package, question, "Conan Explorer", OLEMSGICON.OLEMSGICON_WARNING,
                OLEMSGBUTTON.OLEMSGBUTTON_OKCANCEL, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_SECOND) != 1)
        {
            return;
        }

        var statusCenter = (IVsTaskStatusCenterService?)await _package.GetServiceAsync(typeof(SVsTaskStatusCenterService));
        var options = default(TaskHandlerOptions);
        options.Title = items.Count == 1 ? "Removing a Conan cache item" : $"Removing {items.Count} Conan cache items";
        options.ActionsAfterCompletion = CompletionActions.None;
        var progress = default(TaskProgressData);
        progress.CanBeCanceled = true;
        var handler = statusCenter?.PreRegister(options, progress);

        _removing = true;
        UpdateCommandUI();
        var work = RemoveItemsAsync(items, handler);
        handler?.RegisterTask(work);
        await work;
    }

    private async Task RemoveItemsAsync(IReadOnlyList<ConanCacheItem> items, ITaskHandler? handler)
    {
        var cancellationToken = handler?.UserCancellation ?? _package.DisposalToken;
        var cli = Cli;
        var removed = 0;
        try
        {
            await TaskScheduler.Default;
            foreach (var item in items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                handler?.Progress.Report(new TaskProgressData
                {
                    ProgressText = item.ToString(),
                    PercentComplete = removed * 100 / items.Count,
                    CanBeCanceled = true,
                });
                _output.WriteLine($"Conan Explorer: removing {item} from the Conan cache.");
                await cli.RemoveAsync(item, _output.WriteLine, cancellationToken).ConfigureAwait(false);
                removed++;
            }
        }
        catch (OperationCanceledException)
        {
            _output.WriteLine($"Conan Explorer: removal cancelled after {removed} of {items.Count} items.");
        }
        catch (Exception ex)
        {
            _output.WriteLine("Conan Explorer: " + Describe(ex));
            await _output.ActivateAsync();
            await ShowMessageAsync($"Conan could not remove all the items. {removed} of {items.Count} were removed. See the Conan output pane.", OLEMSGICON.OLEMSGICON_WARNING);
        }
        finally
        {
            await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
            _removing = false;
            UpdateCommandUI();
            await RefreshAsync();
        }
    }

    private async Task ShowMessageAsync(string text, OLEMSGICON icon)
    {
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        VsShellUtilities.ShowMessageBox(_package, text, "Conan Explorer", icon, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
    }

    private static string Describe(Exception ex) => ex switch
    {
        Win32Exception => $"Could not run '{ConanExecutable}': {ex.Message}. Make sure that Conan 2 is installed and on PATH.",
        _ => ex.Message,
    };
}
