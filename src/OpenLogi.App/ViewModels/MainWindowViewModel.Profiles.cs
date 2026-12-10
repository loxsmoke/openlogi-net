using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenLogi.App.Services;
using OpenLogi.Core.Actions;
using OpenLogi.Core.Config;
using OpenLogi.Core.Gestures;

namespace OpenLogi.App.ViewModels;

/// <summary>Asks the user to pick an application that has no profile yet (given the keys that do); null = cancelled.</summary>
public delegate Task<InstalledApp?> AppPickerPrompt(IReadOnlyCollection<string> existingKeys);

// Application profiles on the Buttons tab: the strip of tiles (Default + one per
// app), which profile the tab edits, and adding / managing profiles. Which profile
// the MOUSE uses is not decided here — the agent follows the foreground app.
public partial class MainWindowViewModel
{
    /// <summary>The profile strip: Default first, then the app profiles by name.</summary>
    public ObservableCollection<ProfileTileViewModel> AppProfileTiles { get; } = [];

    /// <summary>The profile the Buttons tab is editing. Not saved: the tab opens on Default.</summary>
    [ObservableProperty]
    private ProfileTileViewModel? _selectedAppProfile;

    /// <summary>Whether any app profile exists (the pencil has something to manage).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EditAppProfilesCommand))]
    private bool _hasAppProfiles;

    /// <summary>Opens the "Add application" dialog. Installed by the window; null until then.</summary>
    public AppPickerPrompt? AppPicker { get; set; }

    /// <summary>Opens the profiles dialog. Installed by the window; null until then.</summary>
    public Func<ProfilesEditorViewModel, Task>? ProfilesEditor { get; set; }

    /// <summary>The app key of the profile being edited, or <c>null</c> while Default is.</summary>
    private string? EditAppKey => SelectedAppProfile?.AppKey;

    /// <summary>
    /// (Re)fill the strip for <paramref name="configKey"/> and select
    /// <paramref name="selectKey"/>'s tile (Default when null or no longer there),
    /// then show that profile in the editors.
    /// </summary>
    private void RebuildAppProfileTiles(string configKey, string? selectKey)
    {
        AppProfileTiles.Clear();
        AppProfileTiles.Add(new ProfileTileViewModel(null, null, SelectAppProfile));
        foreach (var (key, profile) in OrderedAppProfiles(_config.AppProfiles(configKey)))
        {
            var tile = new ProfileTileViewModel(key, profile.Name, SelectAppProfile) { Path = profile.Path };
            AppProfileTiles.Add(tile);
            _ = LoadTileIconAsync(tile, profile);
            _ = LoadTilePathAsync(tile, profile);
        }
        HasAppProfiles = AppProfileTiles.Count > 1;
        SelectedAppProfile = AppProfileTiles.FirstOrDefault(t => t.AppKey == selectKey && selectKey is not null)
            ?? AppProfileTiles[0];
        // The same tile object is never reused across a rebuild, so the change
        // handler above has already reseeded the editors.
    }

    /// <summary>App profiles in strip order: by display name, ignoring case (then by key, so ties are stable).</summary>
    public static IEnumerable<KeyValuePair<string, AppProfile>> OrderedAppProfiles(
        IReadOnlyDictionary<string, AppProfile> profiles) =>
        profiles
            .OrderBy(kv => kv.Value.Name.Length > 0 ? kv.Value.Name : kv.Key, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal);

    private static async Task LoadTileIconAsync(ProfileTileViewModel tile, AppProfile profile)
    {
        if (tile.AppKey is not { } key) return;
        tile.Icon = await AppIconCache.ForProfileAsync(key, profile);
    }

    /// <summary>A packaged app's profile stores its package, not a path: ask the package where its exe is.</summary>
    private static async Task LoadTilePathAsync(ProfileTileViewModel tile, AppProfile profile)
    {
        if (tile.AppKey is not { } key || tile.HasPath || profile.Package is not { } family) return;
        try { tile.Path = await Task.Run(() => PackagedApps.ExePathAsync(family, key)); }
        catch { /* no path line in the tooltip */ }
    }

    private void ClearAppProfileTiles()
    {
        AppProfileTiles.Clear();
        HasAppProfiles = false;
        SelectedAppProfile = null;
    }

    private void SelectAppProfile(ProfileTileViewModel tile) => SelectedAppProfile = tile;

    partial void OnSelectedAppProfileChanged(ProfileTileViewModel? value)
    {
        foreach (var tile in AppProfileTiles)
            tile.IsSelected = ReferenceEquals(tile, value);
        if (value is null || SelectedDevice?.ConfigKey is not { } ck) return;
        ShowEditedProfile(ck);
    }

    /// <summary>
    /// Show the edited profile's assignments in every editor on the tab. The diagram's
    /// pickers are reseeded in place (the diagram holds on to them); the panel's rows
    /// are rebuilt, which also starts their undo history afresh.
    /// </summary>
    private void ShowEditedProfile(string configKey)
    {
        var app = EditAppKey;
        var clicks = OpenLogi.Agent.BindingMaps.BindingsFor(_config, configKey, app);
        foreach (var (button, vm) in _bindings)
        {
            if (vm.Directions is { } directions)
            {
                foreach (var d in directions)
                    d.SetSelectedSilently(_config.EffectiveAction(configKey, app, button, d.Direction));
                continue;
            }
            if (clicks.TryGetValue(button, out var action))
                vm.SetSelectedSilently(action);
        }
        RebuildGestureDirections(configKey); // also refreshes the "same as Default" markers
        RefreshGestureSummaries(configKey);
    }

    /// <summary>
    /// Set every editor's "same as Default" flag: true where the edited app profile
    /// stores nothing for that assignment. All false while Default is being edited.
    /// Also hands each editor Default's action for its slot (the reset button's
    /// target), and tells each diagram button whether all it does is Default's.
    /// </summary>
    private void RefreshUsesDefault(string configKey)
    {
        var app = EditAppKey;
        var gestureButtons = _config.GestureButtons(configKey);
        bool Follows(ButtonId button, GestureDirection direction) =>
            app is not null && _config.AppOverride(configKey, app, button, direction) is null;
        void Mark(ActionPickerEditor editor, ButtonId button, GestureDirection direction)
        {
            editor.DefaultAction = app is null ? null : _config.DefaultAction(configKey, button, direction);
            editor.UsesDefault = Follows(button, direction);
        }

        foreach (var (button, vm) in _bindings)
        {
            if (vm.Directions is { } directions)
            {
                foreach (var d in directions)
                    Mark(d, button, d.Direction);
                vm.UsesDefault = directions.All(d => d.UsesDefault);
                vm.AllUseDefault = vm.UsesDefault;
            }
            else
            {
                Mark(vm, button, GestureDirection.Click);
                // The swipes count only while the button gestures — otherwise they do nothing.
                var swipes = gestureButtons.Contains(button);
                vm.AllUseDefault = vm.UsesDefault && GestureDirectionExtensions.All.All(d =>
                    d == GestureDirection.Click || !swipes || Follows(button, d));
            }
        }
        if (SelectedGestureOwner?.Button is { } owner)
        {
            if (GestureClick is { } click) Mark(click, owner, GestureDirection.Click);
            foreach (var d in GestureDirections)
                Mark(d, owner, d.Direction);
        }
        GesturesUseDefault = GestureDirections.Count > 0 && GestureDirections.All(d => d.UsesDefault);
        CanResetGesturesToDefault = GestureDirections.Any(d => d.CanResetToDefault);
    }

    /// <summary>
    /// Whether all four swipes of the selected button are Default's in the edited app
    /// profile (the Windows icon beside the Gestures dropdown). False while Default is edited.
    /// </summary>
    [ObservableProperty]
    private bool _gesturesUseDefault;

    /// <summary>Whether the edited app profile stores any swipe of the selected button (shows the reset arrow).</summary>
    [ObservableProperty]
    private bool _canResetGesturesToDefault;

    /// <summary>
    /// The reset arrow beside the Gestures dropdown: put every swipe of the selected
    /// button back to Default's (its click is left alone — that row has its own
    /// arrow). The whole reset is one undo step.
    /// </summary>
    [RelayCommand]
    private void ResetGesturesToDefault()
    {
        if (!CanResetGesturesToDefault) return;
        _suppressGesturePanel = true;
        foreach (var vm in GestureDirections.ToList())
            vm.ResetToDefaultCommand.Execute(null); // a no-op for a swipe that is already Default's
        SelectedGestureCategory = MatchGestureCategory();
        _suppressGesturePanel = false;
        PushGestureUndo();
    }

    /// <summary>
    /// Persist one edit made while an app profile is selected: a button's plain click
    /// (<see cref="GestureDirection.Click"/>) or one of its swipes. Picking Default's
    /// own action removes the stored entry. A swipe can change which buttons the
    /// mouse must divert, so the captures are re-armed when that set changed.
    /// </summary>
    private void PersistAppOverride(string configKey, string appKey, ButtonId button, GestureDirection direction, MouseAction action)
    {
        var diverted = _config.GestureButtons(configKey);
        var thumbwheel = _config.ThumbwheelRotationRemapped(configKey);
        _config.SetAppOverride(configKey, appKey, button, direction, action);
        SaveConfig();
        if (!diverted.SequenceEqual(_config.GestureButtons(configKey))
            || thumbwheel != _config.ThumbwheelRotationRemapped(configKey))
            _ = RestartGestureCaptureForSelectedAsync();
        RefreshGestureSummaries(configKey);

        // Keep the diagram picker and the panel's Click row in agreement, whichever was edited.
        if (direction == GestureDirection.Click)
        {
            if (_bindings.TryGetValue(button, out var diagramBinding) && !diagramBinding.IsGesture)
                diagramBinding.SetSelectedSilently(action);
            if (SelectedGestureOwner?.Button == button)
                GestureClick?.SetSelectedSilently(action);
        }
        RefreshUsesDefault(configKey);

        if (_suppressGesturePanel || SelectedGestureOwner?.Button != button) return;
        PushGestureUndo(); // one edit = one undo step
        if (direction != GestureDirection.Click)
        {
            _suppressGesturePanel = true;
            SelectedGestureCategory = MatchGestureCategory();
            _suppressGesturePanel = false;
        }
    }

    /// <summary>The "+" on the strip: pick an application and give it a profile (empty, i.e. identical to Default).</summary>
    [RelayCommand]
    private async Task AddAppProfileAsync()
    {
        if (SelectedDevice is not { ConfigKey: { } ck } device || AppPicker is not { } picker) return;
        var picked = await picker([.. _config.AppProfiles(ck).Keys]);
        if (picked is null || !ReferenceEquals(SelectedDevice, device)) return;

        // Browsing to an exe that already has a profile just selects that profile.
        if (!_config.AppProfiles(ck).ContainsKey(picked.AppKey))
        {
            _config.AddAppProfile(ck, picked.AppKey, picked.Name, picked.Package is null ? picked.Path : null, picked.Package);
            SaveConfig();
            AppIconCache.Remember(picked.AppKey, picked.Icon);
        }
        RebuildAppProfileTiles(ck, picked.AppKey);
    }

    /// <summary>The pencil on the strip: list the profiles; delete one, reset it to Default, or copy another into it.</summary>
    [RelayCommand(CanExecute = nameof(HasAppProfiles))]
    private async Task EditAppProfilesAsync()
    {
        if (SelectedDevice?.ConfigKey is not { } ck || ProfilesEditor is not { } open) return;
        var editor = new ProfilesEditorViewModel(
            load: () => [.. AppProfileTiles.Select(t => new ProfileInfo(t.AppKey, t.Name, t.Icon))],
            reset: key => ChangeAppProfiles(ck, () => _config.ResetAppProfile(ck, key)),
            copy: (from, to) => ChangeAppProfiles(ck, () => _config.CopyAppProfile(ck, from, to)),
            delete: key => ChangeAppProfiles(ck, () => _config.DeleteAppProfile(ck, key)));
        editor.Reload();
        await open(editor);
    }

    /// <summary>
    /// Apply a whole-profile change (reset / copy / delete), save, re-arm the captures
    /// if the diverted buttons changed, and refresh the strip — keeping the selected
    /// profile, or falling back to Default when it was the one deleted.
    /// </summary>
    private void ChangeAppProfiles(string configKey, System.Action change)
    {
        var diverted = _config.GestureButtons(configKey);
        var thumbwheel = _config.ThumbwheelRotationRemapped(configKey);
        change();
        SaveConfig();
        if (SelectedDevice?.ConfigKey != configKey) return;
        if (!diverted.SequenceEqual(_config.GestureButtons(configKey))
            || thumbwheel != _config.ThumbwheelRotationRemapped(configKey))
            _ = RestartGestureCaptureForSelectedAsync();
        RebuildAppProfileTiles(configKey, EditAppKey);
    }
}
