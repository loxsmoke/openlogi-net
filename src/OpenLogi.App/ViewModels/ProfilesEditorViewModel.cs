using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenLogi.Core.Localization;

namespace OpenLogi.App.ViewModels;

/// <summary>What the profiles dialog lists for one profile. <see cref="AppKey"/> null = Default.</summary>
public sealed record ProfileInfo(string? AppKey, string Name, Bitmap? Icon);

/// <summary>Asks the user to confirm (title, message, confirm-button text); true = go ahead.</summary>
public delegate Task<bool> ConfirmPrompt(string title, string message, string confirmText);

/// <summary>One entry of a row's "Copy from…" menu: another app profile to copy from.</summary>
public sealed class ProfileCopySource(string name, IAsyncRelayCommand copy)
{
    public string Name { get; } = name;
    public IAsyncRelayCommand CopyCommand { get; } = copy;
}

/// <summary>One profile in the profiles dialog. Default has no actions.</summary>
public sealed partial class ProfileRowViewModel : ObservableObject
{
    public string? AppKey { get; }
    public string Name { get; }
    public Bitmap? Icon { get; }
    public bool IsDefault => AppKey is null;
    public bool IsApp => AppKey is not null;
    public bool HasIcon => Icon is not null;
    public bool ShowGenericIcon => IsApp && Icon is null;

    /// <summary>The other app profiles this one can copy from.</summary>
    public IReadOnlyList<ProfileCopySource> CopySources { get; }
    public bool CanCopy => CopySources.Count > 0;

    public IAsyncRelayCommand ResetCommand { get; }
    public IAsyncRelayCommand DeleteCommand { get; }

    public ProfileRowViewModel(ProfileInfo info, IReadOnlyList<ProfileCopySource> copySources,
        IAsyncRelayCommand reset, IAsyncRelayCommand delete)
    {
        AppKey = info.AppKey;
        Name = info.Name;
        Icon = info.Icon;
        CopySources = copySources;
        ResetCommand = reset;
        DeleteCommand = delete;
    }
}

/// <summary>
/// The profiles dialog (the pencil): lists every profile and, for app profiles,
/// offers Copy from…, Reset to default and Delete — each confirmed first. The
/// changes themselves are the owner's (<paramref name="reset"/> and friends write
/// the config and refresh the Buttons tab); this only sequences them.
/// </summary>
public sealed partial class ProfilesEditorViewModel(
    Func<IReadOnlyList<ProfileInfo>> load,
    Action<string> reset,
    Action<string, string> copy,
    Action<string> delete) : ObservableObject
{
    public ObservableCollection<ProfileRowViewModel> Rows { get; } = [];

    /// <summary>Installed by the window (it owns the modal); with none, nothing is confirmed and nothing changes.</summary>
    public ConfirmPrompt? Confirm { get; set; }

    /// <summary>(Re)fill <see cref="Rows"/> from the owner: Default first, then the app profiles.</summary>
    public void Reload()
    {
        var profiles = load();
        Rows.Clear();
        foreach (var info in profiles)
        {
            if (info.AppKey is not { } key)
            {
                Rows.Add(new ProfileRowViewModel(info, [], new AsyncRelayCommand(() => Task.CompletedTask),
                    new AsyncRelayCommand(() => Task.CompletedTask)));
                continue;
            }
            var sources = profiles
                .Where(p => p.AppKey is not null && p.AppKey != key)
                .Select(p => new ProfileCopySource(p.Name, new AsyncRelayCommand(() => CopyAsync(p, info))))
                .ToList();
            Rows.Add(new ProfileRowViewModel(info, sources,
                new AsyncRelayCommand(() => ResetAsync(info)),
                new AsyncRelayCommand(() => DeleteAsync(info))));
        }
    }

    private async Task ResetAsync(ProfileInfo profile)
    {
        if (!await AskAsync(Loc.Current.Format("ProfilesEditor_ResetTitle", profile.Name),
                Loc.Current["ProfilesEditor_ResetBody"], Loc.Current["ProfilesEditor_Reset"]))
            return;
        reset(profile.AppKey!);
        Reload();
    }

    private async Task CopyAsync(ProfileInfo from, ProfileInfo to)
    {
        if (!await AskAsync(Loc.Current.Format("ProfilesEditor_CopyTitle", to.Name, from.Name),
                Loc.Current.Format("ProfilesEditor_CopyBody", to.Name), Loc.Current["ProfilesEditor_Copy"]))
            return;
        copy(from.AppKey!, to.AppKey!);
        Reload();
    }

    private async Task DeleteAsync(ProfileInfo profile)
    {
        if (!await AskAsync(Loc.Current.Format("ProfilesEditor_DeleteTitle", profile.Name),
                Loc.Current.Format("ProfilesEditor_DeleteBody", profile.Name), Loc.Current["ProfilesEditor_Delete"]))
            return;
        delete(profile.AppKey!);
        Reload();
    }

    private Task<bool> AskAsync(string title, string message, string confirmText) =>
        Confirm is { } confirm ? confirm(title, message, confirmText) : Task.FromResult(false);
}
