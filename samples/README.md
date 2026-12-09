# Samples

A minimal setup for trying VsConan by hand. It's fully local and needs no Conan remote.

| Folder | Role |
| --- | --- |
| `greeting/` | Upstream dependency: a small static library packaged as a Conan recipe (`greeting/0.1`). |
| `hello-app/` | The project to open in Visual Studio: `conanfile.txt` (requires `greeting/0.1`, uses `cmake_layout`) and a `CMakeLists.txt`. |
| `workspace/` | A Conan workspace to open in Visual Studio: the packages `banner` (a library that requires `greeting/0.1`) and `app` (an executable that requires `banner/0.1`), built as one CMake project. Needs Conan 2.35 or later. |
| `workspace-packages/` | The same two packages as a Conan workspace with no root `CMakeLists.txt`, so each package is its own CMake project. Needs Conan 2.35 or later. |

## Try it

1. Put the `greeting` recipe in your local Conan cache. This only exports the recipe; nothing is
   built yet:

   ```sh
   conan export samples/greeting
   ```

2. In the Visual Studio experimental instance (press F5 on `VsConan.sln`), open `samples/hello-app`
   with **File > Open > Folder**.
3. VsConan pauses CMake and opens a window that asks which Conan profiles to install. Pick one or
   more host profiles and click **Install**. This window only appears on the first open; after
   that, use **Tools > Conan > Select Profiles...**.
4. VsConan runs `conan install` for each profile. `--build=missing` builds `greeting` from source
   for each profile. VsConan then writes `CMakeUserPresets.json` and resumes CMake.
5. When the info bar appears, click **Switch to CMake Targets View** to see `hello-app` as a CMake
   target in Solution Explorer. The link works once CMake has finished configuring.
6. Pick a `conan-<profile>-<build type>` configuration from the toolbar, then build and run
   `hello-app.exe`. It prints the build type of the `greeting` it linked against, e.g.
   `Hello, VsConan! (greeting Debug build)`.

## Things to check

- While the install runs, the CMake output shouldn't show any configure activity. Once CMake
  resumes, it should configure exactly once.
- Close and reopen the folder. Nothing has changed, so VsConan should skip the install and
  resume CMake straight away.
- Edit `conanfile.txt` (e.g. add a blank line), close the folder, then reopen it. VsConan should
  reinstall before CMake configures.
- Open `samples/greeting` on its own. It has a conanfile and a `CMakeLists.txt`, so VsConan
  manages it too. Open `samples` itself to check that VsConan does nothing there: the folder has
  neither file at its root.

## Try the workspace

1. Export `greeting` as in step 1 above, if you haven't already.
2. Open `samples/workspace` with **File > Open > Folder**. Its root has a `conanws.py` and a
   `conanws.yml`, which make it a Conan workspace, and a `CMakeLists.txt`.
3. Pick profiles as before. For each one, VsConan runs `conan workspace super-install`, which
   installs `greeting` (the only package from outside the workspace) and writes the presets of
   the root conanfile that `conanws.py` defines.
4. Pick a `conan-<profile>-<build type>` configuration, then build and run `app.exe`. CMake
   builds `banner` and `app` from their folders, and `app` prints its greeting in a banner.

Things to check:

- Edit `banner/conanfile.py` (e.g. add a blank line). The info bar should say that
  `banner\conanfile.py` changed and offer to install.
- Run **Tools > Conan > Show Status**. In the status it prints to the **Conan** output pane,
  `kind` is `workspace` and `workspacePackages` lists the `banner` and `app` folders.
- Open `samples/workspace/banner` on its own. VsConan manages it as an ordinary conanfile
  project.

## Try the workspace without a root CMakeLists.txt

1. Export `greeting` as in step 1 above, if you haven't already.
2. Open `samples/workspace-packages`. Its root has only a `conanws.yml`, so each package builds on
   its own.
3. Pick profiles as before. For each one, VsConan runs `conan workspace install`, which installs
   `greeting` and generates each package's presets, `banner` first. VsConan then writes a
   `CMakeUserPresets.json` in each package and lists `banner` and `app` as the CMake projects
   in `.vs/CMakeWorkspaceSettings.json`.
4. Solution Explorer shows both projects, with one list of `conan-<profile>-<build type>`
   configurations. `app` fails to configure (`Library 'banner' not found in package`): as an
   editable package, it links the library in `banner`'s build folder, which isn't built yet.
5. Run **Tools > Conan > Build Workspace**. The **Conan** pane shows `banner` building, then
   `app`, and then Visual Studio reloads both projects without the configure error. Run
   `app.exe`.

Things to check:

- **Tools > Conan > Show Status** reports `kind` as `workspacePerPackage`.
- Delete `app/CMakeUserPresets.json` and reopen the folder. VsConan installs again before CMake
  configures.
- Change `banner/src/banner.cpp` and run **Build Workspace** again. It rebuilds `banner`, then
  relinks `app`.

## Resetting

To start over, remove the generated files from `hello-app` or `workspace` (`build/`,
`CMakeUserPresets.json`, and `.vs/` for VsConan's state and the CMake pause), or from each
package of `workspace-packages` and its `.vs/`. Deleting `.vs/VsConan/` alone is enough to see the
first-run window again. To remove the package from the cache, run
`conan remove "greeting/*" -c`.
