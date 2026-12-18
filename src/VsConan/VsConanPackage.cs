using System;
using System.ComponentModel.Design;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using VsConan.Core;
using VsConan.Explorer;
using Task = System.Threading.Tasks.Task;

namespace VsConan;

[PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
[Guid(PackageGuids.PackageString)]
[ProvideMenuResource("Menus.ctmenu", 1)]
[ProvideAutoLoad(VSConstants.UICONTEXT.FolderOpened_string, PackageAutoLoadFlags.BackgroundLoad)]
// Docked with Solution Explorer.
[ProvideToolWindow(typeof(ConanExplorerWindow), Style = VsDockStyle.Tabbed, Window = "3ae79031-e1bc-11d0-8f78-00a0c9110057")]
public sealed class VsConanPackage : AsyncPackage
{
    private ConanController? _controller;
    private ConanExplorer? _explorer;
    private IVsSolution? _solution;
    private uint _solutionEventsCookie;

    protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
    {
        await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

        var output = await ConanOutputPane.CreateAsync(this);
        var cacheMeter = new ConanCacheMeter(DisposalToken);
        var controller = _controller = new ConanController(this, output, cacheMeter);
        var explorer = _explorer = new ConanExplorer(this, output, controller, cacheMeter);

        var commandService = (OleMenuCommandService?)await GetServiceAsync(typeof(IMenuCommandService))
            ?? throw new InvalidOperationException("IMenuCommandService is unavailable.");

        AddCommand(commandService, PackageIds.InstallDependenciesCommand, args => controller.InstallAsync(args, DisposalToken));
        AddCommand(commandService, PackageIds.SelectProfilesCommand, args => controller.SelectProfilesAsync(args, DisposalToken));
        AddCommand(commandService, PackageIds.ShowStatusCommand, controller.ShowStatusAsync);
        // Automation only: never visible on the menu, but enabled, so DTE.ExecuteCommand can run it.
        AddCommand(commandService, PackageIds.LogInCommand, controller.LogInAsync, visible: () => false);

        // Only a workspace of separate CMake projects needs it, but automation can run it on any Conan
        // folder, to be told how that one builds.
        AddCommand(commandService, PackageIds.BuildWorkspaceCommand, controller.BuildWorkspaceAsync,
            visible: () => controller.BuildsPackagesSeparately);

        AddExplorerCommand(commandService, PackageIds.ExplorerShowCommand, () => ShowToolWindowAsync(typeof(ConanExplorerWindow), 0, true, DisposalToken));
        AddExplorerCommand(commandService, PackageIds.ExplorerRefresh, explorer.RefreshAsync);
        AddExplorerCommand(commandService, PackageIds.ExplorerRemove, explorer.RemoveAsync, () => explorer.CanRemove);
        AddExplorerCommand(commandService, PackageIds.ExplorerOpenFolder, explorer.OpenFolderAsync, () => explorer.CanOpenFolder);
        AddExplorerCommand(commandService, PackageIds.ExplorerCopyPath, explorer.CopyPathAsync, () => explorer.CanOpenFolder);
        AddExplorerCommand(commandService, PackageIds.ExplorerCopyReference,
            () =>
            {
                explorer.CopyReference();
                return Task.CompletedTask;
            },
            () => explorer.CanCopyReference,
            text: () => explorer.CopyCommandText);
        AddExplorerCommand(commandService, PackageIds.ExplorerOpenProfile, explorer.OpenProfileAsync, () => explorer.CanOpenProfile,
            visible: () => explorer.CanOpenProfile);
        AddExplorerCommand(commandService, PackageIds.ExplorerLogIn, explorer.LogInAsync, () => explorer.CanLogIn,
            visible: () => explorer.CanLogIn);
        AddExplorerCommand(commandService, PackageIds.ExplorerLogOut, explorer.LogOutAsync, () => explorer.CanLogOut,
            visible: () => explorer.CanLogOut);
        AddExplorerCommand(commandService, PackageIds.ExplorerCleanCache, explorer.CleanCacheAsync, () => explorer.CanMaintainCache);
        AddExplorerCommand(commandService, PackageIds.ExplorerRemoveUnused, explorer.RemoveUnusedAsync, () => explorer.CanMaintainCache);

        _solution = (IVsSolution?)await GetServiceAsync(typeof(SVsSolution))
            ?? throw new InvalidOperationException("SVsSolution is unavailable.");

        var events = new FolderEvents(
            folder =>
            {
                explorer.SetFolder(folder);
                _ = JoinableTaskFactory.RunAsync(() => controller.OnFolderOpenedAsync(folder, DisposalToken));
            },
            folder =>
            {
                controller.OnBeforeFolderClosed(folder);
                explorer.SetFolder(null);
            });
        _solution.AdviseSolutionEvents(events, out _solutionEventsCookie);

        // We auto-load on FolderOpened, so the folder that caused the load opened before we subscribed.
        if (ErrorHandler.Succeeded(_solution.GetProperty((int)__VSPROPID7.VSPROPID_IsInOpenFolderMode, out var inOpenFolder))
            && inOpenFolder is true
            && ErrorHandler.Succeeded(_solution.GetSolutionInfo(out var folder, out _, out _)))
        {
            events.SetOpenFolder(folder);
            explorer.SetFolder(folder);
            _ = JoinableTaskFactory.RunAsync(() => controller.OnFolderOpenedAsync(folder, DisposalToken));
        }
    }

    /// <summary>
    /// A Conan Explorer command. These work without a folder open, so they are visible unless
    /// <paramref name="visible"/> says otherwise. <paramref name="text"/> gives the text of a command
    /// whose text changes (TextChanges in the .vsct file).
    /// </summary>
    private void AddExplorerCommand(OleMenuCommandService commandService, int id, Func<Task> execute, Func<bool>? enabled = null,
        Func<bool>? visible = null, Func<string>? text = null)
    {
        var command = new OleMenuCommand((_, _) => _ = JoinableTaskFactory.RunAsync(execute), new CommandID(PackageGuids.CommandSet, id));
        if (enabled is not null || visible is not null || text is not null)
        {
            command.BeforeQueryStatus += (_, _) =>
            {
                if (enabled is not null) command.Enabled = enabled();
                if (visible is not null) command.Visible = visible();
                if (text is not null) command.Text = text();
            };
        }

        commandService.AddCommand(command);
    }

    public override IVsAsyncToolWindowFactory? GetAsyncToolWindowFactory(Guid toolWindowType) =>
        toolWindowType == typeof(ConanExplorerWindow).GUID ? this : null;

    protected override string GetToolWindowTitle(Type toolWindowType, int id) =>
        toolWindowType == typeof(ConanExplorerWindow) ? ConanExplorerWindow.Title : base.GetToolWindowTitle(toolWindowType, id);

    /// <summary>The state that <see cref="ConanExplorerWindow"/>'s constructor gets.</summary>
    protected override async System.Threading.Tasks.Task<object?> InitializeToolWindowAsync(Type toolWindowType, int id, CancellationToken cancellationToken)
    {
        await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        return _explorer;
    }

    /// <summary>
    /// Adds a command that is only visible (and enabled) when the open folder is a Conan CMake project.
    /// <paramref name="execute"/> gets the command's arguments: null from the menu, the argument string
    /// when automation runs it by name (e.g. DTE.ExecuteCommand("Conan.InstallDependencies", "/id:42")).
    /// </summary>
    private void AddCommand(OleMenuCommandService commandService, int id, Func<string?, Task> execute, Func<bool>? visible = null)
    {
        var command = new OleMenuCommand(
            (_, e) =>
            {
                var arguments = (e as OleMenuCmdEventArgs)?.InValue as string;
                _ = JoinableTaskFactory.RunAsync(() => execute(arguments));
            },
            new CommandID(PackageGuids.CommandSet, id))
        {
            // With AllowParams in the .vsct, this is what makes VS pass arguments through: VS asks the
            // command for its parameter list and, without one, rejects arguments ("does not accept
            // arguments or switches"). "$" means any argument string.
            ParametersDescription = "$",
        };
        command.BeforeQueryStatus += (_, _) =>
        {
            command.Enabled = _controller?.IsActive == true;
            command.Visible = command.Enabled && (visible is null || visible());
        };
        commandService.AddCommand(command);
    }

    protected override void Dispose(bool disposing)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (disposing && _solution is not null && _solutionEventsCookie != 0)
        {
            _solution.UnadviseSolutionEvents(_solutionEventsCookie);
            _solutionEventsCookie = 0;
        }

        base.Dispose(disposing);
    }
}
