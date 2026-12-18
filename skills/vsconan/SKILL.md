---
name: vsconan
description: >-
  Use when working on a C++ CMake folder opened in Visual Studio (File > Open > Folder) whose root
  has a CMakeLists.txt and a conanfile.py or conanfile.txt, or a Conan workspace (conanws.py,
  conanws.yml), with the VsConan extension installed: adding, removing or upgrading Conan
  dependencies, changing conanfile options, conan.lock or conandata.yml, editing a workspace's
  packages, choosing Conan profiles, installing dependencies, or when Visual Studio's CMake is
  paused, has no conan-* configurations, configures without the Conan toolchain, or picks a
  different MSVC version from Conan (compilerMismatch, compiler.update). Installs go
  through VsConan's commands instead of running conan install in a shell.
license: MIT
---

# VsConan: Conan dependencies for a CMake folder in Visual Studio

VsConan installs a folder's Conan 2 dependencies once per selected Conan profile, then hands the
result to Visual Studio's CMake. It pauses CMake while Conan runs, and writes the
`CMakeUserPresets.json` that Visual Studio configures from. Each host profile gives
`conan-<profile>-<build type>` configurations, such as `conan-default-release`.

A `conan install` run in a shell skips all of that. Visual Studio reconfigures in the middle of
the install, and the presets VsConan publishes go stale. So **install through VsConan's commands,
never with `conan install`.**

VsConan only manages a folder opened with File > Open > Folder whose root has a conanfile and a
`CMakeLists.txt`, or a Conan workspace file (`conanws.py`, `conanws.yml`).
For anything else (a `.sln`, or a conanfile in a subfolder) it does nothing, and this skill
doesn't apply. For a workspace, also read [Conan workspaces](#conan-workspaces).

## How to run VsConan's commands

VsConan has five Visual Studio commands, and they report through result files:

| Command | Arguments | Does |
| --- | --- | --- |
| `Conan.ShowStatus` | | Reports the selected profiles, the available ones, whether the install is up to date or running, whether CMake is paused, and the `conan-*` presets. |
| `Conan.SelectProfiles` | `<host profile>... [/build:<profile>]` | Saves the profiles to install for. Doesn't install. |
| `Conan.InstallDependencies` | `[/force]` | Installs for the selected profiles and waits for any install already running. Visual Studio then configures. |
| `Conan.BuildWorkspace` | `[/preset:<configure preset>]` | Only when `kind` is `workspacePerPackage`: installs if out of date, then builds every package, dependencies first. Without `/preset`, builds the configuration selected in Visual Studio, or the only one. |
| `Conan.LogIn` | `<remote>` | Opens the log-in dialog for the remote in Visual Studio, and waits until the user closes it. The user types the password into the dialog, and you cannot read it. See [When a remote needs a log-in](#when-a-remote-needs-a-log-in). |

Pick the first of these ways to run them that you have:

1. **Tools that wrap them.** An MCP server or other integration for Visual Studio may offer tools
   that run these commands, for example `conan_status` or `conan_install`. Use those, because
   they already wait for the result.
2. **This skill's script**, from a shell on the same Windows machine. Use Windows PowerShell 5.1
   or PowerShell 7, with `scripts/Invoke-VsConan.ps1` in this skill's folder:

   ```powershell
   .\scripts\Invoke-VsConan.ps1 ShowStatus -Folder <project folder>
   .\scripts\Invoke-VsConan.ps1 SelectProfiles -HostProfiles default,debug -BuildProfile default -Folder <project folder>
   .\scripts\Invoke-VsConan.ps1 InstallDependencies [-Force] -Folder <project folder>
   .\scripts\Invoke-VsConan.ps1 BuildWorkspace [-Preset <configure preset>] -Folder <project folder>
   .\scripts\Invoke-VsConan.ps1 LogIn -Remote <remote> -Folder <project folder>
   ```

   The script finds the Visual Studio that has the folder open, runs the command and prints the
   result JSON. It exits with 0 if the command succeeded and 1 if it failed (see `error`). It
   exits with 2 if the command couldn't run at all, and writes the reason to standard error.
3. **Neither.** Ask the user to run **Tools > Conan > Install Dependencies** (or **Select
   Profiles...**) in Visual Studio. The outcome is shown in the **Conan** pane of the Output window.

## Reading results

A result has `state` (`succeeded` or `failed`), `error` when it failed, and `result`:

- **Status** (`ShowStatus`, `SelectProfiles`): `kind` (`conanfile`, `workspace` or `workspacePerPackage`),
  `conanfile`, `workspacePackages` (a workspace's package folders), `hostProfiles`,
  `buildProfile`, `availableProfiles`, `upToDate`, `installing`, `building`, `cmakePaused`,
  `usesCmakeLayout` and `configurePresets`. `ShowStatus` also gives `cache`, the disk use of the
  Conan cache: `measuring`, `measuredAt`, and `bytes` with `total`, `packages`, `recipes`,
  `source`, `build`, `download`, `temporary` and `other`. The sizes can come from an earlier
  measurement, or be missing while VsConan measures. See [Disk space in the Conan cache](#disk-space-in-the-conan-cache).
- **Install report** (`InstallDependencies`): `outcome` is `installed`, `upToDate`,
  `partiallyFailed`, `userPresetsNotOwned` or `conanTooOld`. It also has `profiles` (the ones
  Conan ran for) and `configurePresets`. Each profile has `succeeded`, plus `errorOutput` (the end of Conan's
  output) when it failed. If a remote stopped the install of a profile, the profile also has
  `authentication`. See [When a remote needs a log-in](#when-a-remote-needs-a-log-in).
- **Build report** (`BuildWorkspace`): `configurePreset`, `install` (the install report of the
  install it ran first) and `packages` in build order, each with `folder`, `outcome` (`built`,
  `failed`, `notBuilt` after an earlier failure, `noConfiguration`, or `compilerMismatch`) and
  `configured`. A failed package has `exitCode` and `errorOutput` (the end of its build output);
  `state` is then `failed`, and the report is still in `result`. A `compilerMismatch` package
  has `configuredCompiler` and `buildCompiler`; see
  [A workspace whose packages build separately](#a-workspace-whose-packages-build-separately).
- **Log-in report** (`LogIn`): `remote`, `outcome` and `user`. `outcome` is `loggedIn`, or
  `cancelled` when the user closed the dialog without a log-in. Then `state` is `failed`.
- **`cmakeUsage`**, in either: for each selected host profile, the `findPackages` names and link
  `targets` of its direct dependencies, from its last successful install.
- **`hints`**, in any of them: what to do next. Follow them. When a hint says to ask the user, ask
  before doing it, because it's about the user's own files or settings.

## Adding or changing a dependency

1. **Find the reference.** For example, `conan search "fmt/*" -r conancenter` lists the versions.
   Searching like this, and other Conan commands that don't install into this folder, are fine to
   run in a shell.
2. **Edit the conanfile.**
   - In `conanfile.txt`, add a line under `[requires]` (`fmt/11.0.2`), or under
     `[tool_requires]` for build tools. Set package options under `[options]`
     (`fmt/*:header_only=True`).
   - In `conanfile.py`, call `self.requires("fmt/11.0.2")` in `requirements()`, or set
     `requires`.
   - If there's a `conan.lock`, update it too: run `conan lock add --requires=fmt/11.0.2`, or
     recreate it with `conan lock create .`, both in the project folder. Otherwise the install
     fails with *Requirement ... not in lockfile*, and version ranges keep resolving to the locked
     versions.
3. **Install with `Conan.InstallDependencies`.** If Visual Studio runs VsConan unattended, or the
   user chose **Always install automatically**, VsConan may already be installing because the
   conanfile changed. `InstallDependencies` waits for that install and then reports it.
4. **Use the dependency in `CMakeLists.txt`.** Call `find_package(<name> REQUIRED CONFIG)` and
   `target_link_libraries(<your target> PRIVATE <target>)`. Take the names from `cmakeUsage` in
   the install report or the status (`findPackages` and `targets`, per profile), not from the
   package name, because recipes often define different ones (for example, `ZLIB` and
   `ZLIB::ZLIB` for the `zlib` package). If a profile has no `cmakeUsage` entry (for example, it
   was last installed by an older VsConan), look in its generators folder,
   `build/<profile>/<build type>/generators`:
   - every `<name>-config.cmake` or `<Name>Config.cmake` file there is a `find_package` name;
   - `conandeps_legacy.cmake` lists the targets of all direct dependencies.
5. **Build through Visual Studio.** It configures again by itself after the install.

To remove a dependency, delete it from both the conanfile and `CMakeLists.txt`, then install.

In a workspace, the conanfile and `CMakeLists.txt` to edit are those of the package that uses the
dependency. See [Conan workspaces](#conan-workspaces).

## Rules for the conanfile

VsConan needs these. If any are missing, the hints say so. Keep them when you edit the conanfile:

- **`cmake_layout`**: `cmake_layout(self)` in `layout()`, or `cmake_layout` under `[layout]`.
  VsConan names each profile's build folder and presets through it.
- **The `CMakeToolchain` and `CMakeDeps` generators**, under `[generators]` or in `generators`
  (or `generate()`). Without CMakeToolchain there are no presets for Visual Studio.
- **For MSVC, a `compiler.version` that matches an installed toolset** (194 for Visual Studio
  2022, 195 for Visual Studio 2026). Conan writes that toolset into the presets.
- **When several MSVC versions of one toolset are installed, also `compiler.update`.** MSVC 14.AB is
  `compiler.version=19A` with `compiler.update=B`, so 14.44 is 194 with update 4. Without it,
  Visual Studio may configure with one version and Conan's build environment use another (see
  `compilerMismatch` under
  [A workspace whose packages build separately](#a-workspace-whose-packages-build-separately)).
  With it, Conan names the exact version in the presets (`v143,version=14.44`), and both use it.
  The profile is the user's: ask before changing it.

## Conan workspaces

When the status's `kind` is `workspace`, the folder is a Conan workspace: several packages, each
with its own conanfile, listed in `conanws.yml` or computed by `conanws.py`. The root
`CMakeLists.txt` builds them all as one CMake project. VsConan installs with
`conan workspace super-install`, which needs Conan 2.35 or later.

- **The packages** are in `workspacePackages`. A dependency belongs in the conanfile of the
  package that uses it, and `find_package` and `target_link_libraries` go in that package's
  `CMakeLists.txt`. The rest of "Adding or changing a dependency" applies unchanged.
- **The root conanfile**, which `root_conanfile()` in `conanws.py` returns, generates the
  toolchain and presets. It has no requirements of its own; don't add dependencies there. It needs
  settings, the `CMakeToolchain` and `CMakeDeps` generators, and `cmake_layout(self)` in
  `layout()`. Without it, there are no presets, and the hints say so.
- **A package that uses another package of the workspace** requires it by its reference in
  `conanws.yml` (`self.requires("liba/0.1")`) and uses it with `find_package`, as it would an
  outside package. The root `CMakeLists.txt` must add the package used before the one that uses
  it. Follow the way it already adds packages.
- **Adding a package**: list it in `conanws.yml` (or as `conanws.py` computes the list), and add
  it to the root `CMakeLists.txt`. Then install.
- **`conanTooOld`**, or a hint that the workspace needs a newer Conan: nothing was installed. Ask
  the user to upgrade Conan, for example with `pip install -U conan`. Don't install the workspace
  with Conan in a shell instead.

### A workspace whose packages build separately

When `kind` is `workspacePerPackage`, the workspace has no root `CMakeLists.txt`: each package
is its own CMake project. VsConan installs with `conan workspace install`, which installs each
package in dependency order and the workspace's packages as editables. What's above applies,
except:

- **Each package's conanfile** follows the [rules for the conanfile](#rules-for-the-conanfile).
  There is no root conanfile, so `conanws.py` needs no `root_conanfile()`.
- **Each package** gets its own `CMakeUserPresets.json`, and Visual Studio loads each package
  with a `CMakeLists.txt` as a separate CMake project, from `"sourceDirectory"` in
  `.vs/CMakeWorkspaceSettings.json`, which VsConan writes in dependency order.
- **Build with `Conan.BuildWorkspace`**, not Visual Studio's Build All. A package's
  `find_package` finds its workspace dependencies' libraries in their build folders, so they must
  be built first, and until they are, the package fails to configure with `Library '...' not
  found in package`. Build All builds only the package that holds the startup item.
  `BuildWorkspace` builds every package in dependency order, configuring any that need it, and
  Visual Studio then reloads them, which clears those configure errors. Run it again after
  changing a package that others use. To fix a failed package, read its `errorOutput`.
- **`compilerMismatch`** means Visual Studio configured the package with a different compiler
  from Conan's build environment, which happens when several MSVC versions are installed and
  the profile has no `compiler.update`. `BuildWorkspace` doesn't build it, because CMake would
  discard the package's cache and lose Conan's toolchain. The hint names the profile settings
  (such as `compiler.version=194` and `compiler.update=4` for MSVC 14.44). Ask the user before
  changing their profile, since Conan then rebuilds the dependencies it built from source. Then
  run `InstallDependencies`, delete `CMakeCache.txt` in the build folder the hint names, and run
  `BuildWorkspace` again.
- **Don't add a root `CMakeLists.txt`** unless the user asks for one: it turns the workspace into
  one CMake project.
- **There's no `cmakeUsage`.** Read each package's `CMakeLists.txt` for how it uses its
  dependencies.

## Profiles

- Profiles live in the Conan home's `profiles` folder. To find the home, run `conan config home`
  **in the project folder**, because a `.conanrc` there can point to a project-specific home.
  `conan profile list` and `conan profile show -pr <name>` are safe to run.
- To add a profile, create a file in that folder, or run `conan profile detect --name <name>`.
  Then select it with `Conan.SelectProfiles`, which checks the names against
  `conan profile list`, and install.
- Editing a selected profile (or a profile it includes) makes the install out of date, so install
  again afterwards.
- Changing which profiles are selected changes which `conan-*` configurations Visual Studio
  offers. Ask the user before dropping a profile they selected.

## When a remote needs a log-in

VsConan runs Conan without a console, so Conan cannot ask for a user name or a password. If a
remote needs a log-in, the profile fails, and its `authentication` has `remote` (the name of the
remote) and `problem`:

- `logInNeeded`: Conan has no valid token for the remote.
- `wrongCredentials`: the remote rejected credentials that Conan got without a prompt, from a
  `CONAN_LOGIN_USERNAME` or `CONAN_PASSWORD` environment variable, `credentials.json` in the
  Conan home, or an authentication plug-in.
- `permissionDenied`: the remote does not let the user (`user`, if Conan reports it) get the
  package.

Passwords and tokens are personal data. Follow these rules:

- **Never ask the user for a password or a token.** Do not accept one in the chat. Do not put one
  on a command line, in a file or in an environment variable.
- **Do not run `conan remote login` yourself**, and do not run `conan install` in a shell to get
  past the failure.
- **Open the log-in dialog for the user** with `Conan.LogIn <remote>`. First, tell the user to
  type the user name and the password into the dialog in Visual Studio. The password box does
  not give its text to you. The command waits until the user closes the dialog.
- Or ask the user to log in in Visual Studio: select **Log In...** on the info bar, or
  right-click the remote in Conan Explorer (**View > Other Windows > Conan Explorer**) and select
  **Log In...**.
- Open the dialog only for `logInNeeded`. For `wrongCredentials`, ask the user to correct or
  remove those credentials first. For `permissionDenied`, ask the user to get permission, or to
  log in as another user.
- If the outcome is `cancelled`, do not run `Conan.LogIn` again unless the user agrees.
- If Visual Studio runs unattended, `Conan.LogIn` fails. Ask the user to log in in a terminal.
- When the outcome is `loggedIn`, or the user says that the log-in is done, run
  `Conan.InstallDependencies` again.

## Disk space in the Conan cache

- **Never clean the Conan cache or remove packages from it.** Do not run `conan cache clean` or
  `conan remove`, and do not delete folders in the cache. Other projects of the user can use
  these packages, and the build folders can contain the `.pdb` files that the user debugs with.
- No VsConan automation command cleans the cache or removes packages. Do not open the Clean
  Cache or Remove Unused Packages dialogs, and do not click their buttons.
- If the user asks for more disk space, or a hint says that the cache is large, tell the user
  about these commands in Conan Explorer (**View > Other Windows > Conan Explorer**):
  - **Clean Cache...** removes the sources, the temporary files and, if the user selects them,
    the build folders and the downloads.
  - **Remove Unused Packages...** removes the packages that no install used for a time. It keeps
    the packages of the open folder.
- You can use `cache.bytes` from `ShowStatus` to tell the user how much space each part uses.

## Files that belong to VsConan and Conan

Don't edit these by hand. VsConan rewrites them or relies on them:

- `CMakeUserPresets.json`, when it has a `vendor.conan` key (in each package of a
  `workspacePerPackage` workspace). A hand-written one is never overwritten, and the hints say
  so. It may be the user's: ask before removing it.
- The `build/<profile>/...` folders Conan generates.
- The `.vsconan/` folder in each package of a `workspacePerPackage` workspace. Conan writes a
  file there at each install, and VsConan reads the presets of the install from it.
- `.vs/VsConan/` (`settings.json` holds the user's chosen profiles; `state.json`; results).
- `"enableCMake"` in `.vs/CMakeWorkspaceSettings.json`. VsConan turns it off while installing
  and back on afterwards. It leaves it off if someone else turned it off. For a
  `workspacePerPackage` workspace, `"sourceDirectory"` there too.

## When something's wrong

| Symptom | What to do |
| --- | --- |
| The command isn't available, or not found | VsConan may still be loading (wait a few seconds and retry), a dialog may be open in Visual Studio (ask the user to close it), or the folder isn't one VsConan manages. If the command doesn't exist, VsConan isn't installed: install dependencies with Conan the way the project documents. |
| `cmakePaused` and no profiles selected | Select profiles, then install. |
| A profile failed (`partiallyFailed`) | Read its `errorOutput`, fix the cause in the conanfile or profile, and install again. |
| `Invalid setting` / `compiler.version` errors | The profile doesn't match an installed toolset or a valid setting. Fix the profile (ask the user if it's theirs), then install. |
| `Could not run 'conan'` | Conan 2 isn't on the PATH Visual Studio started with. Tell the user. |
| CMake prints *You have changed variables that require your cache to be deleted* (`CMAKE_CXX_COMPILER`), then fails at `find_package` | The `cl` found on PATH isn't the compiler the package was configured with, usually because several MSVC versions are installed. Don't run `cmake` or `cmake --build` for the package in your own shell, whose environment picks its own compiler. Build through Visual Studio, or with `Conan.BuildWorkspace` for `workspacePerPackage`, which checks for this first and reports `compilerMismatch`. To fix it, set `compiler.update` in the profile (ask the user), install again, and delete the package's `CMakeCache.txt`. |
| `conanTooOld` | The folder is a Conan workspace, and the Conan on PATH is older than 2.35. Ask the user to upgrade Conan, then install again. |
| A profile has `authentication`, or `errorOutput` says `Conan interactive mode disabled` | A remote needs a log-in. Never ask for the password. Run `Conan.LogIn <remote>`, and see [When a remote needs a log-in](#when-a-remote-needs-a-log-in). |
| No `conan-*` configurations after a successful install | Check the hints: usually the conanfile is missing `cmake_layout` or `CMakeToolchain`. For a workspace, `conanws.py` may define no `root_conanfile()`; for `workspacePerPackage`, a package's conanfile may lack them. |

## Visual Studio nobody is watching

If you start your own Visual Studio for a copy of the project, such as a git worktree:

- Set `VSCONAN_UNATTENDED=1` in its environment. VsConan then shows no windows, reinstalls as
  soon as the Conan inputs change, and keeps CMake paused until profiles are selected.
- Before opening the copy, copy `.vs/VsConan/settings.json` from the user's checkout, so the copy
  gets the same profiles.
- Open it as it is otherwise: VsConan pauses CMake as the folder opens, so Visual Studio doesn't
  configure the copy without the Conan toolchain first.

For the full contract, see VsConan's README: https://github.com/snargit/vsconan#automation
