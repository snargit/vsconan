# VsConan

A Visual Studio 2022 / 2026 extension that installs [Conan 2](https://conan.io) dependencies for a
C++ CMake project, once per Conan profile, and hands the result to Visual Studio's built-in CMake
integration to configure and build.

## Which folders VsConan manages

VsConan only acts on a folder opened with **File > Open > Folder** whose root contains either:

- a `conanfile.py` or `conanfile.txt` (the only files `conan install` accepts) and a
  `CMakeLists.txt`, or
- a Conan workspace's `conanws.py` or `conanws.yml`, with or without a root `CMakeLists.txt`
  (see [Conan workspaces](#conan-workspaces)).

For any other folder, VsConan does nothing: it runs no Conan commands, writes no files, and
hides the commands in the **Tools > Conan** menu. The only exception is
[Conan Explorer](#conan-explorer), which shows Conan's local cache and does not need a folder. Other setups include `.sln` solutions, plain CMake projects,
folders with only `conan.lock` or `conandata.yml`, and folders whose conanfile or
`CMakeLists.txt` is in a subfolder.

There is one exception. If a folder VsConan paused stops qualifying (for example, the conanfile
was deleted), VsConan resumes CMake for it on the next open.

## How it works

1. Open a folder containing a `conanfile.py` or `conanfile.txt` and a `CMakeLists.txt`
   (**File > Open > Folder**).
2. The first time the folder opens, VsConan pauses CMake and shows a window. It lists the
   profiles from `conan profile list`. Pick the host profiles to install and the build profile
   (`-pr:b`), then choose:
   - **Install** saves the choice per user in `.vs/VsConan/settings.json` and runs step 3.
   - **Not now** resumes CMake without installing anything.

   Either way, the window does not show again for that folder. To change the profiles later, use
   **Tools > Conan > Select Profiles...**.
3. VsConan runs this for each selected profile. **Tools > Conan > Install Dependencies** runs it
   again on demand:

   ```
   conan install <folder> -pr:h <profile> -pr:b <build profile> --build=missing --format=json
         -c tools.cmake.cmake_layout:build_folder_vars=['const.<profile>']
         -c tools.cmake.cmaketoolchain:generator=Ninja
         -c tools.cmake.cmaketoolchain:user_presets=
         -cc core:non_interactive=True
   ```

   Output goes to the **Conan** pane of the Output window.

   VsConan runs Conan without a console, so Conan cannot ask for a user name or a password.
   The `core:non_interactive` setting makes Conan stop with an error instead of a prompt that
   nobody can answer. If a remote needs a log-in, the install fails, and an info bar shows
   **Log In...** (see [Remotes](#remotes)).
4. Each install writes that profile's `CMakePresets.json`. VsConan rewrites its `toolchainFile`
   as `${sourceDir}/.../conan_toolchain.cmake`. Since Conan 2.3 that path is relative to the build
   folder, and CMake caches it as written. Visual Studio then reports "The toolchain file has
   changed" and offers to delete the cache on every reconfigure, and CMake before 4.5 warns that
   `CMAKE_TOOLCHAIN_FILE` was unused. When all profiles are done, VsConan writes a single
   `CMakeUserPresets.json` that includes them. Visual Studio reads that file, so each profile
   appears as a `conan-<profile>-<build type>` configuration. Visual Studio then runs the
   configure and build.
5. After a folder's first successful install, an info bar offers **Switch to CMake Targets View**.
   This view lists the project's CMake targets in Solution Explorer, which suits a CMake project
   better than the default Folder View. The link runs the CMake package's own view-switch
   command. If that is not possible, the Conan output pane explains how to switch with Solution
   Explorer's **Switch Views** button.

### Ordering: Conan runs before CMake configures

Visual Studio watches the presets and toolchain files, and Conan rewrites them during an install.
Left alone, the CMake integration would reload and reconfigure in the middle of an install, once
for each file Conan touches. VsConan prevents this in three ways:

- **CMake is paused during installs.** Before running Conan, VsConan sets `"enableCMake": false`
  in `.vs/CMakeWorkspaceSettings.json` (Visual Studio watches this file). It sets it back to
  `true` once everything is written, so Visual Studio configures once against the final state.
  If you disabled CMake yourself, VsConan leaves it disabled. Other settings in the file are kept
  (for a workspace without a root `CMakeLists.txt`, VsConan also sets `"sourceDirectory"` there).
- **`CMakeUserPresets.json` is written once.** Conan's per-install update of the file is turned
  off (`user_presets=`). VsConan writes the file itself, as a single file replacement, and only
  when the contents change. A hand-written `CMakeUserPresets.json` (one without a `vendor.conan`
  key) is never overwritten. For a workspace whose packages build separately, Conan writes a
  different file that Visual Studio does not read (see
  [A workspace without a root CMakeLists.txt](#a-workspace-without-a-root-cmakeliststxt)).
- **Folders start paused.** VsConan pauses CMake as a managed folder opens, before Visual
  Studio's CMake integration reads `"enableCMake"`. VsConan's package loads too late for that, so
  VsConan also includes a workspace settings provider, which Visual Studio creates while it opens
  a folder. That provider makes the pause and contributes no settings. VsConan also pauses CMake
  when a managed folder closes. Once loaded, VsConan compares a fingerprint of the Conan inputs
  (see below) with the last successful install. It runs Conan only if they differ, then resumes
  CMake. This covers the first open of a fresh clone too, where it also stops Visual Studio
  asking whether to enable CMake for a workspace with no root `CMakeLists.txt` (Visual Studio
  asks only while `"enableCMake"` is unset).

Some cases are best-effort:

- **Folder closed during an install, or VS exits.** The install is cancelled and CMake stays
  paused, so the next open finishes the install first.
- **Folder opened without VsConan.** If you uninstall or disable the extension, a managed folder
  can be left with `"enableCMake": false`. Remove the setting from
  `.vs/CMakeWorkspaceSettings.json`, or use **Project > CMake Workspace Settings**.

### Keeping dependencies up to date

The install is out of date when any of these changes:

- `conanfile.py` or `conanfile.txt`, `conan.lock`, or `conandata.yml` in the project folder
  (for a workspace, see [Conan workspaces](#conan-workspaces))
- the Conan home in use, from `CONAN_HOME` or a `.conanrc`
- a selected profile, **as Conan resolves it**. The fingerprint uses `conan profile show` output,
  so a change to a profile, or to a profile that it `include()`s, counts. A change to an
  unrelated profile does not count, and a profile saved again without changes does not count.

VsConan examines these items each time the folder opens. While the folder is open, VsConan
also watches them: those project files, the project's `.conanrc`, and the `profiles` folder of
the project's Conan home.
A burst of changes is treated as one, about two seconds after the last. Only a real difference
counts.

When the install is out of date, an info bar offers **Install now**, or
**Always install automatically**, which sets `"autoInstallOnChange": true` in the project's
`.vs/VsConan/settings.json`. With that set, VsConan reinstalls straight away without asking.
Either way, CMake is paused during the install as usual. If files change during an install,
VsConan examines them again when the install finishes.

Conan picks its home from a `.conanrc` (`conan_home=…`) in the working directory or any parent,
before `CONAN_HOME` and `~/.conan2`. So every `conan` command VsConan runs (profile list, profile
show, config home and install) runs in the project folder, and a project-specific Conan home is
honoured throughout. Only a `.conanrc` in the project folder itself is watched. If one in a
parent folder changes, the next check (on reopen, or the next watched change) picks it up.

### Requirements for the consuming project

- The conanfile must use `cmake_layout` (in `[layout]` or `layout()`). The profile name is added
  to the build folder and preset names through `build_folder_vars`. Without `cmake_layout`,
  presets from different profiles would have the same name.
- The conanfile must use the `CMakeToolchain` and `CMakeDeps` generators.
- The `compiler.version` in each MSVC profile must match a toolset that is installed
  (for example, 194 for VS 2022, 195 for VS 2026). Conan writes that toolset into the preset.

### Conan workspaces

A [Conan workspace](https://docs.conan.io/2/incubating.html#workspaces) groups several packages,
each with its own conanfile, in one folder. VsConan manages it in one of two ways:

- **With a root `CMakeLists.txt`**, which builds all the packages as one CMake project, as
  `conan new workspace` lays it out. [`samples/workspace`](samples/workspace) is an example.
  This section describes it.
- **Without one**, each package is its own CMake project. See
  [A workspace without a root CMakeLists.txt](#a-workspace-without-a-root-cmakeliststxt).

- **Install.** For each selected profile, VsConan runs `conan workspace super-install` in the
  folder, with the same `-pr:h`, `-pr:b`, `-c`, `--build=missing` and `--format=json` arguments
  as `conan install`. The presets come from the workspace's root conanfile.
- **Conan 2.35 or later.** It is the first release whose workspaces do not need
  `CONAN_WORKSPACE_ENABLE`. With an older Conan, VsConan installs nothing and resumes CMake, and
  the install's outcome is `conanTooOld`. Conan still calls workspaces experimental, and warns so
  in the output.
- **The root conanfile.** `conanws.py` must define `root_conanfile()`, returning a `ConanFile`
  that has settings, the `CMakeToolchain` and `CMakeDeps` generators, and `cmake_layout(self)` in
  `layout()`. Without it (for example, with only a `conanws.yml`), the super-install writes no
  toolchain or presets, and VsConan warns about it.
- **Which file defines the folder.** A workspace file takes precedence over a conanfile at the
  root. A package folder opened on its own, with its own `CMakeLists.txt`, is managed as an
  ordinary conanfile project.
- **Keeping up to date.** The install is also out of date when `conanws.py` or `conanws.yml`
  changes, or any package's `conanfile.py` or `conanfile.txt`, `conan.lock` or `conandata.yml`.
  VsConan takes the packages from `conan workspace info`, so a list that `conanws.py` computes
  counts too. While the folder is open, these files are watched as well, and the list of
  packages is read again when `conanws.py` or `conanws.yml` changes.

#### A workspace without a root CMakeLists.txt

Without a root `CMakeLists.txt`, each package is its own CMake project, with its own build
folders and presets. [`samples/workspace-packages`](samples/workspace-packages) is an example.
The Conan version needed, the package list and keeping up to date work as above. Adding or
removing the root `CMakeLists.txt` switches between the two ways, and the install is then out of
date.

- **Install.** For each selected profile, VsConan runs `conan workspace install`, with the same
  `-pr:h`, `-pr:b`, `-c` and `--build=missing` arguments as `conan install`. It installs each
  package in dependency order, the workspace's own packages as editables.
- **The presets of each install.** `conan workspace install` has no `--format=json`. Thus
  VsConan sets `tools.cmake.cmaketoolchain:user_presets=.vsconan/presets-<profile>.json`. Conan
  then writes this file in each package folder, with an include of the `CMakePresets.json` that
  the install generated for the package. Visual Studio does not read the file. VsConan deletes
  the file before each install and reads it after the install. If the file is not there after
  the install, the package has no presets for the profile. VsConan gets the dependency order
  from the lines `CMakeToolchain generated: <file>` in Conan's output. VsConan also writes a
  `.gitignore` file in each `.vsconan` folder, so Git ignores the files in the folder.
- **Each package's conanfile** needs settings, the `CMakeToolchain` and `CMakeDeps` generators,
  and `cmake_layout(self)` in `layout()`. There is no root conanfile, so `conanws.py` needs no
  `root_conanfile()`.
- **Presets.** VsConan writes a `CMakeUserPresets.json` in each package folder, listing that
  package's presets for every selected profile, with the toolchain file anchored to
  `${sourceDir}`. If the build folder is outside the package folder, the path goes up with `..`,
  for example `${sourceDir}/../out/app/...`. The configurations have the same `conan-<profile>-<build type>` names in every
  package. If any package has a hand-written `CMakeUserPresets.json`, VsConan installs nothing
  and the outcome is `userPresetsNotOwned`.
- **The projects Visual Studio loads.** VsConan sets `"sourceDirectory"` in
  `.vs/CMakeWorkspaceSettings.json` to the packages that have a `CMakeLists.txt`, dependencies
  first, and Visual Studio loads each as a CMake project. VsConan only replaces a list it wrote:
  if you set `"sourceDirectory"` yourself, it leaves yours and warns. It removes its own when the
  workspace gets a root `CMakeLists.txt`.
- **Building.** Use **Tools > Conan > Build Workspace**, which appears only for this kind of
  workspace. A package's workspace dependencies must be built before it: as editables, its
  `find_package` finds their headers in their folders and their libraries in their build
  folders, so until they are built it cannot even configure (`Library '...' not found in
  package`). Visual Studio cannot do that itself: **Build > Build All** builds only the package
  that holds the startup item, and Visual Studio keeps a package's failed configure until the
  folder is reloaded. See [Build Workspace](#build-workspace).
- **Results.** The status's `kind` is `workspacePerPackage`, and `configurePresets` lists the
  configurations of all the packages, each name once. The status has no `cmakeUsage`, because each
  package has its own.

#### Build Workspace

**Tools > Conan > Build Workspace** (`Conan.BuildWorkspace`) builds every package, dependencies
first, outside Visual Studio's own build:

1. If the dependencies are out of date, it installs them first, as **Install Dependencies**
   would.
2. It builds the configuration selected in Visual Studio's toolbar (a `conan-*` configure
   preset). If there is only one, it builds that one.
3. It builds the packages in the order VsConan installed them, which is Conan's dependency
   order, and the order of `"sourceDirectory"`. For each package, from the package folder, it
   runs Conan's `conanbuild.bat` (which sets up the compiler), then `cmake --preset <configure
   preset>` if the package has no build files yet, then `cmake --build --preset <build preset>`.
   It uses the CMake and Ninja that come with Visual Studio, and the same presets and build
   folders as Visual Studio, so Visual Studio's own builds afterwards are incremental.
4. It stops at the first package that fails, since the packages after it may need it. The
   output is in the **Conan** output pane, one `========== Building <package> ==========`
   section per package.
   It also stops, before building, at a package that Visual Studio configured with a
   different compiler from the one in Conan's build environment (see
   [Several MSVC versions](#several-msvc-versions)).
5. If it had to configure any package, it pauses CMake in Visual Studio during the build, and
   resumes it after. Visual Studio then reloads every package and replaces the configure
   errors from before the dependencies were built.

Once every package has been built, Visual Studio's own builds work for the package that you
edit. Run Build Workspace again after changing a package that others use, so that they are
rebuilt against it. After an install, the **Conan** pane says that packages need building, and
while any package has no build files for the selected configuration, the status has a hint
to run `Conan.BuildWorkspace`.

Build Workspace is not offered for a workspace with a root `CMakeLists.txt`, or for a single
conanfile: those are one CMake project, which **Build > Build All** builds in order. Run
through automation on such a folder, it fails with a hint that says so.

#### Several MSVC versions

If several MSVC versions are installed, set `compiler.update` in your Conan profile as well as
`compiler.version`. For example, MSVC 14.44 is `compiler.version=194` with
`compiler.update=4`.

Without `compiler.update`, Conan's presets name only the toolset family, such as `v143`.
Visual Studio and Conan can then pick different versions of it: Visual Studio configures with
the version it treats as that toolset's default, and Conan's build environment uses the
newest. The packages are then built with a different compiler from their Conan dependencies.
For Build Workspace, the problem is worse: its build finds the other compiler, and CMake
discards the package's cache and reconfigures without Conan's toolchain, which fails at the first
`find_package`.

Build Workspace checks for this before it builds each package. If the compilers differ, it
stops, and the **Conan** pane names both compilers and the profile settings to add. After
changing the profile, run **Install Dependencies**, then **Project > Delete Cache and
Reconfigure** for the package, and build the workspace again. With `compiler.update` set, Conan
names the exact version in the presets, as `v143,version=14.44`, so Visual Studio uses that.
Changing the profile changes the package IDs, so Conan rebuilds any dependencies it builds from
source.

## Conan Explorer

The **Conan Explorer** window shows the Conan packages of the open folder, the Conan profiles,
the Conan remotes and the packages in Conan's local cache. To open the window, select
**View > Other Windows > Conan Explorer** or **Tools > Conan > Conan Explorer**. The window does not need an open folder.

The tree has four groups:

- **This Folder**: the dependencies of the open folder, for each host profile. This group is
  available only when the open folder is a Conan project.
- **Profiles**: the profiles in the Conan home.
- **Remotes**: the remotes in the Conan home, and the log-in state of each remote.
- **Local Cache**: the packages in Conan's local cache.

Conan runs in the open folder, as for the other commands, so a `.conanrc` in the folder selects
the Conan home. If no folder is open, Conan runs in your user profile folder. The top of the
window shows the Conan home.

The details pane shows the selected item. In a wide window, the details pane is at the right of
the tree. In a tall window, the details pane is below the tree. Next to a folder or a file that
exists, the pane shows an **Open** link. Click **Open** to open the folder in File Explorer, or
to open the file in the editor.

### This Folder

This Folder has an item for each host profile in the settings of the folder. Below each
profile item, the tree shows the dependency graph of the last successful install for that
profile. The direct dependencies of the folder are at the first level. Expand a dependency to
see its own dependencies.

Each dependency shows its reference and what the install did for its binary. For example, the
binary was in the cache, Conan downloaded it, or Conan built it. The tree also shows if the
dependency is a tool requirement or a test requirement.

VsConan records the graph when an install is successful. VsConan keeps the graph in
`.vs/VsConan/graphs.json` in the folder. This file has the references, the revisions, the
package IDs, the settings and the options of the packages. It does not have URLs, folders,
environment values or configuration values. If a profile has no successful install, the tree
shows "not installed" for that profile.

The details pane shows this information:

- For a profile item: the host profile, the build profile, the time of the install and the
  number of packages in each state.
- For a dependency: the reference, the package ID, the settings and the options. If the package
  is in the cache, the pane also shows its cache folders and the size of the package folder.

Conan does not report the dependency graph of a workspace whose packages build separately (see
[Conan workspaces](#conan-workspaces)). For this type of workspace, This Folder shows a message
and no graph.

### Profiles

Profiles has an item for each profile that `conan profile list` shows. The details pane shows
the profile as Conan resolves it for an install, from `conan profile show`. The pane shows the
file of the profile, the settings, the settings for some packages only, the options, the tool
requirements and the configuration.

> **Note:** Agents and other tools can read the details pane through UI automation. Thus, the
> pane does not show the values of environment variables. It shows only their names. The pane
> also hides configuration values whose names contain `password`, `secret`, `token`,
> `credential`, `api_key`, `private_key` or `auth`. It also hides values that contain a URL
> with a user name and a password.

To open a profile in the editor, double-click the profile, or select the profile and push
Enter.

### Remotes

Remotes has an item for each remote that `conan remote list` shows. Each item shows the log-in
state of the remote, for example `logged in as alice`, `alice, not logged in` or `anonymous`.
A disabled remote has a different icon, and its item also shows `disabled`.

The details pane shows the URL, the settings of the remote and the log-in state. It shows a
warning if the URL uses `http`, or if Conan does not verify the certificate of the server. The
pane never shows a password or a token. Conan does not report them, and VsConan removes a user
name and a password from a URL before it shows the URL.

To log in to a remote:

1. In Conan Explorer, right-click the remote and select **Log In...**.
2. Make sure that the URL in the dialog is the URL of the correct server.
3. Type your user name.
4. Type your password, or an access token from the server.
5. Select **Log In**.
6. If the dialog shows that the remote rejected the user name or the password, do steps 3 to 5 again.

After a successful log-in, the dialog closes, and Conan Explorer shows the new log-in state.
Conan keeps a token for the remote in the Conan home, and uses this token for the installs that
follow.

To log out of a remote, right-click the remote and select **Log Out...**. Then select **OK** to
confirm. Conan deletes its token for the remote.

> **CAUTION:** Do not use your account password for a remote whose URL starts with `http://`.
> Conan sends the password to this server without encryption, and other persons on the network
> can read it.

If the server can give you an access token, use the token instead of your account password. You
can then delete the token on the server, and you do not have to change your password.

If a remote stops an install because it needs a log-in, an info bar shows **Log In...**. This
link opens the same dialog. After a successful log-in, an info bar shows **Install Again**,
which installs the dependencies of the folder again.

VsConan keeps the password secret:

- VsConan does not keep the password. When you select **Log In**, VsConan runs
  `conan remote login` and gives the password to Conan in the `CONAN_PASSWORD_<REMOTE>`
  environment variable of this one process.
- The password is not on a command line, in the **Conan** output pane, in an automation result
  or in a file. If Conan writes the password in its log, the output pane shows `******`.
- Agents and other tools can open the dialog through Visual Studio automation, with
  `Conan.LogIn` (see [Commands](#commands)). But they cannot read the password, because UI
  automation does not give the text of a password box.

> **Note:** Conan uses the credentials in `credentials.json` and in the `auth_remote.py` plug-in
> of the Conan home before a password from the environment. If one of these files is in the
> Conan home, the log-in dialog shows a note.

### Local Cache

Local Cache has five levels:

1. The recipe name, for example `fmt`.
2. The reference: the name, the version and, if they exist, the user and the channel (for
   example `fmt/11.0.2` or `pkg/0.1@me/dev`).
3. The recipe revisions, with the latest revision first.
4. The packages (binaries) of a recipe revision. Each package shows its package ID and a
   summary of its settings, for example `Windows x86_64 msvc 195 Release shared`.
5. The package revisions, with the latest revision first.

VsConan gets the items of a level from `conan list` when you expand the level above it. The
Local Cache item shows the number of references.

For a cache item, the details pane shows the reference, the revision and the time that Conan
created the revision. For a package, the pane also shows the settings, the options and the
requirements in the package ID. The pane also shows the cache folders of the item, from
`conan cache path`, and the size of a package folder.

To find a reference in Local Cache, type in the search box of the window. The search applies
only to Local Cache. The search finds the text in any part of the reference, and ignores case.
If the text contains `*` or `?`, the search compares the full reference with the text as a
wildcard pattern (for example `boost/*` or `*@me/*`).

For the Local Cache item, the details pane shows the storage folder of the cache and the disk
use. The storage folder is the value of the configuration `core.cache:storage_path`, or the
folder `p` in the Conan home. The disk use shows the total size and the size of each type of
folder:

| Row | Contents |
| --- | --- |
| **Packages** | The package folders. Builds use the files in these folders. |
| **Recipes** | The recipe files: the export folders and the export-source folders. |
| **Sources** | The source folders of the recipes. |
| **Build folders** | The build folders of the packages that Conan built from source. |
| **Downloads** | The archives that Conan downloaded, and the metadata files of the recipes and packages. |
| **Temporary files** | The temporary folder of the cache, and the build folders of builds that did not finish. |
| **Other** | The database of the cache, and other files, for example Git clones. |

VsConan measures the cache in the background, because the measurement of a large cache can take
approximately a minute. The **Measured** row shows the time of the measurement. A measurement
is out of date in these conditions:

- The measurement is older than one hour.
- VsConan installed or built the open folder after the measurement.
- You removed items from the cache, cleaned the cache, or clicked **Refresh** after the
  measurement.

When the details pane shows Local Cache, or when `Conan.ShowStatus` runs, VsConan measures the
cache again if the last measurement is out of date.

### Explorer commands

The toolbar and the context menu have these commands. To select more than one item, use
Ctrl+click and Shift+click.

| Command | Description |
| --- | --- |
| **Refresh** | Reads the install graphs of the folder, the profiles and the cache again. The tree keeps the expanded items that are still there. |
| **Open Profile** | Opens the file of the selected profile in the editor. This command is available only for a profile. |
| **Open Folder in File Explorer** | Opens the cache folder of the item: the export folder of a recipe, or the package folder of a package. |
| **Copy Folder Path** | Copies the path of the same folder. |
| **Copy Reference** (Ctrl+C) | Copies the full references of the selected items, one on each line (for example `fmt/11.0.2#<revision>:<package ID>`). For profiles, the command is **Copy Name**, and it copies the names of the profiles. |
| **Remove from Cache...** (Delete) | Removes the selected items from the cache with `conan remove <item> -c`. This command is available only for items in Local Cache. |
| **Clean Cache...** | Opens a dialog that removes parts of all the recipes and packages in the cache (see [Clean Cache](#clean-cache)). |
| **Remove Unused Packages...** | Opens a dialog that finds the packages that no install used for a time, and removes the packages that you select (see [Remove Unused Packages](#remove-unused-packages)). |
| **Log In...** | Opens the log-in dialog for the selected remote (see [Remotes](#remotes)). This command is available only on the context menu of a remote. |
| **Log Out...** | Deletes the token that Conan keeps for the selected remote, after you confirm. This command is available only for a remote that has a user. |

**Remove from Cache...** asks you to confirm one time for all the selected items:

- A recipe name removes all the references below it that the tree shows.
- VsConan also removes all the revisions and packages of each item.
- If the selection contains an item and an item inside it, VsConan removes only the outer item.
- The Task Status Center, at the left of the status bar, shows the progress. You can cancel the
  removal there. Conan's log goes to the **Conan** output pane.
- VsConan does not remove items while it installs or builds the open folder.

> **CAUTION:** Make sure that you select only the items to remove. You cannot undo a removal.
> Conan downloads or builds the packages again when a project needs them.

The tree refreshes after a removal, and after VsConan installs or builds the open folder.

### Free disk space

Two commands remove files from the cache to free disk space: **Clean Cache...** and **Remove
Unused Packages...**. Each command opens a dialog that shows the sizes. The dialog removes
nothing until you click its **Clean** or **Remove** button. Then the Task Status Center shows
the progress, and Conan's log goes to the **Conan** output pane. You cannot cancel a clean or a
removal. After a clean or a removal, VsConan measures the cache again and refreshes the tree.

VsConan does not clean the cache or remove packages while it installs or builds the open folder.

> **CAUTION:** Make sure that no other Conan command runs during a clean or a removal, for
> example in a terminal or in another instance of Visual Studio. You cannot undo a clean or a
> removal.

#### Clean Cache

**Clean Cache...** runs `conan cache clean`, which removes folders from all the recipes and
packages in the cache. The packages stay in the cache, and builds can use them. The dialog has a
check box for each part of the cache, with the size of the part from the last measurement:

| Check box | Selected by default | Result of the clean |
| --- | --- | --- |
| **Sources** | Yes | Conan gets the sources again if it must build a package from source. |
| **Temporary files and builds that did not finish** | Yes | No effect on builds. |
| **Build folders** | No | The `.pdb` files in the build folders are removed (see the caution). |
| **Downloads and metadata** | No | Conan downloads the archives again if it must. The metadata files are removed permanently. |

To clean the cache:

1. In Conan Explorer, click **Clean Cache...** on the toolbar.
2. Select the parts of the cache to clean.
3. Click **Clean**.

> **CAUTION:** Do not clean the build folders if you debug packages that Conan built from
> source. The build folders can contain the `.pdb` files of these packages. Without these
> files, the debugger cannot show the source code of the packages, and the linker can show
> warning LNK4099.

> **CAUTION:** Do not clean the downloads and metadata if a recipe or a package keeps metadata
> files, for example logs. Conan removes the metadata files permanently.

#### Remove Unused Packages

**Remove Unused Packages...** finds the recipe revisions and the binaries that no install or
build used for a time. It uses a dry run of `conan remove --lru`, because Conan records when an
install or a build uses a recipe revision or a binary.

To remove unused packages:

1. In Conan Explorer, click **Remove Unused Packages...** on the toolbar.
2. In **Not used for**, select 2 weeks, 4 weeks, 13 weeks or 26 weeks.
3. Clear the check box of each item to keep.
4. Click **Remove**.

The dialog shows each item with its size:

- A recipe revision shows the number of its binaries. The removal of a recipe revision also
  removes all its binaries.
- A binary that is not used, of a recipe revision that is used, shows as a separate item.
- VsConan keeps the items that the last install of the open folder used, for each host profile.
  The dialog shows these items, but you cannot select them.

Other projects can use the packages that you remove. Conan downloads or builds these packages
again when a project needs them.

## Automation

VsConan's commands have fixed names and accept arguments. Thus, anything that can control
Visual Studio through its automation object (`EnvDTE.DTE`) can select profiles, install
dependencies, build a workspace and read the status, without a dialog. Scripts, other extensions
and MCP servers can do this. Only `Conan.LogIn` opens a dialog, because only a person can type a
password.

VsConan does not include an MCP server. This section is the contract for an MCP server or
another tool that uses VsConan's commands.

### Commands

| Command | Arguments | Effect |
| --- | --- | --- |
| `Conan.ShowStatus` | `[/id:<token>]` | Reports the folder's status: selected profiles, whether the last install is up to date, whether CMake is paused, the `conan-*` configure presets, and `conan profile list`. Also prints it to the **Conan** output pane. |
| `Conan.SelectProfiles` | `<host profile>... [/build:<profile>] [/id:<token>]` | Saves the profiles to install, checked against `conan profile list`. It does not install. Run `Conan.InstallDependencies` next. |
| `Conan.InstallDependencies` | `[/force] [/id:<token>]` | Runs the installs for the saved profiles and writes `CMakeUserPresets.json`. Visual Studio then configures. `/force` reinstalls even if nothing has changed. |
| `Conan.BuildWorkspace` | `[/preset:<configure preset>] [/id:<token>]` | For a `workspacePerPackage` folder only: installs if out of date, then builds every package, dependencies first (see [Build Workspace](#build-workspace)). Without `/preset`, it builds the configuration selected in Visual Studio, or the only one. |
| `Conan.LogIn` | `<remote> [/id:<token>]` | Opens the log-in dialog for the remote (see [Remotes](#remotes)), and waits until the user closes the dialog. The user types the password into the dialog, and the result never has the password. This command is not on a menu. |

Argument syntax:

- Host profiles are separated by spaces or commas. Switches start with `/`, and unknown switches
  are reported as errors.
- For `Conan.LogIn`, the one word that is not a switch is the name of the remote.
- **Any** argument switches the command to automation mode: no dialogs, and the outcome goes to
  the result file. To run `Conan.InstallDependencies` or `Conan.ShowStatus` with nothing else
  to say, pass `/id:<token>`. `Conan.LogIn` is different: it always opens the log-in dialog,
  because only a person can type the password.
- Without arguments, `Conan.InstallDependencies`, `Conan.SelectProfiles` and
  `Conan.BuildWorkspace` behave exactly like the **Tools > Conan** menu items, dialogs included.

The commands are only enabled while the open folder is one VsConan manages. That means a
folder opened with **File > Open > Folder** whose root has a conanfile and a `CMakeLists.txt`, or a
Conan workspace file.
Otherwise `ExecuteCommand` fails with "Command ... is not available". `ExecuteCommand` also
cannot run while a modal dialog is open, such as VsConan's first-run window. Right after a folder opens, VsConan may not
have loaded yet, so `ExecuteCommand` can report the command as unavailable for a few seconds.
Callers should retry that error, and also `RPC_E_CALL_REJECTED` (Visual Studio busy).
While the log-in dialog of `Conan.LogIn` is open, its result stays `running`, and
`ExecuteCommand` cannot run other commands.

### Results

Visual Studio commands cannot return values, and installs can take a long time. So each command run with
arguments writes `<folder>/.vs/VsConan/command-result.json`. It writes the file when the command
starts, and again when it finishes:

```json
{
  "id": "42",
  "command": "Conan.InstallDependencies",
  "state": "succeeded",
  "startedAt": "2026-10-14T16:20:01.123+01:00",
  "completedAt": "2026-10-14T16:20:31.456+01:00",
  "result": {
    "outcome": "installed",
    "profiles": [ { "profile": "default", "succeeded": true, "exitCode": 0 } ],
    "configurePresets": [ "conan-default-release" ],
    "cmakeUsage": {
      "default": { "findPackages": [ "fmt" ], "targets": [ "fmt::fmt" ] }
    }
  }
}
```

- `state` is `running`, then `succeeded` or `failed`. When it is `failed`, `error` holds a message
  meant for the caller, such as `Unknown Conan profile(s): clang. Available profiles: default, debug.`
- `id` echoes `/id:<token>`. `command-result.json` holds only the most recent command's result,
  so poll until both `id` matches your token and `state` is not `running`. A request whose token
  is letters, digits, `-` and `_` (up to 64 characters) also gets its own file,
  `<folder>/.vs/VsConan/command-results/<token>.json`, which other callers' commands do not
  overwrite. Poll that one if several callers may run commands at the same time. Files older
  than a day are deleted.
- `result` depends on the command:
  - `Conan.ShowStatus` and `Conan.SelectProfiles` give a **status**: `folder`, `kind`
    (`conanfile`, `workspace`, or `workspacePerPackage` for a workspace without a root
    `CMakeLists.txt`), `conanfile` (the file that defines the install: for a
    workspace, `conanws.py` or else `conanws.yml`), `workspacePackages` (a workspace's package
    folders, when Conan can list them), `usesCmakeLayout`, `hostProfiles`, `buildProfile`,
    `upToDate`, `installing` (an install is running, so CMake is paused until it finishes),
    `building` (`Conan.BuildWorkspace` is running), `cmakePaused`, `configurePresets`,
    `availableProfiles` and `cmakeUsage`.
  - The status from `Conan.ShowStatus` also has `cache`, the disk use of the Conan cache from
    the last measurement. It has `measuring` (a measurement runs), `measuredAt` and `bytes`.
    `bytes` has `total`, `packages`, `recipes`, `source`, `build`, `download`, `temporary` and
    `other` (see [Local Cache](#local-cache)). `Conan.ShowStatus` does not wait for a
    measurement. Thus, `bytes` can come from an earlier measurement, or the status can have no
    `bytes`. If Conan cannot give the storage folder, the status has no `cache`.
    If the source, build and temporary folders have 2 GB or more, a hint tells the caller about
    **Clean Cache...** and **Remove Unused Packages...**. No automation command cleans the
    cache or removes packages.
  - `Conan.InstallDependencies` gives an **install report**: `outcome` (`installed`, `upToDate`,
    `partiallyFailed`, `userPresetsNotOwned`, or `conanTooOld` for a workspace and a Conan older
    than 2.35), `profiles` (the ones Conan ran for),
    `configurePresets` and `cmakeUsage`. A failed profile also has `errorOutput`: the last
    lines of Conan's output, which is where Conan reports the error. The full log is in the
    **Conan** output pane.
    If a remote stopped the install of a profile, the profile also has `authentication`, with
    `remote` (the name of the remote) and `problem`. The problem is `logInNeeded`,
    `wrongCredentials` (the remote rejected credentials that Conan got from the environment or
    from a file) or `permissionDenied`. For `permissionDenied`, `user` is the user that the
    remote rejected, if Conan reports it. A result never has a password or a token. The hints
    tell the caller to run `Conan.LogIn` or to ask the user to log in through Visual Studio,
    and never to ask for a password.
  - `Conan.BuildWorkspace` gives a **build report**: `configurePreset`, `install` (the install
    report of the install it ran first, usually `upToDate`) and `packages`, in build order. Each
    package has `folder` (relative to the workspace), `outcome` (`built`, `failed`, `notBuilt`
    because an earlier package failed, `noConfiguration` because the package has no such
    configure preset, or `compilerMismatch`) and `configured` (it had no build files, so CMake's
    configure step ran first). A failed package also has `exitCode` and `errorOutput`, the last
    lines of its output. A `compilerMismatch` package has `configuredCompiler` (in its CMake
    cache) and `buildCompiler` (in Conan's build environment), and a hint names the profile
    settings that fix it (see [Several MSVC versions](#several-msvc-versions)).
    If a package fails, `state` is `failed`, and the build report is still in `result`.
  - `Conan.LogIn` gives a **log-in report**: `remote`, `outcome` (`loggedIn`) and `user` (the
    user that Conan has for the remote). If the user closes the dialog without a log-in,
    `state` is `failed`, and `outcome` is `cancelled`. If Conan has no remote with that name,
    `state` is `failed`, and `error` gives the names of the remotes. A log-in report never has
    a password or a token.
- `cmakeUsage`, in both kinds of result, gives the `findPackages` names and link `targets` of
  each selected host profile's direct dependencies, as CMakeDeps lists them:
  - These are the names the recipes define, which often differ from the package names.
  - They come from each profile's last successful install and are kept in
    `.vs/VsConan/state.json`, so an `upToDate` install and the status report them too.
  - A profile whose install failed keeps the names from its last good install, just as it keeps
    that install's presets.
  - The names can differ between profiles when the conanfile's requirements depend on settings.
  - If `upToDate` is false, the names may not match the conanfile yet.
- All these results can have `hints`: a list of next steps, written for the caller and naming
  VsConan's commands. For example, a hint might say to run `Conan.SelectProfiles` because none
  are selected, or that the conanfile needs `cmake_layout`. Some say to ask the user first, for
  example before deleting a hand-written `CMakeUserPresets.json`. `hints` is left out when there is
  nothing to do. An agent can pass the hints on, or act on them, without knowing VsConan's rules
  itself.

Each command also writes a one-line summary to the **Conan** output pane. Automated commands
do not bring the pane forward. `Conan.InstallDependencies` and `Conan.BuildWorkspace` wait for an
install or build that is already running (for example, an install started because the conanfile
changed) and then run. An install that a change starts during a workspace build waits
until the build finishes.

### Unattended Visual Studio

When nobody is at Visual Studio, for example a hidden instance an agent drives, set the
environment variable `VSCONAN_UNATTENDED=1` for it. VsConan then shows no windows or info
bars:

- A folder without selected profiles keeps CMake paused, instead of showing the first-run
  window, until `Conan.SelectProfiles` and `Conan.InstallDependencies` run. To skip that,
  copy the folder's `.vs/VsConan/settings.json` from an attended checkout: the folder then
  installs when it opens.
- When the Conan inputs change, the dependencies are reinstalled straight away, as with
  **Always install automatically**.
- VsConan does not offer **Switch to CMake Targets View**.
- If a remote needs a log-in, VsConan shows no log-in info bar, and **Log In...** does not open
  the log-in dialog. The install result reports the remote in `authentication`. `Conan.LogIn`
  fails, and its hint tells the caller to ask the user to log in in a terminal.

### Example

From Windows PowerShell 5.1, which provides `Marshal.GetActiveObject`. Use
`VisualStudio.DTE.17.0` for VS 2022 and `VisualStudio.DTE.18.0` for VS 2026.

```powershell
$dte = [Runtime.InteropServices.Marshal]::GetActiveObject('VisualStudio.DTE.18.0')
$folder = Split-Path $dte.Solution.FullName   # in Open Folder mode, this is the opened folder

function Invoke-Conan($command, $arguments) {
    $id = [guid]::NewGuid().ToString('N')
    $dte.ExecuteCommand($command, "$arguments /id:$id")
    $path = Join-Path $folder '.vs\VsConan\command-result.json'
    do {
        Start-Sleep -Milliseconds 500
        $result = Get-Content $path -Raw -ErrorAction SilentlyContinue | ConvertFrom-Json
    } until ($result.id -eq $id -and $result.state -ne 'running')
    $result
}

Invoke-Conan 'Conan.ShowStatus' ''
Invoke-Conan 'Conan.SelectProfiles' 'default debug /build:default'
Invoke-Conan 'Conan.InstallDependencies' ''
Invoke-Conan 'Conan.BuildWorkspace' '/preset:conan-default-release'   # workspacePerPackage only
Invoke-Conan 'Conan.LogIn' 'mycompany'   # waits until the user closes the log-in dialog
```

`GetActiveObject` returns whichever instance of that Visual Studio version registered first. To
target a particular instance, look up its `!VisualStudio.DTE.<version>:<process id>` entry in the
Running Object Table. MCP servers that work with several instances need to do this.

### Agent skill

[`skills/vsconan`](skills/vsconan/SKILL.md) is an [Agent Skill](https://agentskills.io) that
teaches a coding agent to work with VsConan. It covers adding a dependency end to end, the rules
a conanfile must follow, profiles, remotes that need a log-in, which files not to edit, reading
results and hints, and unattended Visual Studio. The skill tells the agent never to ask for a
password, and never to clean the cache or remove packages. Agents that support skills load it when a task touches a VsConan
folder.

If the agent has no tools that run VsConan's commands, it uses the skill's
[`scripts/Invoke-VsConan.ps1`](skills/vsconan/scripts/Invoke-VsConan.ps1). The script finds the
Visual Studio that has the folder open, runs the command, waits, and prints the result JSON. It
runs in Windows PowerShell 5.1 and PowerShell 7.

To install it:

- **Claude Code**, as a plugin from this repository:

  ```
  claude plugin marketplace add snargit/vsconan
  claude plugin install vsconan@vsconan
  ```

  Or, in a session, `/plugin install vsconan --marketplace snargit/vsconan`.
- **Other agents**: copy `skills/vsconan` into the folder where the agent looks for skills. That
  is `~/.agents/skills` or a project's `.agents/skills` for Codex, and `~/.claude/skills` or
  `.claude/skills` for Claude Code without the plugin.

## Repository layout

| Path | Description |
| --- | --- |
| `src/VsConan.Core` | `netstandard2.0` library with no VS dependencies: Conan CLI wrapper, install orchestration, settings. |
| `src/VsConan` | The VSIX (VSSDK, in-process, .NET Framework 4.8): package, menu commands, output pane, profile dialog, Conan Explorer. |
| `tests/VsConan.Core.Tests` | xUnit tests for the core library. `Category=Integration` tests need `conan` on PATH. |
| `skills/vsconan` | The agent skill (see [Agent skill](#agent-skill)). |
| `.claude-plugin` | Makes the repository a Claude Code plugin marketplace for the skill. |

## Building

The VSIX needs full MSBuild, from a Visual Studio 2022+ installation with the
**Visual Studio extension development** workload:

```sh
msbuild VsConan.sln -restore -p:Configuration=Release
```

The package is written to `src/VsConan/bin/Release/net48/VsConan.vsix`.

### Debugging

To debug, open `VsConan.sln` in VS 2022 or VS 2026, make `VsConan` the startup project, and press
F5. This deploys the extension into that Visual Studio's experimental instance (root suffix `Exp`)
and launches it. `VsConan` is listed first in the solution so that it becomes the startup project
by default. If Visual Studio has already saved a different startup project, right-click
**VsConan** and choose **Set as Startup Project**.

Deploying and launching work differently in each version:

- **VS 2026.** Visual Studio's built-in VSIX debugger deploys and launches the extension. It only
  deploys if **Deploy** is ticked for `VsConan` in **Build > Configuration Manager**.
  `VsConan.sln` ticks it for the Debug configurations.
- **VS 2022.** The Debug build deploys the extension. The **Experimental Instance** profile in
  `src/VsConan/Properties/launchSettings.json` then starts `devenv.exe /rootsuffix Exp`.

How the build is set up:

- **BuildTools version.** The project uses `Microsoft.VSSDK.BuildTools` 17.x under VS 2022 and
  18.x under VS 2026. The deploy tasks load the building Visual Studio's own assemblies, so a
  single version cannot deploy to both.
- **Explicit SDK imports.** The 17.x tools need their targets imported after the .NET SDK's.
  Thus, `VsConan.csproj` imports `Sdk.props`/`Sdk.targets` explicitly instead of using
  `<Project Sdk=...>`.
- **Deployment.** Command-line builds only produce the `.vsix`. They never deploy it.

If deployment fails with `VSSDK1031: Extension '...' could not be found`, the experimental
instance is stale. Reset it from a Developer Command Prompt for that Visual Studio, then press F5
again:

```
CreateExpInstance /Reset /VSInstance=<version>_<instance id> /RootSuffix=Exp
```

The `<version>_<instance id>` part is the experimental hive's folder name under
`%LOCALAPPDATA%\Microsoft\VisualStudio`, without the `Exp` suffix (for example, `18.0_4e9aa619`).

Core tests run with the .NET SDK alone:

```sh
dotnet test tests/VsConan.Core.Tests                                   # all tests
dotnet test tests/VsConan.Core.Tests --filter Category!=Integration    # skip tests that call conan
```

## Continuous integration and releases

GitHub Actions workflows live in `.github/workflows`:

- **`ci.yml`** runs on every push to `main`, on pull requests, and on demand. It builds the
  solution in Release with Visual Studio's MSBuild and runs all the tests. Conan is installed so
  the integration tests run too. The resulting `.vsix` is uploaded as the `VsConan-vsix` build
  artifact.
- **`release.yml`** runs when a `v*` tag is pushed. It sets the tag's version in the VSIX
  manifest and the assemblies, builds, and tests. It then creates a GitHub release with
  `VsConan-<version>.vsix` attached and release notes generated from the commits.

To make a release:

```sh
git tag v0.2.0
git push origin v0.2.0
```

Tags must be `vMAJOR.MINOR.PATCH`. VSIX versions are purely numeric, so pre-release suffixes like
`-beta` are rejected. The versions in the source tree (`0.1.0`) are only used for local builds.
Releases take their version from the tag.
