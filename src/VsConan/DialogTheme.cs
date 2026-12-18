using System;
using System.Windows;
using System.Windows.Controls;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Imaging.Interop;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace VsConan;

/// <summary>
/// Makes a dialog follow the Visual Studio colour theme (for example, dark mode). The dialog gets
/// references to the Visual Studio resources, so it also changes if the theme changes while it is open.
/// </summary>
internal static class DialogTheme
{
    public static void Apply(DialogWindow dialog)
    {
        dialog.SetResourceReference(Control.BackgroundProperty, ThemedDialogColors.WindowPanelBrushKey);
        dialog.SetResourceReference(Control.ForegroundProperty, ThemedDialogColors.WindowPanelTextBrushKey);

        UseThemedStyle(dialog, typeof(Button), VsResourceKeys.ThemedDialogButtonStyleKey);
        UseThemedStyle(dialog, typeof(CheckBox), VsResourceKeys.ThemedDialogCheckBoxStyleKey);
        UseThemedStyle(dialog, typeof(ComboBox), VsResourceKeys.ThemedDialogComboBoxStyleKey);
        UseThemedStyle(dialog, typeof(TextBox), VsResourceKeys.ThemedDialogTextBoxStyleKey);

        // Visual Studio has no style for a PasswordBox, so it gets the colours of a text box.
        var password = new Style(typeof(PasswordBox));
        password.Setters.Add(new Setter(Control.BackgroundProperty, new DynamicResourceExtension(CommonControlsColors.TextBoxBackgroundBrushKey)));
        password.Setters.Add(new Setter(Control.ForegroundProperty, new DynamicResourceExtension(CommonControlsColors.TextBoxTextBrushKey)));
        password.Setters.Add(new Setter(Control.BorderBrushProperty, new DynamicResourceExtension(CommonControlsColors.TextBoxBorderBrushKey)));
        password.Setters.Add(new Setter(PasswordBox.CaretBrushProperty, new DynamicResourceExtension(CommonControlsColors.TextBoxTextBrushKey)));
        password.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(2)));
        dialog.Resources[typeof(PasswordBox)] = password;
    }

    /// <summary>A line of text with an icon, by default the warning icon.</summary>
    public static UIElement Warning(string text, ImageMoniker? moniker = null)
    {
        var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        var image = new CrispImage { Moniker = moniker ?? KnownMonikers.StatusWarning, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 6, 0) };
        DockPanel.SetDock(image, Dock.Left);
        row.Children.Add(image);
        row.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        return row;
    }

    /// <summary>Makes the Visual Studio style the implicit style for <paramref name="controlType"/> in the dialog.</summary>
    private static void UseThemedStyle(DialogWindow dialog, Type controlType, object styleKey)
    {
        if (dialog.TryFindResource(styleKey) is Style style)
        {
            dialog.Resources[controlType] = style;
        }
    }
}
