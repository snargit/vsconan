using System;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell.Interop;

namespace VsConan;

/// <summary>
/// Forwards Open Folder open and close notifications. Visual Studio does not always raise
/// OnBeforeCloseFolder (for example, when automation closes the solution), so OnBeforeCloseSolution
/// also reports the close. Each close is reported once. The other IVsSolutionEvents members are unused.
/// </summary>
internal sealed class FolderEvents : IVsSolutionEvents, IVsSolutionEvents7
{
    private readonly Action<string> _afterOpenFolder;
    private readonly Action<string> _beforeCloseFolder;
    private string? _openFolder;

    public FolderEvents(Action<string> afterOpenFolder, Action<string> beforeCloseFolder)
    {
        _afterOpenFolder = afterOpenFolder;
        _beforeCloseFolder = beforeCloseFolder;
    }

    /// <summary>Records a folder that opened before these events were subscribed, so that its close is reported.</summary>
    public void SetOpenFolder(string folderPath) => _openFolder = folderPath;

    public void OnAfterOpenFolder(string folderPath)
    {
        _openFolder = folderPath;
        _afterOpenFolder(folderPath);
    }

    public void OnBeforeCloseFolder(string folderPath)
    {
        _openFolder = null;
        _beforeCloseFolder(folderPath);
    }

    public void OnQueryCloseFolder(string folderPath, ref int pfCancel) { }

    public void OnAfterCloseFolder(string folderPath) { }

    public void OnAfterLoadAllDeferredProjects() { }

    public int OnAfterOpenProject(IVsHierarchy pHierarchy, int fAdded) => VSConstants.S_OK;

    public int OnQueryCloseProject(IVsHierarchy pHierarchy, int fRemoving, ref int pfCancel) => VSConstants.S_OK;

    public int OnBeforeCloseProject(IVsHierarchy pHierarchy, int fRemoved) => VSConstants.S_OK;

    public int OnAfterLoadProject(IVsHierarchy pStubHierarchy, IVsHierarchy pRealHierarchy) => VSConstants.S_OK;

    public int OnQueryUnloadProject(IVsHierarchy pRealHierarchy, ref int pfCancel) => VSConstants.S_OK;

    public int OnBeforeUnloadProject(IVsHierarchy pRealHierarchy, IVsHierarchy pStubHierarchy) => VSConstants.S_OK;

    public int OnAfterOpenSolution(object pUnkReserved, int fNewSolution) => VSConstants.S_OK;

    public int OnQueryCloseSolution(object pUnkReserved, ref int pfCancel) => VSConstants.S_OK;

    public int OnBeforeCloseSolution(object pUnkReserved)
    {
        if (_openFolder is { } folder)
        {
            _openFolder = null;
            _beforeCloseFolder(folder);
        }

        return VSConstants.S_OK;
    }

    public int OnAfterCloseSolution(object pUnkReserved) => VSConstants.S_OK;
}
