using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace VsConan.Core;

/// <summary>
/// Pauses and resumes VS's CMake integration for a folder through the "enableCMake" setting in
/// .vs/CMakeWorkspaceSettings.json, which VS watches. While the gate is closed VS ignores the
/// presets and toolchain files Conan is rewriting, so it configures once afterwards instead of
/// once per file Conan touches.
/// </summary>
public sealed class CMakeGate
{
    private const string EnableCMake = "enableCMake";

    private readonly string _projectDirectory;

    public CMakeGate(string projectDirectory)
    {
        _projectDirectory = projectDirectory;
    }

    public static string GetPath(string projectDirectory) =>
        Path.Combine(projectDirectory, ".vs", "CMakeWorkspaceSettings.json");

    public bool IsCMakeEnabled
    {
        get
        {
            var value = ReadSettings()[EnableCMake];
            return value?.Type != JTokenType.Boolean || value.Value<bool>();
        }
    }

    /// <summary>
    /// Turns the CMake integration off. Does nothing if it's already off; if the user turned it
    /// off, <see cref="Open"/> won't turn it back on.
    /// </summary>
    public void Close()
    {
        if (!IsCMakeEnabled)
        {
            return;
        }

        // Record ownership before disabling: a stale marker is harmless, an unowned disable isn't.
        var state = VsConanState.Load(_projectDirectory);
        state.CMakeGateClosed = true;
        state.Save(_projectDirectory);

        WriteEnableCMake(false);
    }

    /// <summary>
    /// Called as <paramref name="folder"/> opens, before VS's CMake support reads the setting: pauses
    /// CMake if the folder is one VsConan is about to install for or ask about, so VS neither configures
    /// without Conan's toolchain nor, for a folder with no root CMakeLists.txt, asks whether to enable
    /// CMake. VsConan resumes it once it has installed, or once the user declines to choose profiles.
    /// A folder whose first-run profile window was declined is left alone, as is any other folder.
    /// </summary>
    public static void PauseAsFolderOpens(string folder)
    {
        var project = ConanProject.Find(folder);
        if (project is null)
        {
            return;
        }

        var directory = project.RootDirectory;
        if (VsConanSettings.Load(directory).HostProfiles.Count == 0 && VsConanState.Load(directory).FirstRunPromptShown)
        {
            return;
        }

        new CMakeGate(directory).Close();
    }

    /// <summary>Turns the CMake integration back on, if <see cref="Close"/> turned it off.</summary>
    public void Open()
    {
        var state = VsConanState.Load(_projectDirectory);
        if (!state.CMakeGateClosed)
        {
            return;
        }

        WriteEnableCMake(true);

        state.CMakeGateClosed = false;
        state.Save(_projectDirectory);
    }

    /// <summary>The settings in .vs/CMakeWorkspaceSettings.json; empty if there is no file.</summary>
    internal static JObject ReadSettings(string projectDirectory)
    {
        var path = GetPath(projectDirectory);
        return File.Exists(path) ? JObject.Parse(File.ReadAllText(path)) : new JObject();
    }

    internal static void WriteSettings(string projectDirectory, JObject settings) =>
        AtomicFile.WriteAllTextIfChanged(GetPath(projectDirectory), settings.ToString(Formatting.Indented));

    private JObject ReadSettings() => ReadSettings(_projectDirectory);

    private void WriteEnableCMake(bool value)
    {
        // Keep any other settings (e.g. sourceDirectory) in the file.
        var settings = ReadSettings();
        settings[EnableCMake] = value;
        WriteSettings(_projectDirectory, settings);
    }
}
