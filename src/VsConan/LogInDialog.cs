using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using VsConan.Core;

namespace VsConan;

/// <summary>
/// Asks the user for a user name and a password for a Conan remote, and logs in while the dialog
/// is open. The password goes only from the PasswordBox to the log-in function: the dialog does not
/// keep it, and UI automation cannot read it from a PasswordBox. Automation can open this dialog, but
/// only a person can type the password.
/// </summary>
internal sealed class LogInDialog : DialogWindow
{
    private readonly JoinableTaskFactory _jtf;
    private readonly ConanRemote _remote;
    private readonly Func<string, string, CancellationToken, Task<ConanLoginResult>> _logIn;
    private readonly CancellationTokenSource _closing = new();
    private readonly TextBox _user;
    private readonly PasswordBox _password;
    private readonly TextBlock _status;
    private readonly Button _ok;
    private bool _running;

    /// <param name="credentialFiles">Files in the Conan home that give Conan credentials before the environment does.</param>
    /// <param name="logIn">Logs in with the user name and the password. The dialog shows a failure and stays open.</param>
    public LogInDialog(JoinableTaskFactory jtf, ConanRemote remote, IReadOnlyList<string> credentialFiles, Func<string, string, CancellationToken, Task<ConanLoginResult>> logIn)
    {
        _jtf = jtf;
        _remote = remote;
        _logIn = logIn;
        Title = "Log In to Conan Remote";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        HasMinimizeButton = false;
        HasMaximizeButton = false;
        DialogTheme.Apply(this);

        var panel = new StackPanel { Margin = new Thickness(12) };
        panel.Children.Add(new TextBlock
        {
            Text = $"Remote '{remote.Name}'\n{remote.Url}",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        });

        if (remote.IsUnencrypted)
        {
            panel.Children.Add(Warning("The URL uses http. The password goes to the server without encryption."));
        }

        if (!remote.VerifySsl)
        {
            panel.Children.Add(Warning("Conan does not verify the certificate of this server. Another server can act as this server."));
        }

        foreach (var file in credentialFiles)
        {
            panel.Children.Add(Warning(
                $"Conan reads credentials from {file} before it uses this password. If that file has credentials for this remote, Conan uses them instead.",
                KnownMonikers.StatusInformation));
        }

        _user = new TextBox { Text = remote.User ?? string.Empty, Padding = new Thickness(2) };
        AddField(panel, "_User name:", "UserName", _user);
        _password = new PasswordBox();
        AddField(panel, "_Password or token:", "Password", _password);

        panel.Children.Add(new TextBlock
        {
            Text = "VsConan does not keep the password. Conan gets it for this log-in only, and keeps a token in the Conan home. "
                + "If the server can give you a token, use the token instead of your password.",
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.8,
            Margin = new Thickness(0, 8, 0, 0),
        });

        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(_status, "Status");
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        panel.Children.Add(_status);

        _ok = new Button { Content = "_Log In", IsDefault = true, MinWidth = 75, Margin = new Thickness(0, 0, 8, 0) };
        _ok.Click += (_, _) => _jtf.RunAsync(LogInAsync).FileAndForget("VsConan/LogIn");
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 75 };
        AutomationProperties.SetAutomationId(_ok, "LogIn");
        AutomationProperties.SetAutomationId(cancel, "Cancel");

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        buttons.Children.Add(_ok);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;

        _user.TextChanged += (_, _) => UpdateOk();
        _password.PasswordChanged += (_, _) => UpdateOk();
        UpdateOk();
        Loaded += (_, _) => (_user.Text.Length == 0 ? (Control)_user : _password).Focus();
    }

    /// <summary>The user that Conan has for the remote after the log-in.</summary>
    public string? LoggedInUser { get; private set; }

    protected override void OnClosing(CancelEventArgs e)
    {
        _closing.Cancel();
        base.OnClosing(e);
    }

    private void UpdateOk() => _ok.IsEnabled = !_running && _user.Text.Trim().Length > 0 && _password.SecurePassword.Length > 0;

    private async Task LogInAsync()
    {
        await _jtf.SwitchToMainThreadAsync();
        if (!_ok.IsEnabled) return;

        var user = _user.Text.Trim();
        _running = true;
        _user.IsEnabled = _password.IsEnabled = false;
        UpdateOk();
        ShowStatus($"Logging in to '{_remote.Name}'...");
        string failure;
        try
        {
            var result = await _logIn(user, _password.Password, _closing.Token);
            await _jtf.SwitchToMainThreadAsync();
            if (result.Succeeded)
            {
                LoggedInUser = result.User ?? user;
                DialogResult = true;
                return;
            }

            failure = result.AuthFailure?.Problem == ConanAuthProblem.WrongCredentials
                ? "The remote rejected the user name or the password."
                : "Conan could not log in:\n" + LastLines(result.Error);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or Win32Exception)
        {
            await _jtf.SwitchToMainThreadAsync();
            failure = ex.Message;
        }
        finally
        {
            _running = false;
        }

        // Type the password again after a failure: the dialog does not keep it.
        _password.Clear();
        _user.IsEnabled = _password.IsEnabled = true;
        UpdateOk();
        ShowStatus(failure);
        _password.Focus();
    }

    private void ShowStatus(string text)
    {
        _status.Text = text;
        _status.Visibility = Visibility.Visible;
    }

    /// <summary>Adds a label and its control. Screen readers and UI automation get the label text as the name of the control.</summary>
    private static void AddField(Panel panel, string label, string automationId, Control control)
    {
        var labelControl = new Label { Content = label, Padding = new Thickness(0, 8, 0, 2), Target = control };
        AutomationProperties.SetLabeledBy(control, labelControl);
        AutomationProperties.SetAutomationId(control, automationId);
        panel.Children.Add(labelControl);
        panel.Children.Add(control);
    }

    private static string LastLines(string? log) =>
        string.Join("\n", (log ?? string.Empty).Split('\n').Select(line => line.TrimEnd()).Where(line => line.Length > 0).Reverse().Take(3).Reverse());

    private static UIElement Warning(string text, ImageMoniker? moniker = null)
    {
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        var image = new CrispImage { Moniker = moniker ?? KnownMonikers.StatusWarning, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 6, 0) };
        DockPanel.SetDock(image, Dock.Left);
        row.Children.Add(image);
        row.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        return row;
    }
}
