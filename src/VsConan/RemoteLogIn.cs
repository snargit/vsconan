using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using VsConan.Core;

namespace VsConan;

/// <summary>
/// Log-in and log-out for a Conan remote, shared by Conan Explorer and the log-in info bar.
/// Automation can open the log-in dialog, but it cannot get the password: the password goes only
/// from the dialog to the environment of the Conan process. The output pane gets Conan's log with
/// the password replaced by <see cref="ConanLogin.Mask"/>.
/// </summary>
internal static class RemoteLogIn
{
    private const string Title = "Conan";

    /// <summary>Shows the log-in dialog for <paramref name="remoteName"/>, and shows a message box if it cannot.</summary>
    /// <returns>True if Conan logged in.</returns>
    public static async Task<bool> LogInAsync(AsyncPackage package, ConanOutputPane output, ConanCli cli, string remoteName)
    {
        var outcome = await ShowDialogAsync(package, output, cli, remoteName);
        if (outcome.Status is LogInStatus.NoRemote or LogInStatus.Failed)
        {
            await ShowMessageAsync(package, outcome.Message!,
                outcome.Status == LogInStatus.NoRemote ? OLEMSGICON.OLEMSGICON_INFO : OLEMSGICON.OLEMSGICON_WARNING);
        }

        return outcome.Status == LogInStatus.LoggedIn;
    }

    /// <summary>
    /// Shows the log-in dialog for <paramref name="remoteName"/>, and returns when the dialog closes.
    /// Shows no message boxes, so automation can report the outcome itself. The outcome never has
    /// the password.
    /// </summary>
    public static async Task<LogInOutcome> ShowDialogAsync(AsyncPackage package, ConanOutputPane output, ConanCli cli, string remoteName)
    {
        // Nobody can type a password in an unattended run.
        if (Unattended.IsSet())
        {
            output.WriteLine($"VsConan did not open the log-in dialog for remote '{remoteName}', because {Unattended.VariableName} is set.");
            return new LogInOutcome(LogInStatus.Unattended);
        }

        await TaskScheduler.Default;
        IReadOnlyList<ConanRemote> remotes;
        string home;
        try
        {
            remotes = await cli.ListRemotesAsync(package.DisposalToken);
            home = await cli.ConfigHomeAsync(package.DisposalToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return new LogInOutcome(LogInStatus.Failed, message: Describe(ex));
        }

        var remote = remotes.FirstOrDefault(r => r.Name == remoteName);
        if (remote is null)
        {
            return new LogInOutcome(LogInStatus.NoRemote, message: CallerHints.NoSuchRemote(remoteName, remotes.Select(r => r.Name).ToList()));
        }

        await package.JoinableTaskFactory.SwitchToMainThreadAsync();
        var dialog = new LogInDialog(package.JoinableTaskFactory, remote, ConanLogin.CredentialFiles(home), async (user, password, cancellationToken) =>
        {
            output.WriteLine($"Logging in to remote '{remote.Name}' as '{user}'...");
            await TaskScheduler.Default;
            return await cli.LoginAsync(remote.Name, user, password, output.WriteLine, cancellationToken);
        });

        if (dialog.ShowModal() != true)
        {
            return new LogInOutcome(LogInStatus.Cancelled);
        }

        output.WriteLine($"Logged in to remote '{remote.Name}' as '{dialog.LoggedInUser}'.");
        return new LogInOutcome(LogInStatus.LoggedIn, dialog.LoggedInUser);
    }

    /// <summary>Asks the user, then deletes the token that Conan keeps for <paramref name="remoteName"/>.</summary>
    /// <returns>True if Conan logged out.</returns>
    public static async Task<bool> LogOutAsync(AsyncPackage package, ConanOutputPane output, ConanCli cli, string remoteName)
    {
        await package.JoinableTaskFactory.SwitchToMainThreadAsync();
        var answer = VsShellUtilities.ShowMessageBox(
            package,
            $"Log out of remote '{remoteName}'? Conan deletes its token for this remote, and you must log in again to use the remote.",
            Title, OLEMSGICON.OLEMSGICON_QUERY, OLEMSGBUTTON.OLEMSGBUTTON_OKCANCEL, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
        if (answer != (int)VSConstants.MessageBoxResult.IDOK)
        {
            return false;
        }

        output.WriteLine($"Logging out of remote '{remoteName}'...");
        await TaskScheduler.Default;
        try
        {
            var result = await cli.LogoutAsync(remoteName, output.WriteLine, package.DisposalToken);
            if (result.Succeeded)
            {
                output.WriteLine($"Logged out of remote '{remoteName}'.");
                return true;
            }

            await ShowMessageAsync(package, $"Conan could not log out of remote '{remoteName}'. The Conan output pane shows the log.", OLEMSGICON.OLEMSGICON_WARNING);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or Win32Exception)
        {
            await ShowMessageAsync(package, Describe(ex), OLEMSGICON.OLEMSGICON_WARNING);
        }

        return false;
    }

    private static string Describe(Exception ex) => ex is Win32Exception
        ? $"Could not run Conan: {ex.Message}. Make sure that Conan 2 is installed and on PATH."
        : ex.Message;

    private static async Task ShowMessageAsync(AsyncPackage package, string text, OLEMSGICON icon)
    {
        await package.JoinableTaskFactory.SwitchToMainThreadAsync();
        VsShellUtilities.ShowMessageBox(package, text, Title, icon, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
    }
}

internal enum LogInStatus
{
    LoggedIn,

    /// <summary>The user closed the dialog without a log-in.</summary>
    Cancelled,

    /// <summary>VSCONAN_UNATTENDED is set, so VsConan did not open the dialog.</summary>
    Unattended,

    /// <summary>Conan has no remote of that name.</summary>
    NoRemote,

    /// <summary>VsConan could not run Conan to get the remote.</summary>
    Failed,
}

/// <summary>The outcome of the log-in dialog.</summary>
internal sealed class LogInOutcome
{
    public LogInOutcome(LogInStatus status, string? user = null, string? message = null)
    {
        Status = status;
        User = user;
        Message = message;
    }

    public LogInStatus Status { get; }

    /// <summary>For LoggedIn: the user that Conan has for the remote.</summary>
    public string? User { get; }

    /// <summary>For NoRemote and Failed: what went wrong.</summary>
    public string? Message { get; }
}
