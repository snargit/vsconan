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
/// The state and the actions of the Conan Explorer tool window, the details of the selected node,
/// and the commands on the selection. The tree has four groups:
/// <list type="bullet">
/// <item>This Folder: for a Conan project, the dependency graph of the last install of each host
/// profile, from .vs/VsConan/graphs.json (see <see cref="InstallGraphStore"/>).</item>
/// <item>Profiles: the profiles in the Conan home.</item>
/// <item>Remotes: the remotes in the Conan home, and the user that Conan has for each one.</item>
/// <item>Local Cache: recipe names, references, recipe revisions, packages and package revisions.</item>
/// </list>
/// Conan runs in the open folder, as for the other VsConan commands, so a .conanrc there selects
/// the Conan home. With no folder open, it runs in the user's profile folder. Members that are not
/// async are for the UI thread.
/// </summary>
internal sealed partial class ConanExplorer : ObservableObject, IExplorerNodeOwner
{
    private const string ConanExecutable = "conan";

    private readonly AsyncPackage _package;
    private readonly ConanOutputPane _output;
    private readonly ConanController _controller;
    private readonly ConanCacheMeter _cacheMeter;
    private readonly Dictionary<string, ExplorerNode> _names = new(StringComparer.Ordinal);
    private readonly ExplorerNode _folderGroup;
    private readonly ExplorerNode _profilesGroup;
    private readonly ExplorerNode _remotesGroup;
    private readonly ExplorerNode _cacheGroup;

    private string? _folder;
    private string? _home;
    private FolderInfo? _folderInfo;
    private int _referenceCount;
    private string? _search;
    private bool _started;
    private bool _removing;
    private CancellationTokenSource _refresh = new();
    private CancellationTokenSource _details = new();
    private IReadOnlyList<ExplorerNode> _selection = Array.Empty<ExplorerNode>();
    private ExplorerNode? _primary;
    private NodeDetails? _detailsContent;
    private string _homeText = "Conan home: (not known yet)";
    private string? _statusText;
    private string? _errorText;

    public ConanExplorer(AsyncPackage package, ConanOutputPane output, ConanController controller, ConanCacheMeter cacheMeter)
    {
        _package = package;
        _output = output;
        _controller = controller;
        _cacheMeter = cacheMeter;
        _folderGroup = ExplorerNode.Group(this, "group:folder", "This Folder", KnownMonikers.FolderOpened);
        _profilesGroup = ExplorerNode.Group(this, "group:profiles", "Profiles", KnownMonikers.Settings);
        _remotesGroup = ExplorerNode.Group(this, "group:remotes", "Remotes", KnownMonikers.CloudGroup);
        _cacheGroup = ExplorerNode.Group(this, "group:cache", "Local Cache", KnownMonikers.Cache);
        Roots.Add(_profilesGroup);
        Roots.Add(_remotesGroup);
        Roots.Add(_cacheGroup);
        _controller.CacheMayHaveChanged += () => _package.JoinableTaskFactory.RunAsync(RefreshIfStartedAsync).FileAndForget("VsConan/ExplorerRefresh");
        _cacheMeter.Changed += OnCacheMeterChanged;
    }

    /// <summary>The groups: This Folder (for a Conan project only), Profiles and Local Cache.</summary>
    public ObservableCollection<ExplorerNode> Roots { get; } = new();

    public string HomeText
    {
        get => _homeText;
        private set => Set(ref _homeText, value);
    }

    /// <summary>Progress text above the tree, such as "Reading the Conan cache...". Null when there is none.</summary>
    public string? StatusText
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
    public uint MatchCount => (uint)_cacheGroup.Children.Where(name => name.Kind == NodeKind.Name).Sum(name => name.Children.Count);

    private ConanCli Cli => new(ConanExecutable, _folder ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>Loads the cache the first time the window shows.</summary>
    public void Start()
    {
        if (_started) return;
        _started = true;
        _package.JoinableTaskFactory.RunAsync(() => RefreshAsync(cacheChanged: false)).FileAndForget("VsConan/ExplorerRefresh");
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
        if (_started) await RefreshAsync(cacheChanged: false);
    }

    /// <summary>
    /// Reads the install graphs of the folder, the profiles and the cache again. Nodes for items that
    /// are still there keep their expanded state, and expanded nodes load their children again.
    /// The Refresh command also records that the cache changed, because a Conan command in a terminal can change it.
    /// </summary>
    public Task RefreshAsync() => RefreshAsync(cacheChanged: true);

    /// <param name="cacheChanged">True if the disk use of the cache is not current after the refresh.</param>
    private async Task RefreshAsync(bool cacheChanged)
    {
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        _refresh.Cancel();
        _refresh = CancellationTokenSource.CreateLinkedTokenSource(_package.DisposalToken);
        var cancellationToken = _refresh.Token;
        var cli = Cli;
        var folder = _folder;
        StatusText = "Reading the Conan cache...";

        // The folder does not need Conan, so show it even if Conan fails.
        var folderInfo = await Task.Run(() => ReadFolder(folder), cancellationToken);
        _folderInfo = folderInfo;
        ShowFolder(folderInfo);

        try
        {
            var (home, storage, profiles, remotes, references) = await Task.Run(async () =>
            {
                var conanHome = await cli.ConfigHomeAsync(cancellationToken).ConfigureAwait(false);
                string? storageFolder;
                try
                {
                    storageFolder = await cli.CacheStorageFolderAsync(conanHome, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    storageFolder = null;
                }

                IReadOnlyList<ExplorerNode> profileNodes;
                try
                {
                    profileNodes = (await cli.ListProfilesAsync(cancellationToken).ConfigureAwait(false)).Select(ExplorerNode.Profile).ToList();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    profileNodes = new[] { ExplorerNode.Message(Describe(ex), KnownMonikers.StatusError) };
                }

                IReadOnlyList<ExplorerNode> remoteNodes;
                try
                {
                    var list = await cli.ListRemotesAsync(cancellationToken).ConfigureAwait(false);
                    remoteNodes = list.Count == 0
                        ? new[] { ExplorerNode.Message("No remotes. Use 'conan remote add' to add one.", KnownMonikers.StatusInformation) }
                        : list.Select(ExplorerNode.RemoteNode).ToList();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    remoteNodes = new[] { ExplorerNode.Message(Describe(ex), KnownMonikers.StatusError) };
                }

                return (conanHome, storageFolder, profileNodes, remoteNodes, await cli.ListReferencesAsync(cancellationToken).ConfigureAwait(false));
            }, cancellationToken);

            await _package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            ErrorText = null;
            HomeText = "Conan home: " + home;
            _storage = storage;
            if (cacheChanged && storage is not null) _cacheMeter.Invalidate(storage);
            if (!string.Equals(home, _home, StringComparison.OrdinalIgnoreCase))
            {
                // Another Conan home: nothing in the cache, the profiles or the remotes applies.
                _home = home;
                _names.Clear();
                _cacheGroup.Children.Clear();
                _profilesGroup.Children.Clear();
                _remotesGroup.Children.Clear();
                PruneSelection(showDetails: false);
            }

            _profilesGroup.MergeChildren(profiles);
            var profileCount = profiles.Count(node => node.Kind == NodeKind.Profile);
            _profilesGroup.SetDetail(profileCount == 0 && profiles.Count > 0 ? null : ExplorerNode.Count(profileCount, "profile"));

            _remotesGroup.MergeChildren(remotes);
            var remoteCount = remotes.Count(node => node.Kind == NodeKind.Remote);
            _remotesGroup.SetDetail(remoteCount == 0 ? null : ExplorerNode.Count(remoteCount, "remote"));

            MergeReferences(references);
            _referenceCount = references.Count;
            ApplySearch(_search);
            StatusText = null;
            PruneSelection(showDetails: true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
            StatusText = null;
            ErrorText = Describe(ex);
        }
    }

    /// <summary>The Conan project of the open folder, its settings and its install graphs.</summary>
    private sealed class FolderInfo
    {
        public FolderInfo(ConanProject project, VsConanSettings settings, InstallGraphStore graphs)
        {
            Project = project;
            Settings = settings;
            Graphs = graphs;
        }

        public ConanProject Project { get; }

        public VsConanSettings Settings { get; }

        public InstallGraphStore Graphs { get; }
    }

    private static FolderInfo? ReadFolder(string? folder)
    {
        var project = folder is null ? null : ConanProject.Find(folder);
        if (project is null) return null;

        VsConanSettings settings;
        try
        {
            settings = VsConanSettings.Load(project.RootDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
        {
            settings = new VsConanSettings();
        }

        return new FolderInfo(project, settings, InstallGraphStore.Load(project.RootDirectory));
    }

    /// <summary>Shows This Folder for a Conan project, with a node for each host profile, or takes it away.</summary>
    private void ShowFolder(FolderInfo? info)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var groups = new List<ExplorerNode>();
        if (info is not null)
        {
            groups.Add(_folderGroup);
            _folderGroup.SetDetail(Path.GetFileName(info.Project.RootDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
            _folderGroup.MergeChildren(FolderNodes(info));
        }

        groups.Add(_profilesGroup);
        groups.Add(_remotesGroup);
        groups.Add(_cacheGroup);
        ExplorerNode.Merge(Roots, groups);
        PruneSelection(showDetails: true);
    }

    private IReadOnlyList<ExplorerNode> FolderNodes(FolderInfo info)
    {
        if (info.Project.BuildsPackagesSeparately)
        {
            return new[]
            {
                ExplorerNode.Message("Conan does not report the dependency graph of a workspace whose packages build separately.", KnownMonikers.StatusInformation),
            };
        }

        var profiles = info.Settings.HostProfiles.Distinct(StringComparer.Ordinal).ToList();
        if (profiles.Count == 0)
        {
            return new[] { ExplorerNode.Message("Not installed. Use Tools > Conan > Install Dependencies.", KnownMonikers.StatusInformation) };
        }

        return profiles
            .Select(profile =>
            {
                info.Graphs.Profiles.TryGetValue(profile, out var installed);
                return ExplorerNode.InstalledProfile(this, profile, installed, installed?.Graph.Root is { } root
                    ? _ => Task.FromResult(DependencyNodes(installed.Graph, root))
                    : null);
            })
            .ToList();
    }

    /// <summary>The direct dependencies of <paramref name="parent"/> in the graph. Each one loads its own dependencies when it expands.</summary>
    private IReadOnlyList<ExplorerNode> DependencyNodes(InstallGraph graph, InstallGraphNode parent)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var nodes = new List<ExplorerNode>();
        foreach (var requirement in parent.Requires)
        {
            if (graph.Find(requirement.Node) is not { } node) continue;

            var key = "dependency:" + node.Reference + (requirement.Build ? ":build" : string.Empty) + (requirement.Test ? ":test" : string.Empty);
            if (!keys.Add(key)) key += ":" + node.Id;
            nodes.Add(ExplorerNode.Dependency(this, key, node, requirement,
                node.Requires.Count == 0 ? null : _ => Task.FromResult(DependencyNodes(graph, node))));
        }

        return nodes;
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

    /// <summary>
    /// Shows the references in Local Cache that match <paramref name="search"/> (see
    /// <see cref="ConanPackageList.Matches"/>). The search does not apply to This Folder or Profiles.
    /// </summary>
    public void ApplySearch(string? search)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _search = string.IsNullOrWhiteSpace(search) ? null : search;
        var names = new List<ExplorerNode>();
        var matches = 0;
        foreach (var name in _names.Values.OrderBy(node => node.Key, StringComparer.OrdinalIgnoreCase))
        {
            var references = name.AllReferences.Where(node => ConanPackageList.Matches(node.Key, _search)).ToList();
            if (references.Count == 0) continue;

            ExplorerNode.Merge(name.Children, references);
            if (_search is not null) name.IsExpanded = true;
            names.Add(name);
            matches += references.Count;
        }

        if (names.Count == 0 && _home is not null)
        {
            names.Add(ExplorerNode.Message(
                _search is null ? "The cache has no packages." : "No references match the search.", KnownMonikers.StatusInformation));
        }

        _cacheGroup.MergeChildren(names);
        _cacheGroup.SetDetail(_home is null ? null
            : _search is null ? ExplorerNode.Count(_referenceCount, "reference")
            : $"{matches} of {ExplorerNode.Count(_referenceCount, "reference")}");
        RaisePropertyChanged(nameof(MatchCount));
        PruneSelection(showDetails: false);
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
        NodeKind.InstalledProfile => "No dependencies",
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
        _selection = selection.Where(node => node.IsSelectable).Distinct().ToList();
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

        if (node is null || !node.IsSelectable)
        {
            Details = null;
            return;
        }

        switch (node.Kind)
        {
            case NodeKind.Group:
                Details = GroupDetails(node);
                return;
            case NodeKind.InstalledProfile:
                Details = InstalledProfileDetails(node);
                return;
            case NodeKind.Dependency:
                ShowDependencyDetails(node);
                return;
            case NodeKind.Profile:
                ShowProfileDetails(node);
                return;
            case NodeKind.Remote:
                Details = RemoteDetails(node.Remote!);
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

    /// <param name="measure">For Local Cache: true to start a measurement of the cache if the last one is old or not current.</param>
    private NodeDetails GroupDetails(ExplorerNode node, bool measure = true)
    {
        var rows = new List<DetailRow>();
        if (node == _folderGroup && _folderInfo is { } info)
        {
            rows.Add(PathRow("Folder", info.Project.RootDirectory));
            rows.Add(new DetailRow("Kind", info.Project.Kind switch
            {
                ConanProjectKind.Workspace => "Conan workspace",
                ConanProjectKind.WorkspacePackages => "Conan workspace whose packages build separately",
                _ => "Conan project",
            }));
            rows.Add(new DetailRow("Host profiles", info.Settings.HostProfiles.Count == 0 ? "(not selected)" : string.Join(", ", info.Settings.HostProfiles)));
            rows.Add(new DetailRow("Build profile", info.Settings.BuildProfile));
        }
        else if (_home is not null)
        {
            if (node == _profilesGroup)
            {
                rows.Add(PathRow("Folder", Path.Combine(_home, "profiles")));
                rows.Add(new DetailRow("Profiles", node.Children.Count(child => child.Kind == NodeKind.Profile).ToString(CultureInfo.CurrentCulture)));
            }
            else if (node == _remotesGroup)
            {
                rows.Add(PathRow("File", Path.Combine(_home, "remotes.json")));
                rows.Add(new DetailRow("Remotes", node.Children.Count(child => child.Kind == NodeKind.Remote).ToString(CultureInfo.CurrentCulture)));
            }
            else
            {
                rows.Add(PathRow("Conan home", _home));
                if (_storage is not null) rows.Add(PathRow("Storage folder", _storage));
                rows.Add(new DetailRow("References", _referenceCount.ToString(CultureInfo.CurrentCulture)));
            }
        }

        var section = new DetailSection(node.Label, rows);
        return new NodeDetails(node.Label, "Group", node == _cacheGroup && _home is not null
            ? new[] { section, DiskUseSection(measure) }
            : new[] { section });
    }

    /// <summary>
    /// The details of a remote. They never include a password or a token: Conan does not report them,
    /// and <see cref="ConanRemote.Url"/> hides credentials in the URL. UI automation can read this pane.
    /// </summary>
    private static NodeDetails RemoteDetails(ConanRemote remote)
    {
        static string YesNo(bool value) => value ? "Yes" : "No";

        var rows = new List<DetailRow>
        {
            new("URL", remote.Url),
            new("Enabled", YesNo(remote.Enabled)),
            new("Verify SSL", YesNo(remote.VerifySsl)),
        };
        if (remote.RemoteType is { Length: > 0 } type) rows.Add(new DetailRow("Type", type));
        if (remote.ForceAuth) rows.Add(new DetailRow("Log-in", "Before the first request (force_auth)"));
        if (remote.RecipesOnly) rows.Add(new DetailRow("Recipes only", "Yes"));
        if (remote.AllowedPackages is { Count: > 0 } allowed) rows.Add(new DetailRow("Allowed packages", string.Join(", ", allowed)));

        var sections = new List<DetailSection>
        {
            new("Remote", rows),
            new("Log-in", new[]
            {
                new DetailRow("User", remote.User ?? "(anonymous)"),
                new DetailRow("State", remote.User is not null && remote.Authenticated ? "Logged in" : "Not logged in"),
            }),
        };

        var warnings = new List<DetailRow>();
        if (remote.IsUnencrypted)
        {
            warnings.Add(new DetailRow("http", "The URL uses http, so a password and the token go to the server without encryption."));
        }

        if (!remote.VerifySsl)
        {
            warnings.Add(new DetailRow("SSL", "Conan does not verify the server's certificate, so another server can act as this one."));
        }

        if (warnings.Count > 0) sections.Add(new DetailSection("Security", warnings));
        return new NodeDetails(remote.Name, KindText(NodeKind.Remote), sections);
    }

    private static NodeDetails InstalledProfileDetails(ExplorerNode node)
    {
        var rows = new List<DetailRow> { new("Host profile", node.ProfileName!) };
        var sections = new List<DetailSection>();
        if (node.Installed is { } installed)
        {
            var packages = installed.Graph.Packages.ToList();
            rows.Add(new DetailRow("Build profile", installed.BuildProfile));
            rows.Add(new DetailRow("Installed", installed.Installed.ToLocalTime().ToString("f", CultureInfo.CurrentCulture)));
            rows.Add(new DetailRow("Packages", packages.Count.ToString(CultureInfo.CurrentCulture)));
            sections.Add(new DetailSection("Install", rows));
            sections.Add(new DetailSection("Packages by state", packages
                .GroupBy(package => package.State)
                .OrderByDescending(group => group.Count())
                .Select(group => new DetailRow(group.Key.Length == 0 ? "(not known)" : group.Key, group.Count().ToString(CultureInfo.CurrentCulture)))));
        }
        else
        {
            rows.Add(new DetailRow("Installed", "No. Use Tools > Conan > Install Dependencies."));
            sections.Add(new DetailSection("Install", rows));
        }

        return new NodeDetails(node.ProfileName!, KindText(node.Kind), sections);
    }

    private void ShowDependencyDetails(ExplorerNode node)
    {
        var package = node.GraphNode!;
        var requirement = node.Requirement!;
        var rows = new List<DetailRow> { new("Reference", package.Reference) };
        void Add(List<DetailRow> list, string name, string? value)
        {
            if (!string.IsNullOrEmpty(value)) list.Add(new DetailRow(name, value!));
        }

        Add(rows, "Recipe revision", package.RecipeRevision);
        Add(rows, "Package ID", package.PackageId);
        Add(rows, "Package revision", package.PackageRevision);
        Add(rows, "Package type", package.PackageType);
        Add(rows, "License", package.License);
        Add(rows, "Description", package.Description);

        var install = new List<DetailRow>();
        Add(install, "State", package.State);
        Add(install, "Recipe", package.Recipe);
        Add(install, "Recipe remote", package.Remote);
        Add(install, "Binary remote", package.BinaryRemote);
        Add(install, "Context", package.Context);
        install.Add(new DetailRow("Required as", requirement.Build ? "Tool requirement" : requirement.Test ? "Test requirement" : "Requirement"));

        var sections = new List<DetailSection>
        {
            new("Package", rows),
            new("Install", install),
            new("Settings", package.Settings.Select(pair => new DetailRow(pair.Key, pair.Value))),
            new("Options", package.Options.Select(pair => new DetailRow(pair.Key, pair.Value))),
        };

        var folders = new List<(DetailRow Row, ConanCacheItem Item, string? Folder)>();
        DetailRow? size = null;
        if (node.FolderItem is { } item)
        {
            var isPackage = item.PackageId is not null;
            var folder = new DetailRow(isPackage ? "Package" : "Recipe", "...", isFolder: true);
            folders.Add((folder, item, null));
            var folderRows = new List<DetailRow> { folder };
            if (isPackage)
            {
                size = new DetailRow("Size", "...");
                folderRows.Add(size);
            }

            sections.Add(new DetailSection("Folders in the cache", folderRows));
        }
        else if (package.IsEditable)
        {
            sections.Add(new DetailSection("Folders in the cache", new[] { new DetailRow("Package", "(editable: not in the cache)") }));
        }

        Details = new NodeDetails(package.Reference, KindText(node.Kind), sections);
        if (folders.Count > 0)
        {
            _package.JoinableTaskFactory.RunAsync(() => FillFoldersAsync(node, folders, size, _details.Token)).FileAndForget("VsConan/ExplorerDetails");
        }
    }

    /// <summary>
    /// Shows the file and the contents of a profile, as Conan resolves them. Conan gets them after the
    /// details show. The values of the environment, and values that can be secrets, are not shown
    /// (see <see cref="ConanProfileInfo"/>), because automation can read the details pane.
    /// </summary>
    private void ShowProfileDetails(ExplorerNode node)
    {
        var name = node.ProfileName!;
        var file = new DetailRow("File", "...", isFolder: true);
        Details = new NodeDetails(name, KindText(node.Kind), new[]
        {
            new DetailSection("Profile", new[] { file, new DetailRow("Contents", "Reading the profile...") }),
        });

        var cancellationToken = _details.Token;
        var cli = Cli;
        _package.JoinableTaskFactory.RunAsync(async () =>
        {
            string? path = null;
            ConanProfileInfo? profile = null;
            string? error = null;
            try
            {
                path = await CachedAsync(node, "profile:path", () => cli.ProfilePathAsync(name, cancellationToken));
                var json = await CachedAsync(node, "profile:show", () => cli.ShowProfilesAsync(name, name, cancellationToken));
                profile = ConanProfileInfo.Parse(json);
                if (profile is null) error = "Conan gave no contents for the profile.";
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                error = Describe(ex);
            }

            await _package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var fileRow = path is null ? new DetailRow("File", "(not known)") : PathRow("File", path);
            var sections = new List<DetailSection>
            {
                new("Profile", error is null ? new[] { fileRow } : new[] { fileRow, new DetailRow("Problem", error) }),
            };
            if (profile is not null)
            {
                DetailSection Section(string header, IEnumerable<KeyValuePair<string, string>> pairs) =>
                    new(header, pairs.Select(pair => new DetailRow(pair.Key, pair.Value)));

                sections.Add(Section("Settings", profile.Settings));
                sections.Add(Section("Package settings", profile.PackageSettings));
                sections.Add(Section("Options", profile.Options));
                sections.Add(Section("Tool requirements", profile.ToolRequires));
                sections.Add(Section("Configuration", profile.Conf));
                sections.Add(Section("Environment (names only)", profile.Environment));
            }

            Details = new NodeDetails(name, KindText(node.Kind), sections);
        }).FileAndForget("VsConan/ExplorerDetails");
    }

    /// <summary>A folder or a file that is already known. The "Open" link shows if it exists.</summary>
    private static DetailRow PathRow(string name, string path) =>
        new(name, path, isFolder: true) { CanOpen = Directory.Exists(path) || File.Exists(path) };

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

    internal static string FormatSize(long bytes) => ConanCacheSizes.Format(bytes);

    private static string KindText(NodeKind kind) => kind switch
    {
        NodeKind.Group => "Group",
        NodeKind.InstalledProfile => "Install of the folder for a host profile",
        NodeKind.Dependency => "Package in the dependency graph",
        NodeKind.Profile => "Profile",
        NodeKind.Remote => "Remote",
        NodeKind.Name => "Recipe name",
        NodeKind.Reference => "Recipe",
        NodeKind.RecipeRevision => "Recipe revision",
        NodeKind.Package => "Package (binary)",
        NodeKind.PackageRevision => "Package revision",
        _ => string.Empty,
    };

    private static string Describe(ExplorerNode node) => node.CopyText ?? node.Label;

    // The commands. The selection can have nodes of each kind, in any mix. Each command acts only on
    // a selection of nodes that it applies to.

    /// <summary>True when the selection has only items in Local Cache.</summary>
    public bool CanRemove => !_removing && _selection.Count > 0 && _selection.All(node => node.IsCacheItem);

    public bool CanOpenFolder => _selection.Count == 1 && _selection[0].FolderItem is not null;

    public bool CanCopyReference => _selection.Count > 0 && _selection.All(node => node.CopyText is not null);

    /// <summary>True when the selection is one profile, which Open Profile opens in the editor.</summary>
    public bool CanOpenProfile => _selection.Count == 1 && _selection[0].ProfileName is not null;

    /// <summary>True when the selection is one remote.</summary>
    public bool CanLogIn => _selection.Count == 1 && _selection[0].Remote is not null;

    /// <summary>True when the selection is one remote that Conan has a user for.</summary>
    public bool CanLogOut => CanLogIn && _selection[0].Remote!.User is not null;

    /// <summary>Opens the log-in dialog for the selected remote. Then Conan Explorer shows the new state.</summary>
    public async Task LogInAsync()
    {
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (!CanLogIn) return;
        var remote = _selection[0].Remote!.Name;
        if (await RemoteLogIn.LogInAsync(_package, _output, Cli, remote))
        {
            await _controller.OnLoggedInAsync(remote);
        }
    }

    /// <summary>Logs out of the selected remote, after the user agrees.</summary>
    public async Task LogOutAsync()
    {
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (!CanLogOut) return;
        if (await RemoteLogIn.LogOutAsync(_package, _output, Cli, _selection[0].Remote!.Name))
        {
            _controller.OnRemoteLogInChanged();
        }
    }

    /// <summary>The text of the Copy command: "Copy Name" for profiles and remotes, otherwise "Copy Reference".</summary>
    public string CopyCommandText =>
        _selection.Count > 0 && _selection.All(node => node.Kind is NodeKind.Profile or NodeKind.InstalledProfile or NodeKind.Remote) ? "Copy Name" : "Copy Reference";

    /// <summary>Copies the references of the selected items, or the names of the selected profiles, one on each line.</summary>
    public void CopyReference()
    {
        if (!CanCopyReference) return;
        Clipboard.SetText(string.Join(Environment.NewLine, _selection.Select(node => node.CopyText)));
    }

    /// <summary>Opens the file of the selected profile in the editor.</summary>
    public async Task OpenProfileAsync()
    {
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (!CanOpenProfile) return;

        var node = _selection[0];
        var cli = Cli;
        try
        {
            var path = await CachedAsync(node, "profile:path", () => cli.ProfilePathAsync(node.ProfileName!, _package.DisposalToken));
            await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (File.Exists(path))
            {
                VsShellUtilities.OpenDocument(_package, path);
                return;
            }

            await ShowMessageAsync($"The file '{path}' does not exist.", OLEMSGICON.OLEMSGICON_INFO);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await ShowMessageAsync(Describe(ex), OLEMSGICON.OLEMSGICON_WARNING);
        }
    }

    /// <summary>A double-click on a node: a profile opens in the editor. Other nodes expand or collapse, as usual.</summary>
    public bool Activate(ExplorerNode node)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (node.Kind != NodeKind.Profile) return false;
        _package.JoinableTaskFactory.RunAsync(OpenProfileAsync).FileAndForget("VsConan/ExplorerOpenProfile");
        return true;
    }

    /// <summary>Opens the cache folder of the selected item (the export folder of a recipe) in File Explorer.</summary>
    public async Task OpenFolderAsync()
    {
        var path = await SelectedFolderAsync();
        if (path is not null)
        {
            await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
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

    /// <summary>Opens a folder in File Explorer, or a file in the editor.</summary>
    public void OpenPath(string path)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (File.Exists(path))
        {
            VsShellUtilities.OpenDocument(_package, path);
            return;
        }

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
            var path = await CachedAsync(node, "path:", () => cli.CachePathAsync(node.FolderItem!, null, _package.DisposalToken));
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
