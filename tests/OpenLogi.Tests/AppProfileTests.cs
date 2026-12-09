using OpenLogi.Agent;
using OpenLogi.Core.Actions;
using OpenLogi.Core.Config;
using OpenLogi.Core.Gestures;
using OpenLogi.Input;

namespace OpenLogi.Tests;

/// <summary>
/// Application profiles: an app's profile stores only what differs from Default,
/// follows Default everywhere else, and is what the agent dispatches from while that
/// app is in front.
/// </summary>
public class AppProfileTests
{
    private const string Dev = "2b042";
    private const string Chrome = "chrome.exe";

    private static Config WithChrome()
    {
        var cfg = new Config();
        cfg.AddAppProfile(Dev, Chrome, "Google Chrome", @"C:\Program Files\Google\Chrome\Application\chrome.exe");
        return cfg;
    }

    // ── Storage rules ────────────────────────────────────────────────────────

    [Fact]
    public void KeyIsTheLowerCasedExeFileName()
    {
        Assert.Equal("chrome.exe", AppProfile.KeyFromPath(@"C:\Program Files\Google\Chrome\Application\Chrome.EXE"));
        // A versioned install folder does not change the key.
        Assert.Equal(AppProfile.KeyFromPath(@"C:\Users\u\AppData\Local\Discord\app-1.0.9163\Discord.exe"),
            AppProfile.KeyFromPath(@"C:\Users\u\AppData\Local\Discord\app-1.0.9200\Discord.exe"));
    }

    [Fact]
    public void UnsetSlotFollowsALaterDefaultChange()
    {
        var cfg = WithChrome();
        cfg.SetAppOverride(Dev, Chrome, ButtonId.Forward, GestureDirection.Click, Action.Copy);

        cfg.SetBinding(Dev, ButtonId.Back, new Binding.Single(Action.Paste));

        Assert.Equal(Action.Paste, cfg.EffectiveAction(Dev, Chrome, ButtonId.Back, GestureDirection.Click));
        Assert.Equal(Action.Copy, cfg.EffectiveAction(Dev, Chrome, ButtonId.Forward, GestureDirection.Click));
    }

    [Fact]
    public void StoringDefaultsOwnActionStoresNothing()
    {
        var cfg = WithChrome();
        cfg.SetBinding(Dev, ButtonId.Back, new Binding.Single(Action.Paste));

        cfg.SetAppOverride(Dev, Chrome, ButtonId.Back, GestureDirection.Click, Action.Paste);

        Assert.Null(cfg.AppOverride(Dev, Chrome, ButtonId.Back, GestureDirection.Click));
        Assert.Empty(cfg.Devices[Dev].AppProfiles[Chrome].Overrides);
    }

    [Fact]
    public void OverrideForAnAppWithoutAProfileIsIgnored()
    {
        var cfg = new Config();
        cfg.SetAppOverride(Dev, Chrome, ButtonId.Back, GestureDirection.Click, Action.Copy);
        Assert.Empty(cfg.AppProfiles(Dev));
    }

    [Fact]
    public void PruneDropsOverridesThatDefaultCaughtUpWith()
    {
        var cfg = WithChrome();
        cfg.SetAppOverride(Dev, Chrome, ButtonId.Back, GestureDirection.Click, Action.Copy);
        cfg.SetAppOverride(Dev, Chrome, ButtonId.Forward, GestureDirection.Click, Action.Paste);

        cfg.SetBinding(Dev, ButtonId.Back, new Binding.Single(Action.Copy)); // Default now equals the override
        cfg.PruneRedundantOverrides(Dev);

        Assert.Null(cfg.AppOverride(Dev, Chrome, ButtonId.Back, GestureDirection.Click));
        Assert.Equal(Action.Paste, cfg.AppOverride(Dev, Chrome, ButtonId.Forward, GestureDirection.Click));

        // ...and from then on it follows Default.
        cfg.SetBinding(Dev, ButtonId.Back, new Binding.Single(Action.Undo));
        Assert.Equal(Action.Undo, cfg.EffectiveAction(Dev, Chrome, ButtonId.Back, GestureDirection.Click));
    }

    [Fact]
    public void ResetCopyAndDelete()
    {
        var cfg = WithChrome();
        cfg.AddAppProfile(Dev, "code.exe", "Code", null);
        cfg.SetAppOverride(Dev, Chrome, ButtonId.Back, GestureDirection.Click, Action.Copy);
        cfg.SetAppOverride(Dev, Chrome, ButtonId.GestureButton, GestureDirection.Left, Action.Undo);
        cfg.SetAppOverride(Dev, "code.exe", ButtonId.Forward, GestureDirection.Click, Action.Paste);

        cfg.CopyAppProfile(Dev, Chrome, "code.exe");
        Assert.Equal(Action.Copy, cfg.AppOverride(Dev, "code.exe", ButtonId.Back, GestureDirection.Click));
        Assert.Equal(Action.Undo, cfg.AppOverride(Dev, "code.exe", ButtonId.GestureButton, GestureDirection.Left));
        Assert.Null(cfg.AppOverride(Dev, "code.exe", ButtonId.Forward, GestureDirection.Click)); // replaced, not merged

        // A copy, not a shared map: editing one leaves the other alone.
        cfg.SetAppOverride(Dev, "code.exe", ButtonId.Back, GestureDirection.Click, Action.Redo);
        Assert.Equal(Action.Copy, cfg.AppOverride(Dev, Chrome, ButtonId.Back, GestureDirection.Click));

        cfg.ResetAppProfile(Dev, Chrome);
        Assert.Empty(cfg.Devices[Dev].AppProfiles[Chrome].Overrides);
        Assert.True(cfg.AppProfiles(Dev).ContainsKey(Chrome));

        cfg.DeleteAppProfile(Dev, Chrome);
        Assert.False(cfg.AppProfiles(Dev).ContainsKey(Chrome));
    }

    // ── Which buttons are diverted ───────────────────────────────────────────

    [Fact]
    public void AppOnlySwipeDivertsTheButton()
    {
        var cfg = WithChrome();
        Assert.DoesNotContain(ButtonId.Back, cfg.GestureButtons(Dev));

        cfg.SetAppOverride(Dev, Chrome, ButtonId.Back, GestureDirection.Left, Action.PrevTab);
        Assert.Contains(ButtonId.Back, cfg.GestureButtons(Dev));
        // Default itself still does not gesture with it.
        Assert.DoesNotContain(ButtonId.Back, cfg.DefaultGestureButtons(Dev));

        cfg.DisableGestures(Dev);
        Assert.Empty(cfg.GestureButtons(Dev));
        cfg.EnableGestures(Dev);

        cfg.ResetAppProfile(Dev, Chrome);
        Assert.DoesNotContain(ButtonId.Back, cfg.GestureButtons(Dev));
    }

    [Fact]
    public void AppOnlyClickOrDoNothingSwipeDoesNotDivert()
    {
        var cfg = WithChrome();
        cfg.SetAppOverride(Dev, Chrome, ButtonId.Back, GestureDirection.Click, Action.Copy);
        Assert.DoesNotContain(ButtonId.Back, cfg.GestureButtons(Dev));

        // A swipe set to Do Nothing equals Default's (no swipe), so nothing is stored at all.
        cfg.SetAppOverride(Dev, Chrome, ButtonId.Back, GestureDirection.Up, Action.None);
        Assert.DoesNotContain(ButtonId.Back, cfg.GestureButtons(Dev));
    }

    [Fact]
    public void DeletingTheProfileReleasesItsDivertedButton()
    {
        var cfg = WithChrome();
        cfg.SetAppOverride(Dev, Chrome, ButtonId.Back, GestureDirection.Left, Action.PrevTab);
        cfg.DeleteAppProfile(Dev, Chrome);
        Assert.DoesNotContain(ButtonId.Back, cfg.GestureButtons(Dev));
    }

    // ── What the agent dispatches ────────────────────────────────────────────

    [Fact]
    public void ClickMapUsesTheForegroundAppsProfile()
    {
        var cfg = WithChrome();
        cfg.SetBinding(Dev, ButtonId.Back, new Binding.Single(Action.BrowserBack));
        cfg.SetAppOverride(Dev, Chrome, ButtonId.Back, GestureDirection.Click, Action.Undo);

        Assert.Equal(Action.Undo, BindingMaps.BindingsFor(cfg, Dev, Chrome)[ButtonId.Back]);
        Assert.Equal(Action.BrowserBack, BindingMaps.BindingsFor(cfg, Dev, "notepad.exe")[ButtonId.Back]);
        Assert.Equal(Action.BrowserBack, BindingMaps.BindingsFor(cfg, Dev, null)[ButtonId.Back]);
    }

    [Fact]
    public void GestureMapUsesTheForegroundAppsProfilePerDirection()
    {
        var cfg = WithChrome();
        cfg.SetAppOverride(Dev, Chrome, ButtonId.GestureButton, GestureDirection.Left, Action.Copy);

        var chrome = BindingMaps.GestureBindingsFor(cfg, Dev, ButtonId.GestureButton, Chrome);
        Assert.Equal(Action.Copy, chrome[GestureDirection.Left]);
        Assert.Equal(Bindings.DefaultGestureBinding(GestureDirection.Right), chrome[GestureDirection.Right]);

        var other = BindingMaps.GestureBindingsFor(cfg, Dev, ButtonId.GestureButton, "notepad.exe");
        Assert.Equal(Bindings.DefaultGestureBinding(GestureDirection.Left), other[GestureDirection.Left]);
    }

    [Fact]
    public void ButtonDivertedOnlyForAnAppKeepsItsDefaultClickElsewhere()
    {
        var cfg = WithChrome();
        cfg.SetBinding(Dev, ButtonId.Back, new Binding.Single(Action.Paste));
        cfg.SetAppOverride(Dev, Chrome, ButtonId.Back, GestureDirection.Left, Action.PrevTab);

        // Diverted everywhere, so its click is dispatched from the gesture map: in
        // another app that is Default's single action, and no swipe does anything.
        var other = BindingMaps.GestureBindingsFor(cfg, Dev, ButtonId.Back, "notepad.exe");
        Assert.Equal(Action.Paste, other[GestureDirection.Click]);
        Assert.Equal(Action.None, other[GestureDirection.Left]);

        var chrome = BindingMaps.GestureBindingsFor(cfg, Dev, ButtonId.Back, Chrome);
        Assert.Equal(Action.Paste, chrome[GestureDirection.Click]);
        Assert.Equal(Action.PrevTab, chrome[GestureDirection.Left]);

        // A button never diverted, with no built-in click either, still resolves.
        var fresh = WithChrome();
        fresh.SetAppOverride(Dev, Chrome, ButtonId.Forward, GestureDirection.Up, Action.Copy);
        Assert.Equal(Bindings.DefaultBinding(ButtonId.Forward),
            BindingMaps.GestureBindingsFor(fresh, Dev, ButtonId.Forward, null)[GestureDirection.Click]);
    }

    // ── Config file ──────────────────────────────────────────────────────────

    [Fact]
    public void RoundTripsThroughToml()
    {
        var cfg = WithChrome();
        cfg.AddAppProfile(Dev, "calculatorapp.exe", "Calculator", null, "Microsoft.WindowsCalculator_8wekyb3d8bbwe");
        cfg.AddAppProfile(Dev, "empty.exe", "Empty", @"C:\Tools\empty.exe");
        cfg.SetAppOverride(Dev, Chrome, ButtonId.Back, GestureDirection.Click, Action.Undo);
        cfg.SetAppOverride(Dev, Chrome, ButtonId.GestureButton, GestureDirection.Left, Action.Copy);
        cfg.SetAppOverride(Dev, Chrome, ButtonId.GestureButton, GestureDirection.Up,
            Action.CustomShortcut(KeyCombo.Parse("Ctrl+Shift+T")));

        var toml = ConfigCodec.Serialize(cfg);
        Assert.Contains("app_profiles", toml);
        Assert.DoesNotContain("per_app_bindings", toml);

        var back = ConfigCodec.Parse(toml, "inline").Devices[Dev].AppProfiles;
        Assert.Equal(["calculatorapp.exe", Chrome, "empty.exe"], back.Keys);

        Assert.Equal("Google Chrome", back[Chrome].Name);
        Assert.Equal(@"C:\Program Files\Google\Chrome\Application\chrome.exe", back[Chrome].Path);
        Assert.Null(back[Chrome].Package);
        Assert.Equal(Action.Undo, back[Chrome].Overrides[ButtonId.Back][GestureDirection.Click]);
        Assert.Equal(Action.Copy, back[Chrome].Overrides[ButtonId.GestureButton][GestureDirection.Left]);
        Assert.Equal(Action.CustomShortcut(KeyCombo.Parse("Ctrl+Shift+T")),
            back[Chrome].Overrides[ButtonId.GestureButton][GestureDirection.Up]);

        Assert.Equal("Microsoft.WindowsCalculator_8wekyb3d8bbwe", back["calculatorapp.exe"].Package);
        Assert.Null(back["calculatorapp.exe"].Path);

        // A profile that stores nothing still comes back.
        Assert.Equal("Empty", back["empty.exe"].Name);
        Assert.Empty(back["empty.exe"].Overrides);
    }

    [Fact]
    public void OldPerAppBindingsTableIsIgnored()
    {
        var toml = "schema_version = 3\n[devices.dev.per_app_bindings.\"com.example.App\"]\nBack = \"Copy\"\n";
        var cfg = ConfigCodec.Parse(toml, "inline");
        Assert.Empty(cfg.Devices["dev"].AppProfiles);
    }

    [Fact]
    public void LoadPrunesOverridesEqualToDefault()
    {
        var dir = Directory.CreateTempSubdirectory("openlogi-test-");
        try
        {
            var path = Path.Combine(dir.FullName, "config.toml");
            File.WriteAllText(path,
                "schema_version = 4\n" +
                "[devices.dev.bindings]\nBack = \"Copy\"\n" +
                "[devices.dev.app_profiles.\"a.exe\"]\nname = \"A\"\n" +
                "[devices.dev.app_profiles.\"a.exe\".buttons.Back]\nClick = \"Copy\"\n" +
                "[devices.dev.app_profiles.\"a.exe\".buttons.Forward]\nClick = \"Paste\"\n");

            var cfg = Config.LoadFromPath(path);
            Assert.Null(cfg.AppOverride("dev", "a.exe", ButtonId.Back, GestureDirection.Click));
            Assert.Equal(Action.Paste, cfg.AppOverride("dev", "a.exe", ButtonId.Forward, GestureDirection.Click));
        }
        finally { dir.Delete(recursive: true); }
    }

    // ── Foreground app (UWP frame lookup) ────────────────────────────────────

    [Fact]
    public void HostedProcessIsTheFirstChildThatIsNotTheFrame()
    {
        Assert.Equal(700u, ForegroundApp.PickHostedProcess(framePid: 100, [100, 100, 700, 900]));
        Assert.Null(ForegroundApp.PickHostedProcess(framePid: 100, [100, 100]));
        Assert.Null(ForegroundApp.PickHostedProcess(framePid: 100, []));
        Assert.Equal(700u, ForegroundApp.PickHostedProcess(framePid: 100, [0, 700])); // an unreadable child is skipped
    }
}
