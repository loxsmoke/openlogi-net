using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenLogi.App.Services;

namespace OpenLogi.App.ViewModels;

/// <summary>
/// The "Add application" dialog: the installed applications that have no profile
/// yet, filtered by a search box. <paramref name="scan"/> is given the app keys to
/// leave out and returns the list (it runs off the UI thread).
/// </summary>
public sealed partial class AppPickerViewModel(
    IReadOnlyCollection<string> existingKeys,
    Func<IReadOnlyCollection<string>, Task<IReadOnlyList<InstalledApp>>> scan) : ObservableObject
{
    private IReadOnlyList<InstalledApp> _all = [];

    /// <summary>The apps matching <see cref="Search"/>.</summary>
    public ObservableCollection<InstalledApp> Apps { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    private bool _isLoading = true;

    [ObservableProperty]
    private string _search = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAdd))]
    private InstalledApp? _selected;

    public bool CanAdd => Selected is not null;

    /// <summary>Loaded, and nothing to show (no apps, or none match the search).</summary>
    public bool IsEmpty => !IsLoading && Apps.Count == 0;

    public async Task LoadAsync()
    {
        IsLoading = true;
        try { _all = await scan(existingKeys); }
        catch { _all = []; }
        IsLoading = false;
        ApplyFilter();
    }

    partial void OnSearchChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        var term = Search.Trim();
        Apps.Clear();
        foreach (var app in _all)
            if (term.Length == 0 || app.Name.Contains(term, StringComparison.CurrentCultureIgnoreCase))
                Apps.Add(app);
        OnPropertyChanged(nameof(IsEmpty));
    }
}
