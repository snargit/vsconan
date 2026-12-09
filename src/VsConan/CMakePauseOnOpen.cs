using System;
using System.ComponentModel.Composition;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Workspace;
using Microsoft.VisualStudio.Workspace.Settings;
using VsConan.Core;

namespace VsConan;

/// <summary>
/// Pauses CMake for a folder VsConan manages as the folder opens (<see cref="CMakeGate.PauseAsFolderOpens"/>),
/// which the package loads too late to do: VS loads it on FolderOpened, a second or two after VS's CMake
/// support has read "enableCMake". With nothing there yet, VS configures without Conan's toolchain or, when
/// there is no root CMakeLists.txt, shows its modal "enable CMake?" question, which also blocks automation.
/// <para>
/// VS creates every workspace settings provider while it initialises an opened folder, before it scans it
/// for CMakeLists.txt files, so this is a settings provider only to run then. It contributes no settings.
/// </para>
/// </summary>
[Export(typeof(IWorkspaceSettingsProviderFactory))]
internal sealed class CMakePauseOnOpen : IWorkspaceSettingsProviderFactory
{
    public int Priority => 0;

    public IWorkspaceSettingsProvider CreateSettingsProvider(IWorkspace workspace)
    {
        try
        {
            CMakeGate.PauseAsFolderOpens(workspace.Location);
        }
        catch (Exception)
        {
            // Never fail the folder's opening over this. The package makes the same pause as soon as it
            // loads, and reports any error in the Conan pane.
        }

        return NoSettings.Instance;
    }

    private sealed class NoSettings : IWorkspaceSettingsProvider
    {
        public static readonly NoSettings Instance = new();

        public AsyncEvent<WorkspaceSettingsChangedEventArgs>? OnWorkspaceSettingsChanged { get; set; }

        public IWorkspaceSettingsSource? GetSingleSettings(string type, string scopePath) => null;

        public Task DisposeAsync() => Task.CompletedTask;
    }
}
