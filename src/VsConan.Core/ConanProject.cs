using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace VsConan.Core;

public enum ConanProjectKind
{
    /// <summary>A conanfile at the root, installed with <c>conan install</c>.</summary>
    Conanfile,

    /// <summary>
    /// A Conan workspace (conanws.py or conanws.yml) whose root CMakeLists.txt builds all its packages
    /// as one CMake project, installed with <c>conan workspace super-install</c>.
    /// </summary>
    Workspace,
}

/// <summary>
/// A folder VsConan manages: a CMake project whose dependencies come from Conan, either through a
/// conanfile or as a Conan workspace. Any other folder is left alone.
/// </summary>
public sealed class ConanProject
{
    /// <summary>
    /// The files that define a Conan workspace, in the order Conan reads them. conanws.py defines
    /// root_conanfile(), the conanfile whose generators and layout the super-install uses.
    /// </summary>
    public static readonly IReadOnlyList<string> WorkspaceFileNames = new[] { "conanws.py", "conanws.yml" };

    // The only files 'conan install <folder>' accepts. Other Conan artifacts (conan.lock,
    // conandata.yml) can't be installed on their own, so they don't make a folder a Conan project.
    private static readonly string[] ConanfileNames = { "conanfile.py", "conanfile.txt" };

    private const string CMakeListsName = "CMakeLists.txt";

    private ConanProject(string rootDirectory, ConanProjectKind kind, string conanfilePath, bool usesCmakeLayout, bool hasRootConanfile)
    {
        RootDirectory = rootDirectory;
        Kind = kind;
        ConanfilePath = conanfilePath;
        UsesCmakeLayout = usesCmakeLayout;
        HasRootConanfile = hasRootConanfile;
    }

    public string RootDirectory { get; }

    public ConanProjectKind Kind { get; }

    public bool IsWorkspace => Kind == ConanProjectKind.Workspace;

    /// <summary>The file that defines the install: the conanfile, or a workspace's conanws.py (else its conanws.yml).</summary>
    public string ConanfilePath { get; }

    /// <summary>
    /// True when the conanfile (for a workspace, conanws.py's root conanfile) appears to use
    /// cmake_layout. Without it, Conan names presets by build type only, so installing several
    /// profiles produces colliding preset names.
    /// </summary>
    public bool UsesCmakeLayout { get; }

    /// <summary>
    /// False for a workspace whose conanws.py doesn't appear to define root_conanfile(), or that has
    /// only a conanws.yml: its super-install then generates no toolchain or presets for VS to use.
    /// Always true for a conanfile.
    /// </summary>
    public bool HasRootConanfile { get; }

    /// <summary>
    /// Cheap check (file existence only) that <paramref name="directory"/> has a conanfile or a
    /// workspace file, and a CMakeLists.txt, at its root. Suitable for frequent calls such as
    /// command status queries.
    /// </summary>
    public static bool IsConanCMakeProject(string? directory) => FindDefinition(directory) is not null;

    /// <summary>
    /// Returns the Conan project rooted at <paramref name="directory"/>, or null unless it has a
    /// CMakeLists.txt and a conanfile or workspace file. A workspace file takes precedence over a
    /// conanfile (the root CMakeLists.txt is then the workspace's), and conanfile.py over
    /// conanfile.txt, as in Conan.
    /// </summary>
    public static ConanProject? Find(string? directory)
    {
        var definition = FindDefinition(directory);
        if (definition is null)
        {
            return null;
        }

        var (kind, path) = definition.Value;
        if (kind == ConanProjectKind.Conanfile)
        {
            return new ConanProject(directory!, kind, path, File.ReadAllText(path).Contains("cmake_layout"), hasRootConanfile: true);
        }

        // Only conanws.py can hold the root conanfile; a conanws.yml on its own just lists packages.
        var script = Path.Combine(directory!, WorkspaceFileNames[0]);
        var text = File.Exists(script) ? File.ReadAllText(script) : string.Empty;
        return new ConanProject(directory!, kind, path, text.Contains("cmake_layout"), text.Contains("root_conanfile"));
    }

    private static (ConanProjectKind Kind, string Path)? FindDefinition(string? directory)
    {
        if (string.IsNullOrEmpty(directory) || !File.Exists(Path.Combine(directory, CMakeListsName)))
        {
            return null;
        }

        var workspace = WorkspaceFileNames.Select(name => Path.Combine(directory, name)).FirstOrDefault(File.Exists);
        if (workspace is not null)
        {
            return (ConanProjectKind.Workspace, workspace);
        }

        var conanfile = ConanfileNames.Select(name => Path.Combine(directory, name)).FirstOrDefault(File.Exists);
        return conanfile is null ? null : (ConanProjectKind.Conanfile, conanfile);
    }
}
