using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TaskStatusCenter;
using Microsoft.VisualStudio.Threading;
using VsConan.Core;
using Task = System.Threading.Tasks.Task;

namespace VsConan.Explorer;

/// <summary>
/// The disk use of the cache in the details of Local Cache, and the commands that free disk space:
/// Clean Cache (<c>conan cache clean</c>) and Remove Unused Packages (<c>conan remove --lru</c>).
/// Each command opens a dialog, and only the user can start the removal from it. Conan.ShowStatus
/// gives automation the sizes only.
/// </summary>
internal sealed partial class ConanExplorer
{
    private static readonly (ConanCacheCategory Category, string Label)[] DiskUseRows =
    {
        (ConanCacheCategory.Packages, "Packages"),
        (ConanCacheCategory.Recipes, "Recipes"),
        (ConanCacheCategory.Source, "Sources"),
        (ConanCacheCategory.Build, "Build folders"),
        (ConanCacheCategory.Download, "Downloads"),
        (ConanCacheCategory.Temporary, "Temporary files"),
        (ConanCacheCategory.Other, "Other"),
    };

    /// <summary>The storage folder of the cache, from the last refresh. Null if it is not known.</summary>
    private string? _storage;

    /// <summary>True if the user can open Clean Cache or Remove Unused Packages.</summary>
    public bool CanMaintainCache => !_removing && _home is not null;

    /// <summary>The disk use of the cache, for the details of Local Cache. It is empty if the storage folder is not known.</summary>
    /// <param name="measure">True to start a measurement if the last one is old or not current.</param>
    private DetailSection DiskUseSection(bool measure)
    {
        var rows = new List<DetailRow>();
        if (_storage is not { } storage) return new DetailSection("Disk use", rows);

        var measuring = measure
            ? _cacheMeter.MeasureIfOld(storage, CacheStatus.MaximumAge, DateTimeOffset.Now)
            : _cacheMeter.IsMeasuring(storage);
        var sizes = _cacheMeter.Latest(storage);
        if (sizes is null)
        {
            rows.Add(new DetailRow("Total", measuring ? "Measuring..." : "(not known)"));
            return new DetailSection("Disk use", rows);
        }

        rows.Add(new DetailRow("Total", ConanCacheSizes.Format(sizes.Total)));
        rows.AddRange(DiskUseRows.Select(row => new DetailRow(row.Label, ConanCacheSizes.Format(sizes[row.Category]))));
        var measuredAt = sizes.MeasuredAt.LocalDateTime.ToString("g", CultureInfo.CurrentCulture);
        rows.Add(new DetailRow("Measured", measuring
            ? measuredAt + ", measuring again..."
            : _cacheMeter.IsCurrent(storage) ? measuredAt : measuredAt + " (the cache changed after this time)"));
        return new DetailSection("Disk use", rows);
    }

    /// <summary>A measurement started or finished. If Local Cache shows its details, they show the new state.</summary>
    private void OnCacheMeterChanged(string storageFolder)
    {
        _package.JoinableTaskFactory.RunAsync(async () =>
        {
            await _package.JoinableTaskFactory.SwitchToMainThreadAsync(alwaysYield: true);
            if (_storage is null || !SameFolder(storageFolder, _storage)) return;
            if (_primary == _cacheGroup && _selection.Count <= 1)
            {
                Details = GroupDetails(_cacheGroup, measure: false);
            }
        }).FileAndForget("VsConan/ExplorerDiskUse");
    }

    private static bool SameFolder(string first, string second) =>
        string.Equals(first.TrimEnd('\\', '/'), second.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Opens Clean Cache. If the user selects parts of the cache and clicks Clean, Conan removes those
    /// parts from all the recipes and packages. Progress shows in the Task Status Center, and Conan's
    /// log goes to the Conan output pane.
    /// </summary>
    public async Task CleanCacheAsync()
    {
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (!CanMaintainCache || await IsControllerBusyAsync()) return;

        var storage = _storage;
        if (storage is not null) _cacheMeter.MeasureIfOld(storage, CacheStatus.MaximumAge, DateTimeOffset.Now);
        var dialog = new CleanCacheDialog(_package.JoinableTaskFactory, _cacheMeter, storage);
        if (dialog.ShowModal() != true) return;
        var parts = dialog.SelectedParts;
        if (parts == ConanCacheCleanParts.None || !CanMaintainCache || await IsControllerBusyAsync()) return;

        var handler = await RegisterMaintenanceAsync("Cleaning the Conan cache");
        _removing = true;
        UpdateCommandUI();
        var work = CleanAsync(parts, storage);
        handler?.RegisterTask(work);
        await work;
    }

    private async Task CleanAsync(ConanCacheCleanParts parts, string? storage)
    {
        var cli = Cli;
        try
        {
            await TaskScheduler.Default;
            _output.WriteLine($"Conan Explorer: cleaning the Conan cache ({PartsText(parts)}).");
            await cli.CleanCacheAsync(parts, _output.WriteLine, _package.DisposalToken).ConfigureAwait(false);
            _output.WriteLine("Conan Explorer: the clean finished.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _output.WriteLine("Conan Explorer: " + Describe(ex));
            await _output.ActivateAsync();
            await ShowMessageAsync("Conan could not clean the cache. See the Conan output pane.", OLEMSGICON.OLEMSGICON_WARNING);
        }
        finally
        {
            await AfterMaintenanceAsync(storage);
        }
    }

    private static string PartsText(ConanCacheCleanParts parts)
    {
        var names = new List<string>();
        if (parts.HasFlag(ConanCacheCleanParts.Source)) names.Add("sources");
        if (parts.HasFlag(ConanCacheCleanParts.Temporary)) names.Add("temporary files");
        if (parts.HasFlag(ConanCacheCleanParts.Build)) names.Add("build folders");
        if (parts.HasFlag(ConanCacheCleanParts.Download)) names.Add("downloads and metadata");
        return string.Join(", ", names);
    }

    /// <summary>
    /// Opens Remove Unused Packages. The dialog finds the recipe revisions and binaries that no install
    /// used in a time limit, and keeps the ones that the open folder uses. If the user clicks Remove,
    /// Conan removes the selected items.
    /// </summary>
    public async Task RemoveUnusedAsync()
    {
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (!CanMaintainCache || await IsControllerBusyAsync()) return;

        var cli = Cli;
        var storage = _storage;
        var projectFolder = _folderInfo?.Project.RootDirectory;
        var hasGraphs = _folderInfo?.Graphs.Profiles.Count > 0;

        async Task<IReadOnlyList<ConanUnusedItem>> FindAsync(ConanLruAge age, CancellationToken cancellationToken)
        {
            await TaskScheduler.Default;
            // Read the graphs again, because an install can have changed them after the last refresh.
            var graphs = projectFolder is null
                ? new List<InstallGraph>()
                : InstallGraphStore.Load(projectFolder).Profiles.Values.Select(installed => installed.Graph).ToList();
            return await cli.FindUnusedAsync(age, graphs, cancellationToken).ConfigureAwait(false);
        }

        async Task<long?> SizeOfAsync(ConanUnusedItem unused, CancellationToken cancellationToken)
        {
            await TaskScheduler.Default;
            var sizes = storage is null ? null : _cacheMeter.Latest(storage);
            long total = 0;
            // The removal of a recipe revision also removes all its binaries.
            foreach (var item in unused.Packages.Prepend(unused.Item))
            {
                string path;
                try
                {
                    path = await cli.CachePathAsync(item, null, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return null;
                }

                var folder = ConanCacheSizes.ItemFolderOf(path);
                total += sizes is not null && sizes.ItemFolders.TryGetValue(folder, out var bytes)
                    ? bytes
                    : ConanCacheSizes.SizeOf(new DirectoryInfo(folder), cancellationToken);
            }

            return total;
        }

        var dialog = new RemoveUnusedDialog(_package.JoinableTaskFactory, FindAsync, SizeOfAsync, hasGraphs);
        if (dialog.ShowModal() != true) return;
        var items = dialog.SelectedItems;
        if (items.Count == 0 || !CanMaintainCache || await IsControllerBusyAsync()) return;

        var handler = await RegisterMaintenanceAsync(items.Count == 1
            ? "Removing an unused Conan package"
            : $"Removing {items.Count} unused Conan packages");
        _removing = true;
        UpdateCommandUI();
        var work = RemoveUnusedItemsAsync(cli, items, storage);
        handler?.RegisterTask(work);
        await work;
    }

    private async Task RemoveUnusedItemsAsync(ConanCli cli, IReadOnlyList<ConanUnusedItem> items, string? storage)
    {
        var list = Path.Combine(Path.GetTempPath(), "vsconan-remove-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await TaskScheduler.Default;
            File.WriteAllText(list, ConanUnusedPackages.ToPackageList(items));
            _output.WriteLine($"Conan Explorer: removing {items.Count} unused items from the Conan cache:");
            foreach (var item in items) _output.WriteLine("    " + item.Item);
            await cli.RemoveListAsync(list, _output.WriteLine, _package.DisposalToken).ConfigureAwait(false);
            _output.WriteLine("Conan Explorer: the removal finished.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _output.WriteLine("Conan Explorer: " + Describe(ex));
            await _output.ActivateAsync();
            await ShowMessageAsync("Conan could not remove all the items. See the Conan output pane.", OLEMSGICON.OLEMSGICON_WARNING);
        }
        finally
        {
            try
            {
                File.Delete(list);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            await AfterMaintenanceAsync(storage);
        }
    }

    /// <summary>True, after a message to the user, if VsConan installs or builds the open folder.</summary>
    private async Task<bool> IsControllerBusyAsync()
    {
        if (!_controller.IsBusy) return false;
        await ShowMessageAsync("VsConan is installing or building the open folder. Try again when it finishes.", OLEMSGICON.OLEMSGICON_INFO);
        return true;
    }

    /// <summary>A task in the Task Status Center that the user cannot cancel: a stopped clean or removal can leave the cache in an unknown state.</summary>
    private async Task<ITaskHandler?> RegisterMaintenanceAsync(string title)
    {
        var statusCenter = (IVsTaskStatusCenterService?)await _package.GetServiceAsync(typeof(SVsTaskStatusCenterService));
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        var options = default(TaskHandlerOptions);
        options.Title = title;
        options.ActionsAfterCompletion = CompletionActions.None;
        var progress = default(TaskProgressData);
        progress.CanBeCanceled = false;
        return statusCenter?.PreRegister(options, progress);
    }

    /// <summary>Ends a clean or a removal: measures the cache again and reads the tree again.</summary>
    private async Task AfterMaintenanceAsync(string? storage)
    {
        await _package.JoinableTaskFactory.SwitchToMainThreadAsync();
        _removing = false;
        UpdateCommandUI();
        if (storage is not null)
        {
            _cacheMeter.Invalidate(storage);
            _cacheMeter.MeasureAsync(storage, restart: true).FileAndForget("VsConan/ExplorerMeasure");
        }

        await RefreshAsync(cacheChanged: false);
    }
}
