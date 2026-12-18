using System;
using System.Collections.Generic;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace VsConan;

/// <summary>
/// An info bar in the main window, with a message and links. A click on a link closes the info bar
/// and does the action of the link.
/// </summary>
internal sealed class ActionInfoBar : IVsInfoBarUIEvents
{
    private readonly IReadOnlyList<(string Text, Action OnClick)> _links;
    private readonly Action? _onClosed;
    private IVsInfoBarUIElement? _element;
    private uint _cookie;

    private ActionInfoBar(IReadOnlyList<(string Text, Action OnClick)> links, Action? onClosed)
    {
        _links = links;
        _onClosed = onClosed;
    }

    /// <returns>Null if the info bar couldn't be shown; <paramref name="onClosed"/> is then not called.</returns>
    public static async System.Threading.Tasks.Task<ActionInfoBar?> ShowAsync(
        AsyncPackage package, string message, ImageMoniker image, IReadOnlyList<(string Text, Action OnClick)> links, Action? onClosed = null)
    {
        await package.JoinableTaskFactory.SwitchToMainThreadAsync();

        if (await package.GetServiceAsync(typeof(SVsShell)) is not IVsShell shell
            || await package.GetServiceAsync(typeof(SVsInfoBarUIFactory)) is not IVsInfoBarUIFactory factory
            || ErrorHandler.Failed(shell.GetProperty((int)__VSSPROPID7.VSSPROPID_MainWindowInfoBarHost, out var hostObject))
            || hostObject is not IVsInfoBarHost host)
        {
            return null;
        }

        var actions = new IVsInfoBarActionItem[links.Count];
        for (var index = 0; index < links.Count; index++)
        {
            actions[index] = new InfoBarHyperlink(links[index].Text, index);
        }

        var model = new InfoBarModel(
            new[] { new InfoBarTextSpan(message + " ") },
            actions,
            image,
            isCloseButtonVisible: true);

        var element = factory.CreateInfoBar(model);
        var events = new ActionInfoBar(links, onClosed);
        element.Advise(events, out events._cookie);
        events._element = element;
        host.AddInfoBar(element);
        return events;
    }

    /// <summary>Closes the info bar, if it is open.</summary>
    public void Close()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _element?.Close();
    }

    public void OnActionItemClicked(IVsInfoBarUIElement infoBarUIElement, IVsInfoBarActionItem actionItem)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        infoBarUIElement.Close();

        if (actionItem.ActionContext is int index && index >= 0 && index < _links.Count)
        {
            _links[index].OnClick();
        }
    }

    public void OnClosed(IVsInfoBarUIElement infoBarUIElement)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        infoBarUIElement.Unadvise(_cookie);
        _element = null;
        _onClosed?.Invoke();
    }
}

/// <summary>
/// Info bar shown when a watched Conan input changed and the install is out of date: offers to
/// reinstall now, or always (sets autoInstallOnChange in the project's VsConan settings).
/// </summary>
internal static class OutOfDateInfoBar
{
    /// <returns>False if the info bar couldn't be shown; <paramref name="onClosed"/> is then not called.</returns>
    public static async System.Threading.Tasks.Task<bool> ShowAsync(
        AsyncPackage package, string message, Action onInstallNow, Action onAlwaysInstall, Action onClosed) =>
        await ActionInfoBar.ShowAsync(
            package,
            message,
            KnownMonikers.StatusWarning,
            new (string, Action)[] { ("Install now", onInstallNow), ("Always install automatically", onAlwaysInstall) },
            onClosed) is not null;
}
