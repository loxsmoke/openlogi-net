using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenLogi.Core.Localization;

namespace OpenLogi.App.ViewModels;

/// <summary>
/// One tile on the Buttons tab's profile strip: "Default" (the device's own
/// assignments, <see cref="AppKey"/> null) or one application's profile.
/// </summary>
public sealed partial class ProfileTileViewModel : ObservableObject
{
    private readonly string? _appName;
    private readonly Action<ProfileTileViewModel> _select;

    /// <summary>The profile's app key (lower-cased exe file name), or <c>null</c> for Default.</summary>
    public string? AppKey { get; }

    public bool IsDefault => AppKey is null;

    /// <summary>Tooltip and list text: the app's name, or the localized "Default".</summary>
    public string Name => _appName ?? Loc.Current["AppProfiles_Default"];

    /// <summary>The app's own icon; null until loaded, and for an app that has none.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasIcon), nameof(ShowGenericIcon))]
    private Bitmap? _icon;

    /// <summary>
    /// Full path of the app's exe, shown under the name in the tooltip; null for
    /// Default, and for a packaged app until its package has been looked up.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPath))]
    private string? _path;

    public bool HasPath => !string.IsNullOrEmpty(Path);

    [ObservableProperty]
    private bool _isSelected;

    public bool HasIcon => Icon is not null;

    /// <summary>An app profile with no icon of its own shows the generic app shape.</summary>
    public bool ShowGenericIcon => !IsDefault && Icon is null;

    public ProfileTileViewModel(string? appKey, string? appName, Action<ProfileTileViewModel> select)
    {
        AppKey = appKey;
        _appName = appKey is null ? null : string.IsNullOrWhiteSpace(appName) ? appKey : appName;
        _select = select;
        Loc.Current.WeakSubscribe(this, static (self, e) =>
        {
            if (e.PropertyName is nameof(Loc.Culture) or "Item[]")
                self.OnPropertyChanged(nameof(Name));
        });
    }

    [RelayCommand]
    private void Select() => _select(this);
}
