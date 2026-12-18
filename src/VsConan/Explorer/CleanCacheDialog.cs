using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using VsConan.Core;

namespace VsConan.Explorer;

/// <summary>
/// Asks which parts of the Conan cache <c>conan cache clean</c> removes, with the size of each part
/// from the last measurement. The sources and the temporary files are selected by default. The build
/// folders are not, because they can hold the .pdb files of packages built from source.
/// </summary>
internal sealed class CleanCacheDialog : DialogWindow
{
    private readonly JoinableTaskFactory _jtf;
    private readonly ConanCacheMeter _meter;
    private readonly string? _storageFolder;
    private readonly List<(CheckBox Box, ConanCacheCleanParts Part, string Label)> _parts = new();
    private readonly TextBlock _total;
    private readonly Button _clean;

    /// <param name="storageFolder">The storage folder of the cache, for the sizes. Null if Conan did not give it.</param>
    public CleanCacheDialog(JoinableTaskFactory jtf, ConanCacheMeter meter, string? storageFolder)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _jtf = jtf;
        _meter = meter;
        _storageFolder = storageFolder;
        Title = "Clean Conan Cache";
        Width = 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        HasMinimizeButton = false;
        HasMaximizeButton = false;
        DialogTheme.Apply(this);

        var panel = new StackPanel { Margin = new Thickness(12) };
        panel.Children.Add(new TextBlock
        {
            Text = "Conan removes the selected folders from all the recipes and packages in the cache. "
                + "The packages stay in the cache, and builds can use them."
                + (storageFolder is null ? string.Empty : "\n\nCache: " + storageFolder),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        });

        AddPart(panel, ConanCacheCleanParts.Source, "_Sources", "Source", true,
            "Conan gets the sources again if it must build a package from source.", null);
        AddPart(panel, ConanCacheCleanParts.Temporary, "_Temporary files and builds that did not finish", "Temporary", true,
            null, null);
        AddPart(panel, ConanCacheCleanParts.Build, "_Build folders", "Build", false,
            "The build folders of packages built from source can contain the .pdb files of those packages. "
                + "Without the .pdb files, the debugger cannot show the source code of those packages, and the linker can show warning LNK4099.",
            KnownMonikers.StatusWarning);
        AddPart(panel, ConanCacheCleanParts.Download, "_Downloads and metadata", "Download", false,
            "Conan downloads the archives again if it must. The metadata files of the recipes and packages (for example, logs that a recipe saved) are removed permanently.",
            KnownMonikers.StatusWarning);

        _total = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) };
        AutomationProperties.SetAutomationId(_total, "Total");
        AutomationProperties.SetLiveSetting(_total, AutomationLiveSetting.Polite);
        panel.Children.Add(_total);

        panel.Children.Add(DialogTheme.Warning(
            "Make sure that no other Conan command runs during the clean, for example in a terminal or in another instance of Visual Studio. You cannot undo the clean."));

        _clean = new Button { Content = "_Clean", MinWidth = 75, Margin = new Thickness(0, 0, 8, 0) };
        _clean.Click += (_, _) => DialogResult = true;
        var cancel = new Button { Content = "Cancel", IsCancel = true, IsDefault = true, MinWidth = 75 };
        AutomationProperties.SetAutomationId(_clean, "Clean");
        AutomationProperties.SetAutomationId(cancel, "Cancel");
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        buttons.Children.Add(_clean);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        Content = panel;

        _meter.Changed += OnMeterChanged;
        Closed += (_, _) => _meter.Changed -= OnMeterChanged;
        Update();
        Loaded += (_, _) => _parts[0].Box.Focus();
    }

    /// <summary>The selected parts, after the user clicks Clean.</summary>
    public ConanCacheCleanParts SelectedParts =>
        _parts.Where(part => part.Box.IsChecked == true).Aggregate(ConanCacheCleanParts.None, (parts, part) => parts | part.Part);

    private void AddPart(Panel panel, ConanCacheCleanParts part, string label, string automationId, bool selected, string? note, Microsoft.VisualStudio.Imaging.Interop.ImageMoniker? moniker)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var box = new CheckBox { IsChecked = selected, Margin = new Thickness(0, 8, 0, 0) };
        AutomationProperties.SetAutomationId(box, automationId);
        box.Checked += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Update();
        };
        box.Unchecked += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Update();
        };
        panel.Children.Add(box);
        _parts.Add((box, part, label));
        if (note is null) return;

        var text = moniker is { } icon
            ? DialogTheme.Warning(note, icon)
            : new TextBlock { Text = note, TextWrapping = TextWrapping.Wrap, Opacity = 0.8 };
        if (text is FrameworkElement element) element.Margin = new Thickness(20, 2, 0, 0);
        panel.Children.Add(text);
    }

    private void OnMeterChanged(string storageFolder)
    {
        if (_storageFolder is null || !string.Equals(storageFolder.TrimEnd('\\', '/'), _storageFolder.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) return;
        _jtf.RunAsync(async () =>
        {
            await _jtf.SwitchToMainThreadAsync(alwaysYield: true);
            if (IsLoaded) Update();
        }).FileAndForget("VsConan/CleanCacheSizes");
    }

    private void Update()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var sizes = _storageFolder is null ? null : _meter.Latest(_storageFolder);
        var measuring = _storageFolder is not null && _meter.IsMeasuring(_storageFolder);
        foreach (var (box, part, label) in _parts)
        {
            box.Content = sizes is null ? label : $"{label} ({ConanCacheSizes.Format(sizes.CleanableBytes(part))})";
        }

        var selected = SelectedParts;
        _clean.IsEnabled = selected != ConanCacheCleanParts.None;
        _total.Text = selected == ConanCacheCleanParts.None
            ? "Select a part of the cache to clean."
            : sizes is null
                ? (measuring ? "VsConan is measuring the cache. The sizes show when the measurement finishes." : "The sizes are not known.")
                : $"The clean removes approximately {ConanCacheSizes.Format(sizes.CleanableBytes(selected))}."
                    + (measuring ? " VsConan is measuring the cache again." : string.Empty);
    }
}
