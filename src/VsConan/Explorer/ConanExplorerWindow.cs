using System;
using System.ComponentModel.Design;
using System.Runtime.InteropServices;
using Microsoft.Internal.VisualStudio.PlatformUI;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace VsConan.Explorer;

/// <summary>
/// The Conan Explorer tool window. Its toolbar and context menu are in VsConanPackage.vsct. The
/// search box filters the references under Local Cache.
/// </summary>
[Guid(WindowGuidString)]
public sealed class ConanExplorerWindow : ToolWindowPane
{
    public const string WindowGuidString = "5b0c7f3e-4a8e-4c1f-9a6b-2f6d1e3c9b71";
    public const string Title = "Conan Explorer";

    private readonly ConanExplorer _explorer;
    private readonly ConanExplorerControl _control;

    /// <param name="state">The <see cref="ConanExplorer"/>, from <see cref="VsConanPackage"/>'s tool window factory.</param>
    public ConanExplorerWindow(object state)
        : base(null)
    {
        _explorer = (ConanExplorer)state;
        Caption = Title;
        ToolBar = new CommandID(PackageGuids.CommandSet, PackageIds.ExplorerToolbar);
        Content = _control = new ConanExplorerControl(_explorer, ShowContextMenu);
    }

    protected override void Initialize()
    {
        base.Initialize();

        // Visual Studio sends Ctrl+C and Delete to the active window as Edit.Copy and Edit.Delete.
        if (GetService(typeof(IMenuCommandService)) is OleMenuCommandService commands)
        {
            AddEditCommand(commands, VSConstants.VSStd97CmdID.Copy, () => _explorer.CopyReference(), () => _explorer.CanCopyReference);
            AddEditCommand(commands, VSConstants.VSStd97CmdID.Delete, () => _ = _explorer.RemoveAsync(), () => _explorer.CanRemove);
        }
    }

    /// <summary>
    /// Handles an Edit command while the tree has the focus. Elsewhere, for example in a text box of the
    /// details pane, the command is not supported here, so the key does what it usually does.
    /// </summary>
    private void AddEditCommand(OleMenuCommandService commands, VSConstants.VSStd97CmdID id, Action execute, Func<bool> canExecute)
    {
        var command = new OleMenuCommand((_, _) => execute(), new CommandID(VSConstants.GUID_VSStandardCommandSet97, (int)id));
        command.BeforeQueryStatus += (_, _) =>
        {
            command.Supported = _control.TreeHasFocus;
            command.Enabled = command.Supported && canExecute();
        };
        commands.AddCommand(command);
    }

    public override bool SearchEnabled => true;

    public override IVsSearchTask CreateSearch(uint dwCookie, IVsSearchQuery pSearchQuery, IVsSearchCallback pSearchCallback) =>
        new SearchTask(dwCookie, pSearchQuery, pSearchCallback, _explorer);

    public override void ClearSearch()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _explorer.ApplySearch(null);
    }

    public override void ProvideSearchSettings(IVsUIDataSource pSearchSettings)
    {
        Utilities.SetValue(pSearchSettings, SearchSettingsDataSource.SearchStartTypeProperty.Name, (uint)VSSEARCHSTARTTYPE.SST_INSTANT);
        Utilities.SetValue(pSearchSettings, SearchSettingsDataSource.SearchWatermarkProperty.Name, "Search the local cache (* and ? are wildcards)");
    }

    private void ShowContextMenu(System.Windows.Point screenPoint)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (GetService(typeof(IMenuCommandService)) is OleMenuCommandService commands)
        {
            commands.ShowContextMenu(new CommandID(PackageGuids.CommandSet, PackageIds.ExplorerContextMenu), (int)screenPoint.X, (int)screenPoint.Y);
        }
    }

    private sealed class SearchTask : VsSearchTask
    {
        private readonly ConanExplorer _explorer;

        public SearchTask(uint cookie, IVsSearchQuery query, IVsSearchCallback callback, ConanExplorer explorer)
            : base(cookie, query, callback)
        {
            _explorer = explorer;
        }

        protected override void OnStartSearch()
        {
            // Called on a background thread. The tree is on the UI thread.
            uint matches = 0;
            ThreadHelper.JoinableTaskFactory.Run(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _explorer.ApplySearch(SearchQuery.SearchString);
                matches = _explorer.MatchCount;
            });
            SearchResults = matches;
            base.OnStartSearch();
        }

        protected override void OnStopSearch() => SearchResults = 0;
    }
}
