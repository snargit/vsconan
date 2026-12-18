using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Threading;
using Newtonsoft.Json;
using VsConan.Core;
using Task = System.Threading.Tasks.Task;

namespace VsConan;

/// <summary>
/// Keeps an opened folder's Conan dependencies installed ahead of VS's CMake integration, and
/// implements the Conan menu commands. VS does the configure and build from the
/// CMakeUserPresets.json that <see cref="DependencySync"/> writes.
/// </summary>
internal sealed class ConanController
{
    private readonly AsyncPackage _package;
    private readonly ConanOutputPane _output;
    private readonly ConanCacheMeter _cacheMeter;
    private const string ConanExecutable = "conan";

    private CancellationTokenSource _folderSession = new();
    private string? _openFolder;
    /// <summary><see cref="Idle"/>, <see cref="InstallRunning"/> or <see cref="BuildRunning"/>: one at a time.</summary>
    private int _busy;
    private const int Idle = 0;
    private const int InstallRunning = 1;
    private const int BuildRunning = 2;
    private ConanInputWatcher? _watcher;
    /// <summary>Set when the Conan inputs changed during an install, to recheck when it finishes.</summary>
    private int _recheckAfterInstall;
    /// <summary>Set while the out-of-date info bar is showing, so changes don't stack info bars.</summary>
    private int _prompting;
    // For each remote that stopped an install: the log-in info bar, and the folder to install again.
    // The bar is null while it opens, and while the log-in dialog from it is open. Main thread only.
    private readonly Dictionary<string, (ActionInfoBar? Bar, ConanProject Project)> _logInPrompts = new(StringComparer.Ordinal);

    /// <param name="cacheMeter">Measures the Conan cache for Conan.ShowStatus. The controller invalidates it when an install or build ends.</param>
    public ConanController(AsyncPackage package, ConanOutputPane output, ConanCacheMeter cacheMeter)
    {
        _package = package;
        _output = output;
        _cacheMeter = cacheMeter;
    }

    /// <summary>
    /// True when the open folder is one VsConan manages (a conanfile and CMakeLists.txt, or a Conan workspace). Checked live,
    /// so the commands appear as soon as the files are added.
    /// </summary>
    public bool IsActive => ConanProject.IsConanCMakeProject(_openFolder);

    /// <summary>
    /// True when the open folder is a workspace whose packages are separate CMake projects, the only
    /// kind Build Workspace builds: Build All already builds a single CMake project in order.
    /// </summary>
    public bool BuildsPackagesSeparately => ConanProject.Find(_openFolder)?.BuildsPackagesSeparately == true;

    /// <summary>True while VsConan installs or builds the open folder.</summary>
    public bool IsBusy => Volatile.Read(ref _busy) != Idle;

    /// <summary>
    /// Raised (on any thread) when an install or build ends, because Conan can have added packages
    /// to the cache, and when the user logs in to a remote or logs out.
    /// </summary>
    public event Action? CacheMayHaveChanged;

    /// <summary>The user logged out of a remote, so Conan Explorer shows the new state.</summary>
    public void OnRemoteLogInChanged() => CacheMayHaveChanged?.Invoke();

    /// <summary>
    /// The user logged in to <paramref name="remote"/>. If the remote stopped an install, the log-in
    /// info bar closes. Then, if <paramref name="offerInstall"/>, an info bar offers to install again.
    /// </summary>
    /// <param name="offerInstall">False after Conan.LogIn: the caller installs again itself.</param>
    public async Task OnLoggedInAsync(string remote, bool offerInstall = true)
    {
        OnRemoteLogInChanged();
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (!_logInPrompts.TryGetValue(remote, out var prompt)) return;
        _logInPrompts.Remove(remote);
        prompt.Bar?.Close();
        if (!offerInstall) return;
        await ActionInfoBar.ShowAsync(
            _package,
            $"Logged in to remote '{remote}'.",
            KnownMonikers.StatusOK,
            new (string, Action)[] { ("Install Again", () => InstallAgain(prompt.Project)) });
    }

    /// <summary>Conan, run in the project folder so Conan honours a .conanrc there (see <see cref="ConanCli"/>).</summary>
    private static ConanCli Cli(ConanProject project) => new(ConanExecutable, project.RootDirectory);

    /// <summary>
    /// Folders VsConan manages are paused as they open (<see cref="CMakePauseOnOpen"/>), and left paused
    /// when they close (<see cref="OnBeforeFolderClosed"/>), so this runs before VS configures anything.
    /// Any other folder is left alone.
    /// </summary>
    public async Task OnFolderOpenedAsync(string folder, CancellationToken cancellationToken)
    {
        _folderSession = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _openFolder = folder;

        try
        {
            var project = ConanProject.Find(folder);
            if (project is null)
            {
                // Not ours. The only thing to do is undo our own pause, should the folder have
                // stopped being a Conan project (e.g. the conanfile was deleted) since we closed it.
                // Open() writes nothing unless VsConan paused this folder.
                new CMakeGate(folder).Open();
                return;
            }

            StartWatching(project);

            var settings = VsConanSettings.Load(project.RootDirectory);
            if (settings.HostProfiles.Count == 0)
            {
                await RunFirstTimeSetupAsync(project, settings, cancellationToken);
                return;
            }

            await SyncAsync(project, settings, force: false);
        }
        catch (Exception ex)
        {
            ReportException(ex);
        }
    }

    /// <summary>
    /// The first time a Conan folder opens, asks for profiles in a window rather than pointing at the
    /// menu. Shown once per folder: after "Not now", the folder opens normally and the menu is the way in.
    /// </summary>
    private async Task RunFirstTimeSetupAsync(ConanProject project, VsConanSettings settings, CancellationToken cancellationToken)
    {
        var directory = project.RootDirectory;
        var gate = new CMakeGate(directory);
        if (VsConanState.Load(directory).FirstRunPromptShown)
        {
            gate.Open();
            return;
        }

        // Nobody to ask: CMake stays paused (configuring without the Conan toolchain would fail) until
        // automation selects profiles and installs. The window is still offered when someone opens it.
        if (Unattended.IsSet())
        {
            gate.Close();
            _output.WriteLine("No Conan profiles are selected for this folder. Visual Studio is unattended, so CMake stays paused "
                + "until Conan.SelectProfiles <profiles> and Conan.InstallDependencies run.");
            return;
        }

        // Configuring now would run without the Conan toolchain, so pause while the user decides.
        gate.Close();

        VsConanSettings? chosen = null;
        try
        {
            chosen = await PromptForSettingsAsync(project, settings, cancellationToken, firstRun: true);

            // Recorded only once the prompt has run, so a failure to list profiles (e.g. Conan not on
            // PATH) means the window is offered again next time.
            var state = VsConanState.Load(directory);
            state.FirstRunPromptShown = true;
            state.Save(directory);
        }
        finally
        {
            if (chosen is null)
            {
                gate.Open();
            }
        }

        if (chosen is null)
        {
            _output.WriteLine("Conan dependencies weren't installed. To set them up later, use Tools > Conan > Select Profiles...");
            return;
        }

        await SyncAsync(project, chosen, force: false);
    }

    /// <summary>
    /// Pauses CMake so that the next time this folder opens, Conan runs before VS configures, even if
    /// <see cref="CMakePauseOnOpen"/> doesn't run then.
    /// </summary>
    public void OnBeforeFolderClosed(string folder)
    {
        _folderSession.Cancel();
        _openFolder = null;
        _watcher?.Dispose();
        _watcher = null;

        try
        {
            var project = ConanProject.Find(folder);
            if (project is not null && VsConanSettings.Load(project.RootDirectory).HostProfiles.Count > 0)
            {
                new CMakeGate(project.RootDirectory).Close();
            }
        }
        catch (Exception ex)
        {
            _output.WriteLine($"VsConan: couldn't pause CMake integration for '{folder}': {ex.Message}");
        }
    }

    /// <summary>
    /// Conan.InstallDependencies. With arguments (automation) it runs without UI and reports to
    /// <see cref="CommandResult"/>; without, it's the menu command.
    /// </summary>
    public Task InstallAsync(string? arguments, CancellationToken cancellationToken) =>
        IsAutomation(arguments)
            ? RunAutomationAsync("Conan.InstallDependencies", arguments!, AutomateInstallAsync)
            : InstallInteractiveAsync(cancellationToken);

    /// <summary>Conan.SelectProfiles. With arguments it saves the given profiles without UI (and doesn't install).</summary>
    public Task SelectProfilesAsync(string? arguments, CancellationToken cancellationToken) =>
        IsAutomation(arguments)
            ? RunAutomationAsync("Conan.SelectProfiles", arguments!, AutomateSelectProfilesAsync)
            : SelectProfilesInteractiveAsync(cancellationToken);

    /// <summary>Conan.ShowStatus: writes the status to the Conan output pane, and to <see cref="CommandResult"/>.</summary>
    public Task ShowStatusAsync(string? arguments) =>
        RunAutomationAsync("Conan.ShowStatus", arguments ?? string.Empty, AutomateShowStatusAsync, showOutput: true);

    /// <summary>
    /// Conan.BuildWorkspace: installs if the dependencies are out of date, then builds the workspace's
    /// packages in dependency order (see <see cref="WorkspaceBuild"/>). With arguments it reports to
    /// <see cref="CommandResult"/>; without, it's the menu command and builds Visual Studio's selected configuration.
    /// </summary>
    public Task BuildWorkspaceAsync(string? arguments) =>
        IsAutomation(arguments)
            ? RunAutomationAsync("Conan.BuildWorkspace", arguments!, AutomateBuildWorkspaceAsync)
            : BuildWorkspaceInteractiveAsync();

    /// <summary>
    /// Conan.LogIn &lt;remote&gt;: opens the log-in dialog for the remote, and reports to
    /// <see cref="CommandResult"/> when the dialog closes. The user types the password into the
    /// dialog, so the caller never gets it. Automation only: it is never visible on a menu.
    /// </summary>
    public Task LogInAsync(string? arguments) =>
        RunAutomationAsync("Conan.LogIn", arguments ?? string.Empty, AutomateLogInAsync);

    private static bool IsAutomation(string? arguments) => !string.IsNullOrWhiteSpace(arguments);

    private async Task InstallInteractiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            var project = await FindOpenProjectAsync();
            if (project is null)
            {
                return;
            }

            var settings = VsConanSettings.Load(project.RootDirectory);
            if (settings.HostProfiles.Count == 0)
            {
                settings = await PromptForSettingsAsync(project, settings, cancellationToken);
                if (settings is null)
                {
                    return;
                }
            }

            await SyncAsync(project, settings, force: true);
        }
        catch (Exception ex)
        {
            ReportException(ex);
        }
    }

    private async Task SelectProfilesInteractiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            var project = await FindOpenProjectAsync();
            if (project is null)
            {
                return;
            }

            var settings = await PromptForSettingsAsync(project, VsConanSettings.Load(project.RootDirectory), cancellationToken);
            if (settings is not null)
            {
                // The fingerprint includes the profiles, so this installs only if the selection changed.
                await SyncAsync(project, settings, force: false);
            }
        }
        catch (Exception ex)
        {
            ReportException(ex);
        }
    }

    /// <summary>
    /// Runs a command for automation: no UI, and the outcome is written to .vs/VsConan/command-result.json
    /// ("running", then "succeeded" or "failed") because VS commands can't return values.
    /// </summary>
    private async Task RunAutomationAsync(
        string command,
        string arguments,
        Func<ConanProject, AutomationArguments, Task<object>> body,
        bool showOutput = false)
    {
        var parsed = AutomationArguments.Parse(arguments);
        var project = ConanProject.Find(_openFolder);
        if (project is null)
        {
            // Not reachable through VS (the commands are disabled then), but keep a trace if it is.
            _output.WriteLine($"{command}: no Conan CMake project is open.");
            return;
        }

        var directory = project.RootDirectory;
        var result = new CommandResult { Id = parsed.RequestId, Command = command, StartedAt = DateTimeOffset.Now };
        try
        {
            result.Save(directory);
            if (parsed.Errors.Count > 0)
            {
                throw new AutomationException(string.Join(" ", parsed.Errors));
            }

            result.Result = await body(project, parsed);
            result.State = CommandResult.Succeeded;
        }
        catch (Exception ex)
        {
            result.State = CommandResult.Failed;
            result.Error = DescribeForCaller(ex);
            result.Result = (ex as AutomationException)?.Result;
        }

        result.CompletedAt = DateTimeOffset.Now;
        result.Save(directory);

        var id = parsed.RequestId is null ? string.Empty : $" [{parsed.RequestId}]";
        _output.WriteLine($"{command}{id}: {result.State}{(result.Error is null ? string.Empty : $": {result.Error}")}");
        if (showOutput && result.Result is not null)
        {
            // Not activated: an automated call shouldn't change what the Output window shows.
            _output.WriteLine(JsonConvert.SerializeObject(result.Result, Formatting.Indented));
        }
    }

    private async Task<object> AutomateSelectProfilesAsync(ConanProject project, AutomationArguments arguments)
    {
        if (arguments.HostProfiles.Count == 0)
        {
            throw new AutomationException(
                "Pass the host profiles to install, e.g. Conan.SelectProfiles default debug /build:default.");
        }

        await TaskScheduler.Default;
        var cli = Cli(project);
        var available = await cli.ListProfilesAsync(_folderSession.Token);
        var current = VsConanSettings.Load(project.RootDirectory);
        var buildProfile = arguments.BuildProfile ?? current.BuildProfile;
        var error = ProfileChoice.Validate(available, arguments.HostProfiles, buildProfile, out var hosts);
        if (error is not null)
        {
            throw new AutomationException(error);
        }

        current.HostProfiles = hosts;
        current.BuildProfile = buildProfile;
        current.Save(project.RootDirectory);

        // Profiles are chosen now, so the first-run window has nothing left to offer.
        var state = VsConanState.Load(project.RootDirectory);
        state.FirstRunPromptShown = true;
        state.Save(project.RootDirectory);

        return await ProjectStatus.CreateAsync(project, cli, available, _folderSession.Token, Installing);
    }

    private async Task<object> AutomateLogInAsync(ConanProject project, AutomationArguments arguments)
    {
        if (arguments.Words.Count != 1)
        {
            throw new AutomationException("Pass the name of one remote, for example Conan.LogIn conancenter. Conan Explorer lists the remotes.");
        }

        var remote = arguments.Words[0];
        var outcome = await RemoteLogIn.ShowDialogAsync(_package, _output, Cli(project), remote);
        switch (outcome.Status)
        {
            case LogInStatus.LoggedIn:
                await OnLoggedInAsync(remote, offerInstall: false);
                return LogInReport.LoggedIn(remote, outcome.User);
            case LogInStatus.Cancelled:
                var cancelled = LogInReport.Cancelled(remote);
                throw new AutomationException($"The user closed the log-in dialog for remote '{remote}' without a log-in.", cancelled);
            case LogInStatus.Unattended:
                throw new AutomationException(CallerHints.LogInUnattended(remote));
            default:
                throw new AutomationException(outcome.Message!);
        }
    }

    private async Task<object> AutomateInstallAsync(ConanProject project, AutomationArguments arguments)
    {
        var settings = VsConanSettings.Load(project.RootDirectory);
        if (settings.HostProfiles.Count == 0)
        {
            throw new AutomationException(
                "No Conan profiles are selected for this folder. Run Conan.SelectProfiles <profiles> first.");
        }

        return InstallReport.Create(project, await InstallWhenIdleAsync(project, settings, arguments.Force, activateOutput: false));
    }

    /// <summary>
    /// One install or build at a time: waits for the running one (e.g. an install started by an input
    /// change) and then installs, which usually finds the dependencies up to date.
    /// </summary>
    private async Task<SyncResult> InstallWhenIdleAsync(ConanProject project, VsConanSettings settings, bool force, bool activateOutput)
    {
        while (true)
        {
            while (Volatile.Read(ref _busy) != Idle)
            {
                await Task.Delay(500, _folderSession.Token);
            }

            try
            {
                return await SyncCoreAsync(project, settings, force, activateOutput);
            }
            catch (InvalidOperationException ex) when (ex.Message is AlreadyRunning or AlreadyBuilding)
            {
                // Another one started in between: wait for that one too.
            }
        }
    }

    private async Task<object> AutomateBuildWorkspaceAsync(ConanProject project, AutomationArguments arguments)
    {
        if (!project.BuildsPackagesSeparately)
        {
            throw new AutomationException(CallerHints.BuildWorkspaceNeedsPackages(
                project.Kind == ConanProjectKind.Workspace ? "workspace" : "conanfile"));
        }

        var settings = VsConanSettings.Load(project.RootDirectory);
        if (settings.HostProfiles.Count == 0)
        {
            throw new AutomationException(
                "No Conan profiles are selected for this folder. Run Conan.SelectProfiles <profiles> first.");
        }

        var install = InstallReport.Create(project, await InstallWhenIdleAsync(project, settings, force: false, activateOutput: false));
        var preset = ChooseConfigurePreset(project, arguments.ConfigurePreset)
            ?? throw new AutomationException(CallerHints.ChooseConfigurePreset(
                DependencySync.CurrentConfigurePresetNames(project), arguments.ConfigurePreset));

        var result = await BuildCoreAsync(project, preset, activateOutput: false);
        var report = BuildReport.Create(project, install, result);
        if (!result.Succeeded)
        {
            var failed = report.Packages.First(p => p.Outcome is "failed" or "noConfiguration" or "compilerMismatch");
            throw new AutomationException(
                failed.Outcome switch
                {
                    "failed" => $"{failed.Folder} failed to build with {preset}; the result has its errorOutput.",
                    "compilerMismatch" => $"{failed.Folder} was configured with a different compiler from Conan's build environment, so it wasn't built; see the hints.",
                    _ => $"{failed.Folder} has no {preset} configure preset.",
                },
                report);
        }

        return report;
    }

    private async Task BuildWorkspaceInteractiveAsync()
    {
        try
        {
            var project = await FindOpenProjectAsync();
            if (project is null || !project.BuildsPackagesSeparately)
            {
                return; // The menu item is only shown for such a workspace.
            }

            var settings = VsConanSettings.Load(project.RootDirectory);
            if (settings.HostProfiles.Count == 0)
            {
                _output.WriteLine("No Conan profiles are selected for this folder. Use Tools > Conan > Select Profiles... first.");
                await _output.ActivateAsync();
                return;
            }

            await _output.ActivateAsync();
            await InstallWhenIdleAsync(project, settings, force: false, activateOutput: true);

            var preset = ChooseConfigurePreset(project, requested: null);
            if (preset is null)
            {
                var presets = DependencySync.CurrentConfigurePresetNames(project);
                _output.WriteLine(presets.Count == 0
                    ? "There are no configure presets to build: install the dependencies first (Tools > Conan > Install Dependencies)."
                    : "Choose a configuration in the toolbar, then build the workspace again. Its configurations: " + string.Join(", ", presets) + ".");
                return;
            }

            await BuildCoreAsync(project, preset, activateOutput: true);
        }
        catch (OperationCanceledException)
        {
            _output.WriteLine("Workspace build cancelled.");
        }
        catch (Exception ex)
        {
            ReportException(ex);
        }
    }

    /// <summary>
    /// The configure preset to build: the requested one, else the one selected in Visual Studio's
    /// toolbar, else the only one; null if none of those is one of the packages' presets.
    /// </summary>
    private static string? ChooseConfigurePreset(ConanProject project, string? requested)
    {
        var presets = DependencySync.CurrentConfigurePresetNames(project);
        if (requested is not null)
        {
            return presets.Contains(requested) ? requested : null;
        }

        var active = WorkspaceBuild.ActiveConfigurePreset(project.RootDirectory);
        if (active is not null && presets.Contains(active))
        {
            return active;
        }

        return presets.Count == 1 ? presets[0] : null;
    }

    /// <summary>
    /// Builds the packages. If any had to be configured, CMake is paused for the build and resumed
    /// after it, so Visual Studio loads its CMake projects again: it doesn't notice a configure it didn't
    /// run, and keeps reporting the configure that failed before the package's dependencies were built.
    /// </summary>
    private async Task<WorkspaceBuildResult> BuildCoreAsync(ConanProject project, string preset, bool activateOutput)
    {
        var running = Interlocked.CompareExchange(ref _busy, BuildRunning, Idle);
        if (running != Idle)
        {
            throw new InvalidOperationException(running == BuildRunning ? AlreadyBuilding : AlreadyRunning);
        }

        var cancellationToken = _folderSession.Token;
        var gate = new CMakeGate(project.RootDirectory);
        var paused = false;
        try
        {
            await TaskScheduler.Default;
            var unconfigured = WorkspaceBuild.UnconfiguredPackages(project, preset);
            if (unconfigured.Count > 0)
            {
                paused = gate.IsCMakeEnabled;
                gate.Close();
            }

            if (activateOutput && !Unattended.IsSet())
            {
                await _output.ActivateAsync();
            }

            await SetStatusTextAsync($"Conan: building the workspace ({preset})...");
            await TaskScheduler.Default;
            var (cmake, ninja, installer) = VisualStudioTools();
            var result = await new WorkspaceBuild(cmake, ninja, installer).RunAsync(project, preset, _output.WriteLine, cancellationToken);

            var built = result.Packages.Count(p => p.Outcome == PackageBuildOutcome.Built);
            _output.WriteLine($"========== Workspace build: {built} of {result.Packages.Count} package(s) built ({preset}) ==========");
            if (paused)
            {
                _output.WriteLine("Visual Studio reloads its CMake projects to pick up the packages that were configured.");
            }

            await SetStatusTextAsync(result.Succeeded ? "Conan: workspace built" : "Conan: workspace build failed");
            return result;
        }
        finally
        {
            // As after an install: resume even on failure, unless the folder is closing.
            if (paused && !cancellationToken.IsCancellationRequested)
            {
                gate.Open();
            }

            ReleaseBusy(project);
        }
    }

    /// <summary>
    /// The folders of the cmake.exe and ninja.exe that come with this Visual Studio, so a package's
    /// build folder is configured by the same CMake as Visual Studio uses, and of the installer's
    /// vswhere.exe, which Conan's vcvarsall.bat call runs; nulls to use those on PATH.
    /// </summary>
    private static (string? CMake, string? Ninja, string? Installer) VisualStudioTools()
    {
        string? cmake = null, ninja = null;
        try
        {
            var ide = Path.GetDirectoryName(Process.GetCurrentProcess().MainModule!.FileName)!;
            var root = Path.Combine(ide, "CommonExtensions", "Microsoft", "CMake");
            cmake = Path.Combine(root, "CMake", "bin");
            ninja = Path.Combine(root, "Ninja");
            cmake = File.Exists(Path.Combine(cmake, "cmake.exe")) ? cmake : null;
            ninja = Directory.Exists(ninja) ? ninja : null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
        }

        var installer = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer");
        return (cmake, ninja, File.Exists(Path.Combine(installer, "vswhere.exe")) ? installer : null);
    }

    private async Task<object> AutomateShowStatusAsync(ConanProject project, AutomationArguments arguments)
    {
        await TaskScheduler.Default;
        var cli = Cli(project);
        var available = await cli.ListProfilesAsync(_folderSession.Token);
        return await ProjectStatus.CreateAsync(project, cli, available, _folderSession.Token, Installing, Building, _cacheMeter);
    }

    private bool Installing => Volatile.Read(ref _busy) == InstallRunning;

    private bool Building => Volatile.Read(ref _busy) == BuildRunning;

    private string DescribeForCaller(Exception ex) => ex switch
    {
        AutomationException or InvalidOperationException => ex.Message,
        OperationCanceledException => "Cancelled: the folder is closing or Visual Studio is exiting.",
        Win32Exception => $"Could not run '{ConanExecutable}': {ex.Message}. Make sure Conan 2 is installed and on PATH.",
        _ => ex.Message,
    };

    private const string AlreadyRunning = "A Conan install is already running.";
    private const string AlreadyBuilding = "A workspace build is running.";

    /// <summary>The menu commands' install: reports to the Conan output pane rather than throwing.</summary>
    private async Task SyncAsync(ConanProject project, VsConanSettings settings, bool force)
    {
        try
        {
            await SyncCoreAsync(project, settings, force);
        }
        catch (OperationCanceledException)
        {
            _output.WriteLine("Conan install cancelled; it will run again the next time this folder opens.");
        }
        catch (InvalidOperationException ex) when (ex.Message == AlreadyRunning)
        {
            _output.WriteLine(ex.Message);
        }
        catch (InvalidOperationException ex) when (ex.Message == AlreadyBuilding)
        {
            // Installing would rewrite the generated files the build is using: install when it finishes.
            Interlocked.Exchange(ref _recheckAfterInstall, 1);
            _output.WriteLine("The Conan install waits for the workspace build to finish.");
        }
    }

    private async Task<SyncResult> SyncCoreAsync(ConanProject project, VsConanSettings settings, bool force, bool activateOutput = true)
    {
        var running = Interlocked.CompareExchange(ref _busy, InstallRunning, Idle);
        if (running != Idle)
        {
            throw new InvalidOperationException(running == BuildRunning ? AlreadyBuilding : AlreadyRunning);
        }

        var cancellationToken = _folderSession.Token;
        try
        {
            var cli = Cli(project);
            await TaskScheduler.Default;
            var willInstall = force || !await DependencySync.IsUpToDateAsync(project, settings, cli, cancellationToken);
            if (willInstall)
            {
                if (!project.HasRootConanfile)
                {
                    _output.WriteLine($"Warning: {project.ConanfilePath} doesn't appear to define root_conanfile(). "
                        + "Without it, the workspace's install generates no CMake toolchain or presets for Visual Studio.");
                }
                else if (!project.UsesCmakeLayout)
                {
                    _output.WriteLine($"Warning: {project.ConanfilePath} doesn't appear to use cmake_layout. "
                        + "Without it, CMake presets for different profiles will have clashing names.");
                }

                if (activateOutput && !Unattended.IsSet())
                {
                    await _output.ActivateAsync();
                }

                await SetStatusTextAsync("Conan: installing dependencies (CMake paused)...");
            }

            await TaskScheduler.Default;
            // Already checked above, so either install (force) or just resume CMake (up to date).
            var result = willInstall
                ? await new DependencySync(cli).RunAsync(project, settings, force: true, _output.WriteLine, cancellationToken)
                : UpToDate(project);
            ReportResult(result);
            await OfferLogInAsync(project, result);
            await OfferTargetsViewOnceAsync(project, result);

            if (willInstall && project.BuildsPackagesSeparately && result.Profiles.Any(r => r.Succeeded))
            {
                _output.WriteLine("Visual Studio configures each package of the workspace separately, and a package fails to configure "
                    + "until the workspace packages it uses are built. Use Tools > Conan > Build Workspace to build them in dependency order.");
            }

            if (willInstall)
            {
                var failed = result.Profiles.Count(r => !r.Succeeded);
                await SetStatusTextAsync(result.Outcome switch
                {
                    SyncOutcome.Installed => "Conan: dependencies installed",
                    SyncOutcome.PartiallyFailed when result.Profiles.FirstOrDefault(r => r.AuthFailure is not null)?.AuthFailure is { } auth =>
                        $"Conan: {failed} of {result.Profiles.Count} profile(s) failed: {auth.Describe()}",
                    SyncOutcome.PartiallyFailed => $"Conan: {failed} of {result.Profiles.Count} profile(s) failed",
                    SyncOutcome.ConanTooOld => "Conan: workspaces need a newer Conan",
                    _ => "Conan: install skipped",
                });
            }

            return result;
        }
        finally
        {
            ReleaseBusy(project);
        }
    }

    /// <summary>Ends an install or build, and checks the inputs again if they changed while it ran.</summary>
    private void ReleaseBusy(ConanProject project)
    {
        Interlocked.Exchange(ref _busy, Idle);
        // An install can use a Conan home that the meter does not know by name, so invalidate all the caches.
        _cacheMeter.InvalidateAll();
        CacheMayHaveChanged?.Invoke();
        if (Interlocked.Exchange(ref _recheckAfterInstall, 0) == 1)
        {
            _package.JoinableTaskFactory
                .RunAsync(() => OnInputsChangedAsync(project, new[] { "files changed during the install or build" }))
                .FileAndForget("VsConan/RecheckAfterInstall");
        }
    }

    /// <summary>Watches the open project's Conan inputs for changes while the folder is open.</summary>
    private void StartWatching(ConanProject project)
    {
        _watcher?.Dispose();
        var cli = Cli(project);
        _watcher = new ConanInputWatcher(
            project.RootDirectory,
            async cancellationToken =>
            {
                try
                {
                    return await cli.ConfigHomeAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    return null; // Conan missing or broken: there are no profiles to watch.
                }
            },
            reasons => _package.JoinableTaskFactory
                .RunAsync(() => OnInputsChangedAsync(project, reasons))
                .FileAndForget("VsConan/InputsChanged"),
            project.IsWorkspace ? WorkspacePackageFoldersAsync : null);
        _ = _watcher.StartAsync();

        async Task<IReadOnlyList<string>?> WorkspacePackageFoldersAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await cli.WorkspacePackageFoldersAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                return null; // Conan missing, too old or can't read the workspace: watch what was found before.
            }
        }
    }

    /// <summary>The result of a sync that found nothing to do; resumes CMake as DependencySync would.</summary>
    private static SyncResult UpToDate(ConanProject project)
    {
        new CMakeGate(project.RootDirectory).Open();
        return new SyncResult(SyncOutcome.UpToDate, Array.Empty<ProfileInstallResult>());
    }

    /// <summary>
    /// Called (debounced, from <see cref="ConanInputWatcher"/>) when the conanfile, conan.lock,
    /// conandata.yml, .conanrc, a workspace's conanws.py, conanws.yml or package inputs, or the
    /// Conan profiles change. If the install is now out of date, offers
    /// to reinstall in an info bar, or reinstalls straight away if the project has autoInstallOnChange.
    /// </summary>
    private async Task OnInputsChangedAsync(ConanProject project, IReadOnlyList<string> reasons)
    {
        try
        {
            var settings = VsConanSettings.Load(project.RootDirectory);
            if (settings.HostProfiles.Count == 0 || _folderSession.IsCancellationRequested)
            {
                return;
            }

            if (Volatile.Read(ref _busy) != Idle)
            {
                Interlocked.Exchange(ref _recheckAfterInstall, 1);
                return;
            }

            await TaskScheduler.Default;
            if (await DependencySync.IsUpToDateAsync(project, settings, Cli(project), _folderSession.Token))
            {
                return;
            }

            var why = string.Join("; ", reasons);
            _output.WriteLine($"Conan dependencies are out of date: {why}.");

            // Checked before the info bar, so turning auto-install on takes effect even while an
            // earlier info bar is still showing (clicking it later finds nothing left to install).
            // Unattended, nobody would see the info bar.
            if (settings.AutoInstallOnChange || Unattended.IsSet())
            {
                await SyncAsync(project, settings, force: false);
                return;
            }

            // One info bar at a time: it already offers to install whatever has changed since.
            if (Interlocked.Exchange(ref _prompting, 1) == 1)
            {
                return;
            }

            void Reinstall() => _package.JoinableTaskFactory
                .RunAsync(() => SyncAsync(project, VsConanSettings.Load(project.RootDirectory), force: false))
                .FileAndForget("VsConan/ReinstallOnChange");

            var shown = await OutOfDateInfoBar.ShowAsync(
                _package,
                $"Conan dependencies are out of date ({why}).",
                onInstallNow: Reinstall,
                onAlwaysInstall: () =>
                {
                    var latest = VsConanSettings.Load(project.RootDirectory);
                    latest.AutoInstallOnChange = true;
                    latest.Save(project.RootDirectory);
                    Reinstall();
                },
                onClosed: () => Interlocked.Exchange(ref _prompting, 0));
            if (!shown)
            {
                Interlocked.Exchange(ref _prompting, 0);
                _output.WriteLine("Run Tools > Conan > Install Dependencies to update them.");
            }
        }
        catch (Exception ex)
        {
            ReportException(ex);
        }
    }

    /// <summary>
    /// After a folder's first successful install, offers to switch Solution Explorer to the CMake
    /// Targets View (the Folder View is the default). Offered once per folder.
    /// </summary>
    private async Task OfferTargetsViewOnceAsync(ConanProject project, SyncResult result)
    {
        if (!result.Profiles.Any(r => r.Succeeded))
        {
            return;
        }

        var state = VsConanState.Load(project.RootDirectory);
        if (state.TargetsViewHintShown || Unattended.IsSet())
        {
            return;
        }

        state.TargetsViewHintShown = true;
        state.Save(project.RootDirectory);
        await TargetsViewInfoBar.ShowAsync(_package, _output);
    }

    /// <summary>Shows the profile picker; saves and returns the new settings, or null if cancelled.</summary>
    private async Task<VsConanSettings?> PromptForSettingsAsync(
        ConanProject project, VsConanSettings current, CancellationToken cancellationToken, bool firstRun = false)
    {
        await TaskScheduler.Default;
        var profiles = await Cli(project).ListProfilesAsync(cancellationToken);

        await _package.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
        if (profiles.Count == 0)
        {
            _output.WriteLine("No Conan profiles found. Create one with 'conan profile detect'.");
            await _output.ActivateAsync();
            return null;
        }

        var dialog = new ProfileSelectionDialog(profiles, current, firstRun ? project : null);
        if (dialog.ShowModal() != true)
        {
            return null;
        }

        var settings = dialog.GetSettings();
        settings.AutoInstallOnChange = current.AutoInstallOnChange;
        settings.Save(project.RootDirectory);
        return settings;
    }

    private async Task<ConanProject?> FindOpenProjectAsync()
    {
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();

        // In Open Folder mode the "solution directory" is the opened folder.
        string? directory = null;
        if (await _package.GetServiceAsync(typeof(SVsSolution)) is IVsSolution solution
            && ErrorHandler.Succeeded(solution.GetSolutionInfo(out var solutionDirectory, out _, out _)))
        {
            directory = solutionDirectory;
        }

        var project = ConanProject.Find(directory);
        if (project is null)
        {
            _output.WriteLine(string.IsNullOrEmpty(directory)
                ? "No folder is open. Open the folder containing your conanfile (File > Open > Folder)."
                : $"'{directory}' isn't a Conan CMake project: it needs a conanfile.py or conanfile.txt "
                    + "and a CMakeLists.txt at its root, or a Conan workspace's conanws.py or conanws.yml.");
            await _output.ActivateAsync();
        }

        return project;
    }

    private void ReportResult(SyncResult result)
    {
        if (result.Outcome is SyncOutcome.UpToDate or SyncOutcome.UserPresetsNotOwned or SyncOutcome.ConanTooOld)
        {
            return;
        }

        _output.WriteLine("========== Conan install summary ==========");
        foreach (var profile in result.Profiles)
        {
            _output.WriteLine(profile.Succeeded
                ? $"  {profile.Profile}: succeeded"
                : profile.AuthFailure is { } auth
                    ? $"  {profile.Profile}: FAILED (exit code {profile.ExitCode}): {auth.Describe()}"
                    : $"  {profile.Profile}: FAILED (exit code {profile.ExitCode})");
        }

        foreach (var auth in AuthFailures(result))
        {
            _output.WriteLine($"To log in to remote '{auth.Remote}', select Log In on the info bar, or right-click the remote in "
                + "Conan Explorer (View > Other Windows > Conan Explorer) and select Log In. Then install again. "
                + "VsConan runs Conan without a console, so Conan cannot ask for the password here.");
        }

        if (result.Profiles.Any(r => r.Succeeded))
        {
            _output.WriteLine("CMake integration resumed. Choose a 'conan-<profile>-<build type>' configuration "
                + "from the toolbar to configure and build.");
        }
    }

    /// <summary>The first authentication failure for each remote that stopped an install of a profile.</summary>
    private static IEnumerable<ConanAuthFailure> AuthFailures(SyncResult result) => result.Profiles
        .Where(r => !r.Succeeded && r.AuthFailure is not null)
        .Select(r => r.AuthFailure!)
        .GroupBy(auth => auth.Remote, StringComparer.Ordinal)
        .Select(group => group.First());

    /// <summary>
    /// After a remote stopped an install, shows an info bar with a link to the log-in dialog. The
    /// info bar does not open the dialog itself, also after an install that automation started.
    /// One info bar at a time for each remote.
    /// </summary>
    private async Task OfferLogInAsync(ConanProject project, SyncResult result)
    {
        if (Unattended.IsSet()) return;

        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        foreach (var auth in AuthFailures(result))
        {
            var remote = auth.Remote;
            if (_logInPrompts.ContainsKey(remote)) continue;
            _logInPrompts[remote] = (null, project);

            ActionInfoBar? bar = null;
            void Closed()
            {
                if (_logInPrompts.TryGetValue(remote, out var prompt) && prompt.Bar == bar) _logInPrompts.Remove(remote);
            }

            bar = await ActionInfoBar.ShowAsync(
                _package,
                $"Conan could not install the dependencies: {auth.Describe()}.",
                KnownMonikers.StatusWarning,
                new (string, Action)[] { ("Log In...", () => LogIn(project, remote)) },
                Closed);
            if (bar is null)
            {
                _logInPrompts.Remove(remote);
            }
            else if (_logInPrompts.ContainsKey(remote))
            {
                _logInPrompts[remote] = (bar, project);
            }
        }
    }

    /// <summary>The Log In link on the info bar. The click closed the info bar.</summary>
    private void LogIn(ConanProject project, string remote)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        // Keep an entry while the dialog is open, so that a log-in offers to install again.
        _logInPrompts[remote] = (null, project);
        _package.JoinableTaskFactory.RunAsync(async () =>
        {
            if (await RemoteLogIn.LogInAsync(_package, _output, Cli(project), remote))
            {
                await OnLoggedInAsync(remote);
                return;
            }

            await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (_logInPrompts.TryGetValue(remote, out var prompt) && prompt.Bar is null) _logInPrompts.Remove(remote);
        }).FileAndForget("VsConan/LogIn");
    }

    /// <summary>Installs the folder again, if it is still open.</summary>
    private void InstallAgain(ConanProject project) => _package.JoinableTaskFactory.RunAsync(async () =>
    {
        // The menu commands give the folder with a final separator, and the folder events without one.
        static string Key(string folder) => Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (ConanProject.Find(_openFolder) is not { } current
            || !string.Equals(Key(current.RootDirectory), Key(project.RootDirectory), StringComparison.OrdinalIgnoreCase))
        {
            _output.WriteLine($"VsConan did not install again, because the folder '{project.RootDirectory}' is not open.");
            return;
        }

        await SyncAsync(current, VsConanSettings.Load(current.RootDirectory), force: true);
    }).FileAndForget("VsConan/InstallAgain");

    private void ReportException(Exception ex)
    {
        if (ex is OperationCanceledException)
        {
            return;
        }

        if (ex is Win32Exception)
        {
            _output.WriteLine($"Could not run '{ConanExecutable}': {ex.Message}. Make sure Conan 2 is installed and on PATH.");
        }
        else
        {
            _output.WriteLine($"VsConan error: {ex}");
        }

        _package.JoinableTaskFactory.RunAsync(_output.ActivateAsync).FileAndForget("VsConan/ActivateOutput");
    }

    private async Task SetStatusTextAsync(string text)
    {
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (await _package.GetServiceAsync(typeof(SVsStatusbar)) is IVsStatusbar statusBar)
        {
            statusBar.SetText(text);
        }
    }

    /// <summary>A problem with an automation request; the message is for the caller.</summary>
    private sealed class AutomationException : Exception
    {
        public AutomationException(string message, object? result = null)
            : base(message)
        {
            Result = result;
        }

        /// <summary>What the command did before it failed, for the caller (e.g. a <see cref="BuildReport"/>).</summary>
        public object? Result { get; }
    }
}
