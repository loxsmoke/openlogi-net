using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using OpenLogi.App.Services;
using OpenLogi.App.ViewModels;
using OpenLogi.Core.Localization;

namespace OpenLogi.App.Views;

/// <summary>
/// "Add application": pick the app a new profile is for. Shown via
/// <c>ShowDialog&lt;InstalledApp?&gt;</c>; returns the chosen app — from the list, or
/// an exe the user browsed to — and <c>null</c> on Cancel.
/// </summary>
public partial class AppPickerWindow : Window
{
    private readonly AppPickerViewModel? _vm;

    public AppPickerWindow() => AvaloniaXamlLoader.Load(this);

    public AppPickerWindow(AppPickerViewModel vm) : this()
    {
        _vm = vm;
        DataContext = vm;
        Opened += async (_, _) =>
        {
            this.FindControl<TextBox>("SearchBox")?.Focus();
            await vm.LoadAsync();
        };
    }

    private void OnAdd(object? sender, RoutedEventArgs e)
    {
        if (_vm?.Selected is { } app) Close(app);
    }

    private void OnListDoubleTapped(object? sender, TappedEventArgs e) => OnAdd(sender, e);

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(null);

    private async void OnBrowse(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.Current["AppPicker_Title"],
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(Loc.Current["AppPicker_Programs"]) { Patterns = ["*.exe"] }],
        });
        if (files.Count == 0 || files[0].TryGetLocalPath() is not { } path) return;
        Close(InstalledApps.FromExe(path));
    }
}
