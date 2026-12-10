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
        var rescans = new List<bool>();
        var vm = new AppPickerViewModel(["chrome.exe"], (keys, rescan) =>
        {
            asked = keys;
            rescans.Add(rescan);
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

        // Only the displayed name is searched: not the path (C:\apps\…) or the exe name.
        vm.Search = "apps";
        Assert.True(vm.IsEmpty);
        vm.Search = "code.exe";
        Assert.True(vm.IsEmpty);

        vm.Search = "nothing matches";
        Assert.True(vm.IsEmpty);

        // Opening reuses the list already in memory; only Rescan asks for a fresh one.
        vm.Search = "";
        await vm.RescanCommand.ExecuteAsync(null);
        Assert.Equal([false, true], rescans);
        Assert.Equal(2, vm.Apps.Count);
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

    [Fact]
    public void ResetButtonPutsAnAppAssignmentBackToDefaultsAndDropsItsEntry()
    {
        var cfg = new Config();
        cfg.AddAppProfile("dev", "chrome.exe", "Chrome", null);
        cfg.SetAppOverride("dev", "chrome.exe", ButtonId.Back, GestureDirection.Click, Action.PrevTab);
        var fallback = cfg.DefaultAction("dev", ButtonId.Back, GestureDirection.Click);

        // The owner's wiring in miniature: an edit is stored, then the markers are refreshed.
        ButtonBindingViewModel? editor = null;
        void Refresh()
        {
            editor!.DefaultAction = fallback;
            editor.UsesDefault = cfg.AppOverride("dev", "chrome.exe", ButtonId.Back, GestureDirection.Click) is null;
        }
        editor = new ButtonBindingViewModel(ButtonId.Back, Action.PrevTab, ButtonBindingViewModel.Catalog,
            (button, action) =>
            {
                cfg.SetAppOverride("dev", "chrome.exe", button, GestureDirection.Click, action);
                Refresh();
            });
        Refresh();
        Assert.True(editor.CanResetToDefault);

        editor.ResetToDefaultCommand.Execute(null);

        Assert.Equal(fallback, editor.Selected.Action);
        Assert.Null(cfg.AppOverride("dev", "chrome.exe", ButtonId.Back, GestureDirection.Click));
        Assert.True(editor.UsesDefault);
        Assert.False(editor.CanResetToDefault);

        // Editing Default itself: there is nothing to reset to.
        editor.DefaultAction = null;
        editor.UsesDefault = false;
        Assert.False(editor.CanResetToDefault);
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

    [Fact]
    public void WindowGrowsJustEnoughToShowTheButtonsTabWithoutScrolling()
    {
        var window = new Avalonia.Size(900, 600);
        var max = new Avalonia.Size(1900, 1000);
        var viewport = new Avalonia.Size(880, 420);

        // Fits already: nothing to do (and never shrink).
        Assert.Equal(default, OpenLogi.App.Views.MainWindow.GrowthToFit(new(700, 400), viewport, window, max));
        // Too wide and too tall: grow by what is missing.
        Assert.Equal(new Avalonia.Size(60, 81),
            OpenLogi.App.Views.MainWindow.GrowthToFit(new(940, 500.2), viewport, window, max));
        // Never past the screen.
        Assert.Equal(new Avalonia.Size(1000, 400),
            OpenLogi.App.Views.MainWindow.GrowthToFit(new(5000, 5000), viewport, window, max));
    }

    [Fact]
    public void LogoContentBoundsIgnoreTheTransparentMargin()
    {
        // 8x6 image, rows padded to 40 bytes; a glyph at x 2..4, y 1..3.
        const int width = 8, height = 6, stride = 40;
        var pixels = new byte[stride * height];
        void SetAlpha(int x, int y, byte alpha) => pixels[y * stride + x * 4 + 3] = alpha;

        Assert.Null(PackagedApps.ContentBounds(pixels, width, height, stride)); // nothing visible

        SetAlpha(2, 1, 255);
        SetAlpha(4, 3, 200);
        SetAlpha(7, 5, 4); // a shadow's faint edge: not content
        Assert.Equal(new Avalonia.PixelRect(2, 1, 3, 3), PackagedApps.ContentBounds(pixels, width, height, stride));
    }
}
