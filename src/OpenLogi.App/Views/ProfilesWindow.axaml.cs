using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.VisualTree;
using OpenLogi.App.ViewModels;

namespace OpenLogi.App.Views;

/// <summary>
/// The profiles dialog behind the strip's pencil: list, copy, reset to Default,
/// delete. Every change is confirmed through a <see cref="ConfirmWindow"/> over
/// this window and takes effect immediately.
/// </summary>
public partial class ProfilesWindow : Window
{
    public ProfilesWindow() => AvaloniaXamlLoader.Load(this);

    public ProfilesWindow(ProfilesEditorViewModel vm) : this()
    {
        vm.Confirm = (title, message, confirmText) =>
            new ConfirmWindow(title, message, confirmText).ShowDialog<bool>(this);
        DataContext = vm;
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    /// <summary>A "Copy from…" entry was picked: close its flyout (the command then asks to confirm).</summary>
    private void OnCopySourceClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control control && control.FindAncestorOfType<Popup>() is { } popup)
            popup.IsOpen = false;
    }
}
