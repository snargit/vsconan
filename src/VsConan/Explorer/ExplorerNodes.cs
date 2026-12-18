using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using VsConan.Core;

namespace VsConan.Explorer;

internal abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        RaisePropertyChanged(name);
        return true;
    }

    protected void RaisePropertyChanged(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

internal enum NodeKind
{
    /// <summary>Text in the tree, such as "Loading..." or an error. It cannot be selected.</summary>
    Message,
    /// <summary>A top-level node: This Folder, Profiles, Remotes or Local Cache.</summary>
    Group,
    /// <summary>Under This Folder: the install of the folder for one host profile.</summary>
    InstalledProfile,
    /// <summary>Under This Folder: a package in the dependency graph of an install.</summary>
    Dependency,
    /// <summary>Under Profiles: a profile in the Conan home.</summary>
    Profile,
    /// <summary>Under Remotes: a remote in the Conan home.</summary>
    Remote,
    /// <summary>A recipe name, which groups the references (versions, users and channels) that have it.</summary>
    Name,
    Reference,
    RecipeRevision,
    Package,
    PackageRevision,
}

/// <summary>
/// A node in the Conan Explorer tree. A node that has a loader gets its children the first time it
/// expands, and again after <see cref="Invalidate"/>. All members are for the UI thread.
/// </summary>
internal sealed class ExplorerNode : ObservableObject
{
    private readonly IExplorerNodeOwner? _owner;
    private string _label;
    private string? _detail;
    private ImageMoniker _icon;
    private bool _isExpanded;
    private bool _isSelected;
    private bool _isInSelection;

    private ExplorerNode(IExplorerNodeOwner? owner, NodeKind kind, string key, string label, ImageMoniker icon,
        Func<CancellationToken, Task<IReadOnlyList<ExplorerNode>>>? loader)
    {
        _owner = owner;
        Kind = kind;
        Key = key;
        _label = label;
        _icon = icon;
        Loader = loader;
        if (loader is not null)
        {
            // A placeholder, so that the tree shows an expander before the children are known.
            Children.Add(Message("Loading...", KnownMonikers.Loading));
        }
    }

    public NodeKind Kind { get; }

    /// <summary>Identifies the node among its siblings, so a refresh can keep the nodes that remain.</summary>
    public string Key { get; }

    public ConanCacheItem? Item { get; private set; }

    public ConanRevision? Revision { get; private set; }

    public ConanPackageInfo? Package { get; private set; }

    /// <summary>For a <see cref="NodeKind.Dependency"/> node, the package in the graph.</summary>
    public InstallGraphNode? GraphNode { get; private set; }

    /// <summary>For a <see cref="NodeKind.Dependency"/> node, how its parent requires it.</summary>
    public InstallGraphRequirement? Requirement { get; private set; }

    /// <summary>For a <see cref="NodeKind.InstalledProfile"/> node, the last good install, or null if there is none.</summary>
    public InstalledGraph? Installed { get; private set; }

    /// <summary>The profile name of a <see cref="NodeKind.Profile"/> or <see cref="NodeKind.InstalledProfile"/> node.</summary>
    public string? ProfileName { get; private set; }

    /// <summary>For a <see cref="NodeKind.Remote"/> node, the remote and its log-in state.</summary>
    public ConanRemote? Remote { get; private set; }

    /// <summary>True for the latest revision of a recipe or a package.</summary>
    public bool IsLatest { get; private set; }

    /// <summary>For a <see cref="NodeKind.Name"/> node, all its reference nodes. The search shows some of them as <see cref="Children"/>.</summary>
    public List<ExplorerNode> AllReferences { get; } = new();

    public ObservableCollection<ExplorerNode> Children { get; } = new();

    public Func<CancellationToken, Task<IReadOnlyList<ExplorerNode>>>? Loader { get; private set; }

    public bool IsLoaded { get; set; }

    public bool IsLoading { get; set; }

    /// <summary>The folders and sizes found for the details pane, kept until the next refresh.</summary>
    public Dictionary<string, string> CachedValues { get; } = new();

    public string Label
    {
        get => _label;
        private set => Set(ref _label, value);
    }

    /// <summary>Secondary text after the label, for example the time of a revision.</summary>
    public string? Detail
    {
        get => _detail;
        private set => Set(ref _detail, value);
    }

    public ImageMoniker Icon
    {
        get => _icon;
        private set => Set(ref _icon, value);
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (Set(ref _isExpanded, value) && value)
            {
                _owner?.OnExpanded(this);
            }
        }
    }

    /// <summary>The item that the WPF tree selects: the focused item, which the details pane shows.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    /// <summary>True when the node is one of the selected items (Ctrl+click and Shift+click add more).</summary>
    public bool IsInSelection
    {
        get => _isInSelection;
        set => Set(ref _isInSelection, value);
    }

    /// <summary>True for every node except a message: the user can select it and see its details.</summary>
    public bool IsSelectable => Kind != NodeKind.Message;

    /// <summary>True for a node under Local Cache, which Remove from Cache can remove.</summary>
    public bool IsCacheItem => Kind is NodeKind.Name or NodeKind.Reference or NodeKind.RecipeRevision or NodeKind.Package or NodeKind.PackageRevision;

    /// <summary>The text that Copy puts on the clipboard: a reference, or the name of a profile. Null if the node has none.</summary>
    public string? CopyText => Kind switch
    {
        NodeKind.Name => Key,
        NodeKind.Reference or NodeKind.RecipeRevision or NodeKind.Package or NodeKind.PackageRevision => Item!.ToString(),
        NodeKind.Dependency => GraphNode!.CacheItem?.ToString() ?? GraphNode.Reference,
        NodeKind.Profile or NodeKind.InstalledProfile => ProfileName,
        NodeKind.Remote => Remote!.Name,
        _ => null,
    };

    /// <summary>The cache item whose folder Open Folder opens. Null if the node has no folder in the cache.</summary>
    public ConanCacheItem? FolderItem => Kind switch
    {
        NodeKind.Reference or NodeKind.RecipeRevision or NodeKind.Package or NodeKind.PackageRevision => Item,
        NodeKind.Dependency => GraphNode!.CacheItem,
        _ => null,
    };

    public static ExplorerNode Message(string text, ImageMoniker icon) =>
        new(null, NodeKind.Message, "message:" + text, text, icon, null);

    public static ExplorerNode Group(IExplorerNodeOwner owner, string key, string label, ImageMoniker icon) =>
        new(owner, NodeKind.Group, key, label, icon, null) { _isExpanded = true };

    public static ExplorerNode Profile(string name) =>
        new(null, NodeKind.Profile, "profile:" + name, name, KnownMonikers.SettingsFile, null) { ProfileName = name };

    public static ExplorerNode RemoteNode(ConanRemote remote) =>
        new(null, NodeKind.Remote, "remote:" + remote.Name, remote.Name,
            remote.Enabled ? KnownMonikers.Cloud : KnownMonikers.CloudStopped, null)
        {
            Remote = remote,
            Detail = RemoteDetail(remote),
        };

    /// <summary>The log-in state of a remote, and "disabled" if it is disabled.</summary>
    internal static string RemoteDetail(ConanRemote remote)
    {
        var user = remote.User is null
            ? "anonymous"
            : remote.Authenticated ? $"logged in as {remote.User}" : $"{remote.User}, not logged in";
        return remote.Enabled ? user : "disabled, " + user;
    }

    /// <param name="loader">Gets the direct dependencies of the folder. Null if there is no install.</param>
    public static ExplorerNode InstalledProfile(IExplorerNodeOwner owner, string profile, InstalledGraph? installed,
        Func<CancellationToken, Task<IReadOnlyList<ExplorerNode>>>? loader) =>
        new(owner, NodeKind.InstalledProfile, "installed:" + profile, profile, KnownMonikers.ConfigurationFile, loader)
        {
            ProfileName = profile,
            Installed = installed,
            Detail = installed is null
                ? "not installed"
                : $"{Count(installed.Graph.Packages.Count(), "package")}, {installed.Installed.ToLocalTime():yyyy-MM-dd HH:mm}",
        };

    /// <param name="loader">Gets the direct dependencies of the package. Null if it has none.</param>
    public static ExplorerNode Dependency(IExplorerNodeOwner owner, string key, InstallGraphNode node, InstallGraphRequirement requirement,
        Func<CancellationToken, Task<IReadOnlyList<ExplorerNode>>>? loader) =>
        new(owner, NodeKind.Dependency, key, node.Reference, StateIcon(node), loader)
        {
            GraphNode = node,
            Requirement = requirement,
            Detail = node.State + (requirement.Build ? ", tool requirement" : requirement.Test ? ", test requirement" : string.Empty),
        };

    /// <summary>Sets the secondary text of a group, for example the number of references.</summary>
    public void SetDetail(string? detail) => Detail = detail;

    internal static string Count(int count, string noun) => count == 1 ? "1 " + noun : $"{count} {noun}s";

    private static ImageMoniker StateIcon(InstallGraphNode node) => node.Binary switch
    {
        "Download" or "Update" => KnownMonikers.CloudDownload,
        "Build" => KnownMonikers.BuildSelection,
        "Skip" => KnownMonikers.StatusExcluded,
        "Editable" or "EditableBuild" => KnownMonikers.EditDocument,
        "Missing" or "Invalid" => KnownMonikers.StatusError,
        "Platform" => KnownMonikers.Library,
        _ => KnownMonikers.PackageReference,
    };

    public static ExplorerNode Name(string name) =>
        new(null, NodeKind.Name, name, name, KnownMonikers.Package, null);

    public static ExplorerNode Reference(IExplorerNodeOwner owner, string reference,
        Func<CancellationToken, Task<IReadOnlyList<ExplorerNode>>> loader) =>
        new(owner, NodeKind.Reference, reference, reference, KnownMonikers.PackageReference, loader)
        {
            Item = new ConanCacheItem(reference),
        };

    public static ExplorerNode RecipeRevision(IExplorerNodeOwner owner, ConanCacheItem item, ConanRevision revision, bool latest,
        Func<CancellationToken, Task<IReadOnlyList<ExplorerNode>>> loader) =>
        new(owner, NodeKind.RecipeRevision, revision.Id, revision.Id, KnownMonikers.Tag, loader)
        {
            Item = item,
            Revision = revision,
            IsLatest = latest,
            Detail = RevisionDetail(revision, latest),
        };

    public static ExplorerNode PackageNode(IExplorerNodeOwner owner, ConanCacheItem item, ConanPackageInfo package,
        Func<CancellationToken, Task<IReadOnlyList<ExplorerNode>>> loader) =>
        new(owner, NodeKind.Package, package.PackageId, package.PackageId, KnownMonikers.BinaryFile, loader)
        {
            Item = item,
            Package = package,
            Detail = package.Summary,
        };

    public static ExplorerNode PackageRevision(ConanCacheItem item, ConanRevision revision, bool latest) =>
        new(null, NodeKind.PackageRevision, revision.Id, revision.Id, KnownMonikers.Tag, null)
        {
            Item = item,
            Revision = revision,
            IsLatest = latest,
            Detail = RevisionDetail(revision, latest),
        };

    /// <summary>
    /// Replaces the children with <paramref name="fresh"/>, but keeps each existing child that has
    /// the same key (and its expanded state and children), updated from the fresh one.
    /// </summary>
    public void MergeChildren(IReadOnlyList<ExplorerNode> fresh) => Merge(Children, fresh);

    public static void Merge(ObservableCollection<ExplorerNode> current, IReadOnlyList<ExplorerNode> fresh)
    {
        var existing = current.Where(node => node.Kind != NodeKind.Message).ToDictionary(node => node.Key, StringComparer.Ordinal);
        var merged = fresh
            .Select(node =>
            {
                if (!existing.TryGetValue(node.Key, out var old) || old.Kind != node.Kind || ReferenceEquals(old, node)) return node;
                old.UpdateFrom(node);
                old.Invalidate();
                return old;
            })
            .ToList();

        if (current.SequenceEqual(merged)) return;

        // Change the collection in place where possible, so the tree keeps its scroll position.
        for (var index = current.Count - 1; index >= 0; index--)
        {
            if (!merged.Contains(current[index])) current.RemoveAt(index);
        }

        for (var index = 0; index < merged.Count; index++)
        {
            var node = merged[index];
            var at = current.IndexOf(node);
            if (at == index) continue;
            if (at >= 0) current.Move(at, index);
            else current.Insert(index, node);
        }
    }

    /// <summary>
    /// Marks the children, and the folders found for the details pane, as out of date. An expanded
    /// node loads its children again at once. A collapsed one loads them the next time it expands.
    /// </summary>
    public void Invalidate()
    {
        CachedValues.Clear();
        if (Loader is null || !IsLoaded) return;

        IsLoaded = false;
        if (IsExpanded)
        {
            _owner?.OnExpanded(this);
        }
    }

    /// <summary>The nodes that the tree shows, depth first, in the order on the screen.</summary>
    public static IEnumerable<ExplorerNode> Visible(IEnumerable<ExplorerNode> roots)
    {
        foreach (var node in roots)
        {
            yield return node;
            if (node.IsExpanded)
            {
                foreach (var child in Visible(node.Children)) yield return child;
            }
        }
    }

    private void UpdateFrom(ExplorerNode fresh)
    {
        Item = fresh.Item;
        Revision = fresh.Revision;
        Package = fresh.Package;
        IsLatest = fresh.IsLatest;
        GraphNode = fresh.GraphNode;
        Requirement = fresh.Requirement;
        Installed = fresh.Installed;
        ProfileName = fresh.ProfileName;
        Remote = fresh.Remote;
        Label = fresh.Label;
        Detail = fresh.Detail;
        Icon = fresh.Icon;

        // The loader of a This Folder node reads the graph that it was made with, so use the fresh loader.
        var hadLoader = Loader is not null;
        Loader = fresh.Loader;
        if (Loader is null)
        {
            Children.Clear();
            IsLoaded = false;
        }
        else if (!hadLoader)
        {
            Children.Clear();
            Children.Add(Message("Loading...", KnownMonikers.Loading));
            IsLoaded = false;
        }
    }

    private static string? RevisionDetail(ConanRevision revision, bool latest)
    {
        var time = revision.Timestamp?.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        return latest ? (time is null ? "latest" : time + ", latest") : time;
    }
}

internal interface IExplorerNodeOwner
{
    void OnExpanded(ExplorerNode node);
}

/// <summary>A name and a value in the details pane. Folders are filled in when Conan gives them.</summary>
internal sealed class DetailRow : ObservableObject
{
    private string _value;
    private bool _canOpen;

    public DetailRow(string name, string value, bool isFolder = false)
    {
        Name = name;
        _value = value;
        IsFolder = isFolder;
    }

    public string Name { get; }

    public string Value
    {
        get => _value;
        set => Set(ref _value, value);
    }

    public bool IsFolder { get; }

    /// <summary>True for a folder that exists, which the "Open" link opens.</summary>
    public bool CanOpen
    {
        get => _canOpen;
        set => Set(ref _canOpen, value);
    }
}

internal sealed class DetailSection
{
    public DetailSection(string header, IEnumerable<DetailRow> rows)
    {
        Header = header;
        Rows = new ObservableCollection<DetailRow>(rows);
    }

    public string Header { get; }

    public ObservableCollection<DetailRow> Rows { get; }
}

/// <summary>What the details pane shows for the selection.</summary>
internal sealed class NodeDetails
{
    public NodeDetails(string title, string subtitle, IEnumerable<DetailSection> sections)
    {
        Title = title;
        Subtitle = subtitle;
        Sections = sections.Where(section => section.Rows.Count > 0).ToList();
    }

    public string Title { get; }

    public string Subtitle { get; }

    public IReadOnlyList<DetailSection> Sections { get; }
}
