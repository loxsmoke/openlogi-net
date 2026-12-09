using OpenLogi.App.Services;
using OpenLogi.App.ViewModels;
using OpenLogi.Core.Config;
using OpenLogi.Core.Gestures;

namespace OpenLogi.Tests.App;

/// <summary>
/// The parts of the application-profile UI that run without a window: the picker's
/// list, the profiles dialog's sequencing, the strip's order, and the packaged-app
/// manifest reader.
/// </summary>
public class AppProfileUiTests
{
    private static InstalledApp App(string key, string name, string? package = null) =>
        new(key, name, package is null ? $@"C:\apps\{key}" : null, package, Icon: null);

    // ── Picker list ──────────────────────────────────────────────────────────

    [Fact]
    public void MergePrefersPackagedThenShortcutThenRunning()
    {
        var merged = InstalledApps.Merge(
            packaged: [App("calc.exe", "Calculator", "pkg.calc")],
            shortcuts: [App("calc.exe", "calc shortcut"), App("chrome.exe", "Google Chrome")],
            running: [App("chrome.exe", "chrome"), App("tool.exe", "Tool")],
            excludeKeys: []);

        Assert.Equal(["Calculator", "Google Chrome", "Tool"], merged.Select(a => a.Name));
        Assert.Equal("pkg.calc", merged[0].Package);
    }

    [Fact]
    public void MergeLeavesOutAppsWithAProfileAndTheFrameHost()
    {
        var merged = InstalledApps.Merge(
            packaged: [],
            shortcuts: [App("chrome.exe", "Google Chrome"), App("code.exe", "Code")],
            running: [App("applicationframehost.exe", "Application Frame Host")],
            excludeKeys: ["chrome.exe"]);

        Assert.Equal(["code.exe"], merged.Select(a => a.AppKey));
    }

    [Fact]
    public async Task PickerFiltersBySearchAndPassesExistingKeysToTheScan()
    {
        IReadOnlyCollection<string>? asked = null;
        var vm = new AppPickerViewModel(["chrome.exe"], keys =>
        {
            asked = keys;
            return Task.FromResult<IReadOnlyList<InstalledApp>>([App("code.exe", "Visual Studio Code"), App("blender.exe", "Blender")]);
        });
        Assert.True(vm.IsLoading);

        await vm.LoadAsync();
        Assert.Equal(["chrome.exe"], asked);
        Assert.False(vm.IsLoading);
        Assert.Equal(2, vm.Apps.Count);
        Assert.False(vm.CanAdd);

        vm.Search = "blen";
        Assert.Equal(["blender.exe"], vm.Apps.Select(a => a.AppKey));

        vm.Search = "nothing matches";
        Assert.True(vm.IsEmpty);
    }

    // ── Profiles dialog ──────────────────────────────────────────────────────

    private static (ProfilesEditorViewModel Vm, List<string> Log) Editor(bool confirm)
    {
        var log = new List<string>();
        var profiles = new List<ProfileInfo>
        {
            new(null, "Default", null),
            new("blender.exe", "Blender", null),
            new("chrome.exe", "Chrome", null),
        };
        var vm = new ProfilesEditorViewModel(
            load: () => [.. profiles],
            reset: key => log.Add($"reset {key}"),
            copy: (from, to) => log.Add($"copy {from}>{to}"),
            delete: key =>
            {
                log.Add($"delete {key}");
                profiles.RemoveAll(p => p.AppKey == key);
            })
        {
            Confirm = (_, _, _) => Task.FromResult(confirm),
        };
        vm.Reload();
        return (vm, log);
    }

    [Fact]
    public void DefaultRowHasNoActionsAndAppRowsCopyFromEachOther()
    {
        var (vm, _) = Editor(confirm: true);
        Assert.True(vm.Rows[0].IsDefault);
        Assert.False(vm.Rows[0].IsApp);
        Assert.False(vm.Rows[0].CanCopy);
        // Each app row offers the OTHER app profiles — never itself, never Default.
        Assert.Equal(["Chrome"], vm.Rows[1].CopySources.Select(s => s.Name));
        Assert.Equal(["Blender"], vm.Rows[2].CopySources.Select(s => s.Name));
    }

    [Fact]
    public async Task ConfirmedActionsReachTheOwner()
    {
        var (vm, log) = Editor(confirm: true);
        await vm.Rows[1].ResetCommand.ExecuteAsync(null);
        await vm.Rows[1].CopySources[0].CopyCommand.ExecuteAsync(null);
        await vm.Rows[2].DeleteCommand.ExecuteAsync(null);

        Assert.Equal(["reset blender.exe", "copy chrome.exe>blender.exe", "delete chrome.exe"], log);
        Assert.Equal(["Default", "Blender"], vm.Rows.Select(r => r.Name)); // the list was refreshed
    }

    [Fact]
    public async Task DeclinedActionsChangeNothing()
    {
        var (vm, log) = Editor(confirm: false);
        await vm.Rows[1].ResetCommand.ExecuteAsync(null);
        await vm.Rows[1].CopySources[0].CopyCommand.ExecuteAsync(null);
        await vm.Rows[2].DeleteCommand.ExecuteAsync(null);
        Assert.Empty(log);
        Assert.Equal(3, vm.Rows.Count);
    }

    // ── Strip ────────────────────────────────────────────────────────────────

    [Fact]
    public void StripOrdersAppProfilesByNameIgnoringCase()
    {
        var cfg = new Config();
        cfg.AddAppProfile("dev", "z.exe", "alpha", null);
        cfg.AddAppProfile("dev", "a.exe", "Zed", null);
        cfg.AddAppProfile("dev", "m.exe", "Beta", null);

        Assert.Equal(["z.exe", "m.exe", "a.exe"],
            MainWindowViewModel.OrderedAppProfiles(cfg.AppProfiles("dev")).Select(kv => kv.Key));
    }

    [Fact]
    public void TileNamesAndIconFallback()
    {
        var def = new ProfileTileViewModel(null, null, _ => { });
        Assert.True(def.IsDefault);
        Assert.Equal("Default", def.Name);
        Assert.False(def.ShowGenericIcon); // Default wears the Windows logo, not the generic shape

        var app = new ProfileTileViewModel("chrome.exe", "Google Chrome", _ => { });
        Assert.Equal("Google Chrome", app.Name);
        Assert.True(app.ShowGenericIcon); // until its icon loads, or when it has none

        // A profile whose name was lost still has something to show.
        Assert.Equal("tool.exe", new ProfileTileViewModel("tool.exe", "", _ => { }).Name);
    }

    [Fact]
    public void ClickEditInDefaultStaysASingleBindingForAButtonOnlyAnAppDiverts()
    {
        var cfg = new Config();
        cfg.AddAppProfile("dev", "chrome.exe", "Chrome", null);
        cfg.SetAppOverride("dev", "chrome.exe", ButtonId.Back, GestureDirection.Left, Action.PrevTab);
        Assert.Contains(ButtonId.Back, cfg.GestureButtons("dev"));

        // Otherwise Default's Back would become a gesture map and stay diverted after
        // the profile is deleted.
        Assert.False(MainWindowViewModel.ClickEditRoutesToGesture(cfg, "dev", ButtonId.Back));
    }

    // ── Packaged-app manifest ────────────────────────────────────────────────

    private const string Manifest = """
        <?xml version="1.0" encoding="utf-8"?>
        <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                 xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10">
          <Applications>
            <Application Id="App" Executable="CalculatorApp.exe" EntryPoint="CalculatorApp.App">
              <uap:VisualElements DisplayName="Calculator" />
            </Application>
            <Application Id="Second" Executable="bin\Tool.EXE" />
            <Application Id="Web" StartPage="https://example.com" />
          </Applications>
        </Package>
        """;

    [Fact]
    public void ManifestGivesTheExecutableOfTheNamedApplication()
    {
        Assert.Equal("CalculatorApp.exe", PackagedApps.ExecutableFor(Manifest, "App"));
        Assert.Equal("Tool.EXE", PackagedApps.ExecutableFor(Manifest, "Second")); // a path inside the package
        Assert.Null(PackagedApps.ExecutableFor(Manifest, "Web"));     // web-hosted: no executable
        Assert.Null(PackagedApps.ExecutableFor(Manifest, "Missing"));
        Assert.Null(PackagedApps.ExecutableFor("not xml", "App"));
    }
}
