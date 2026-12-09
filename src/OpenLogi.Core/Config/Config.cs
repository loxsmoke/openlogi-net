using OpenLogi.Core.Actions;
using OpenLogi.Core.DeviceInfo;
using OpenLogi.Core.Gestures;

namespace OpenLogi.Core.Config;

/// <summary>
/// Top-level config document, persisted as TOML. Ported from Rust
/// <c>config::Config</c>. Per-device state is keyed by a stable physical-device
/// config key (see <see cref="DeviceModelInfo.ConfigKey"/>).
/// </summary>
public sealed class Config
{
    /// <summary>
    /// The schema version the current build produces. The Rust crate's v1→v2→v3
    /// legacy migration is intentionally NOT ported: this greenfield app has no
    /// pre-existing OpenLogi.net config files to migrate. Loading still rejects a
    /// file from a newer build.
    /// </summary>
    public const uint SchemaVersion = 4;

    public uint Version { get; set; } = SchemaVersion;
    public AppSettings AppSettings { get; set; } = new();
    public string? SelectedDevice { get; set; }
    public SortedDictionary<string, DeviceConfig> Devices { get; set; } = new(StringComparer.Ordinal);

    // ── Persistence ────────────────────────────────────────────────────────────

    /// <summary>Load from the default user path, or <see cref="Config"/> defaults if absent.</summary>
    public static Config LoadOrDefault() => LoadFromPath(Paths.ConfigPath());

    /// <summary>Load from <paramref name="path"/>, or defaults if the file does not exist.</summary>
    public static Config LoadFromPath(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (FileNotFoundException)
        {
            return new Config();
        }
        catch (DirectoryNotFoundException)
        {
            return new Config();
        }
        catch (IOException e)
        {
            throw new ConfigException($"could not read config at {path}", e);
        }

        var config = ConfigCodec.Parse(text, path);
        // Accept any version up to the current one; reject only a newer file,
        // loudly, so a downgraded build refuses to load (and silently wipe) it.
        if (config.Version > SchemaVersion)
            throw new ConfigException($"config at {path} has unsupported schema_version {config.Version}");
        config.Version = SchemaVersion;
        // A hand-edited file may store an app assignment equal to Default's; "stored"
        // must always mean "differs from Default" (it is what the UI's marker shows).
        foreach (var key in config.Devices.Keys.ToList())
            config.PruneRedundantOverrides(key);
        return config;
    }

    /// <summary>Write atomically to the default user path.</summary>
    public void SaveAtomic() => SaveToPath(Paths.ConfigPath());

    /// <summary>Write atomically to <paramref name="path"/> (temp file + rename).</summary>
    public void SaveToPath(string path)
    {
        try
        {
            var parent = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            var body = ConfigCodec.Serialize(this);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, body);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e) when (e is not ConfigException)
        {
            throw new ConfigException($"could not write config at {path}", e);
        }
    }

    // ── Bindings ─────────────────────────────────────────────────────────────

    /// <summary>The bindings stored for <paramref name="deviceKey"/>, or an empty map.</summary>
    public SortedDictionary<ButtonId, Binding> BindingsFor(string deviceKey) =>
        Devices.TryGetValue(deviceKey, out var d)
            ? new SortedDictionary<ButtonId, Binding>(d.Bindings)
            : new SortedDictionary<ButtonId, Binding>();

    /// <summary>Record <paramref name="binding"/> for <paramref name="button"/>, replacing the whole binding.</summary>
    public void SetBinding(string deviceKey, ButtonId button, Binding binding) =>
        Device(deviceKey).Bindings[button] = binding;

    /// <summary>
    /// The gesture sub-bindings stored under <paramref name="button"/>, or an empty
    /// map when that button has no gesture binding. Purely the stored map — global
    /// on/off and defaults are the caller's concern.
    /// </summary>
    public SortedDictionary<GestureDirection, Actions.MouseAction> GestureBindingsFor(string deviceKey, ButtonId button) =>
        Devices.TryGetValue(deviceKey, out var d)
            && d.Bindings.TryGetValue(button, out var b)
            && b is Binding.Gesture g
                ? new SortedDictionary<GestureDirection, Actions.MouseAction>(g.Map)
                : new SortedDictionary<GestureDirection, Actions.MouseAction>();

    /// <summary>
    /// Every button the device diverts for gestures: Default's gesture buttons
    /// (<see cref="DefaultGestureButtons"/>) plus any button an app profile gives a
    /// swipe to. Diverting happens on the mouse and cannot follow the foreground app,
    /// so one app's swipe diverts the button everywhere (elsewhere its swipes resolve
    /// to Do Nothing and its click to Default's action). Empty when gestures are
    /// globally off (<see cref="DisableGestures"/>).
    /// </summary>
    public IReadOnlyList<ButtonId> GestureButtons(string deviceKey)
    {
        var result = DefaultGestureButtons(deviceKey);
        if (!GesturesEnabled(deviceKey) || !Devices.TryGetValue(deviceKey, out var device))
            return result;
        List<ButtonId>? merged = null;
        foreach (var profile in device.AppProfiles.Values)
            foreach (var (button, map) in profile.Overrides)
            {
                if ((merged ?? result).Contains(button)) continue;
                if (!map.Any(kv => kv.Key != GestureDirection.Click && kv.Value.Kind != ActionKind.None)) continue;
                merged ??= [.. result];
                merged.Add(button);
            }
        return merged ?? result;
    }

    /// <summary>
    /// Whether the thumb wheel's rotation must be diverted at the device: Default or
    /// any app profile binds one of its directions to something other than the
    /// built-in horizontal scroll. Like the gesture diverts this cannot follow the
    /// foreground app, so one app's remap diverts the wheel everywhere (elsewhere
    /// each step resolves to that profile's action, horizontal scroll by default).
    /// Left native otherwise, so an unconfigured wheel keeps its firmware scrolling.
    /// </summary>
    public bool ThumbwheelRotationRemapped(string deviceKey)
    {
        ButtonId[] rotation = [ButtonId.ThumbwheelScrollUp, ButtonId.ThumbwheelScrollDown];
        foreach (var button in rotation)
            if (!DefaultClickAction(deviceKey, button).Equals(Bindings.DefaultBinding(button)))
                return true;
        // A stored app assignment always differs from Default's (see SetAppOverride).
        return Devices.TryGetValue(deviceKey, out var device)
            && device.AppProfiles.Values.Any(p => rotation.Any(b =>
                p.Overrides.TryGetValue(b, out var map) && map.ContainsKey(GestureDirection.Click)));
    }

    /// <summary>
    /// The buttons Default itself gestures with: every button whose stored binding is
    /// a gesture map. The dedicated gesture button counts even when unconfigured — its
    /// default binding is a full gesture map. Empty when gestures are globally off
    /// (<see cref="DisableGestures"/>); several buttons may gesture at once.
    /// </summary>
    public IReadOnlyList<ButtonId> DefaultGestureButtons(string deviceKey)
    {
        if (Devices.TryGetValue(deviceKey, out var device)
            && (((device.GestureOwner is GestureOwner.Off))))
            return [];
        var result = new List<ButtonId>();
        var bindings = Devices.TryGetValue(deviceKey, out var d) ? d.Bindings : null;
        if (bindings is not null)
            foreach (var (id, b) in bindings)
                if (b.IsGesture())
                    result.Add(id);
        if (bindings is null || !bindings.ContainsKey(ButtonId.GestureButton))
            result.Add(ButtonId.GestureButton);
        return result;
    }

    /// <summary>
    /// Record <paramref name="button"/> as the gesture-editing selection and turn
    /// gestures globally back on, without touching any button's bindings — unlike
    /// <see cref="SetGestureOwner"/>, merely selecting a button must not create a
    /// gesture map on it.
    /// </summary>
    public void SetGestureSelection(string deviceKey, ButtonId button) =>
        Device(deviceKey).GestureOwner = new GestureOwner.Button(button);

    /// <summary>Whether gestures are globally enabled (i.e. not explicitly Off).</summary>
    public bool GesturesEnabled(string deviceKey) =>
        !(Devices.TryGetValue(deviceKey, out var d) && (((d.GestureOwner is GestureOwner.Off))));

    /// <summary>
    /// Turn gestures globally back on by clearing an explicit Off (leaving any
    /// recorded button selection or inference untouched otherwise).
    /// </summary>
    public void EnableGestures(string deviceKey)
    {
        if (Devices.TryGetValue(deviceKey, out var d) && (((d.GestureOwner is GestureOwner.Off))))
            d.GestureOwner = null;
    }

    /// <summary>Record <paramref name="action"/> for one <paramref name="direction"/> of a button's gesture binding.</summary>
    public void SetGestureDirection(string deviceKey, ButtonId button, GestureDirection direction, Actions.MouseAction action)
    {
        var binding = EnsureGestureBinding(deviceKey, button);
        if (binding is Binding.Gesture g)
            g.Map[direction] = action;
    }

    private Binding EnsureGestureBinding(string deviceKey, ButtonId button)
    {
        var device = Device(deviceKey);
        if (!device.Bindings.TryGetValue(button, out var entry))
            entry = Bindings.DefaultBindingFor(button);
        entry = entry.UpgradeToGesture();
        device.Bindings[button] = entry;
        return entry;
    }

    /// <summary>The button that owns the device's single gesture role, or <c>null</c> when off.</summary>
    public ButtonId? GestureOwner(string deviceKey)
    {
        if (!Devices.TryGetValue(deviceKey, out var device))
            return ButtonId.GestureButton;
        return device.GestureOwner switch
        {
            Gestures.GestureOwner.Off => null,
            GestureOwner.Button b => b.Id,
            _ => InferGestureOwner(device.Bindings),
        };
    }

    private static ButtonId? InferGestureOwner(SortedDictionary<ButtonId, Binding> bindings)
    {
        foreach (var (id, b) in bindings)
            if (id != ButtonId.GestureButton && b.IsGesture())
                return id;
        if (bindings.TryGetValue(ButtonId.GestureButton, out var gb) && gb is Binding.Single)
            return null;
        return ButtonId.GestureButton;
    }

    /// <summary>Make <paramref name="button"/> the device's sole gesture button.</summary>
    public void SetGestureOwner(string deviceKey, ButtonId button)
    {
        Device(deviceKey).GestureOwner = new GestureOwner.Button(button);
        var binding = EnsureGestureBinding(deviceKey, button).FillGestureDefaults();
        Device(deviceKey).Bindings[button] = binding;
    }

    /// <summary>Turn gestures off for <paramref name="deviceKey"/> (keeping every gesture map intact).</summary>
    public void DisableGestures(string deviceKey) =>
        Device(deviceKey).GestureOwner = Gestures.GestureOwner.OffValue;

    // ── Application profiles ─────────────────────────────────────────────────

    /// <summary>The app profiles stored for <paramref name="deviceKey"/> (app key → profile), or an empty map.</summary>
    public IReadOnlyDictionary<string, AppProfile> AppProfiles(string deviceKey) =>
        Devices.TryGetValue(deviceKey, out var d) ? d.AppProfiles : new SortedDictionary<string, AppProfile>();

    /// <summary>
    /// Create an empty profile (identical to Default) for <paramref name="appKey"/>.
    /// An existing profile keeps what it stores — only its name, path and package are refreshed.
    /// </summary>
    public AppProfile AddAppProfile(string deviceKey, string appKey, string name, string? path, string? package = null)
    {
        var device = Device(deviceKey);
        if (!device.AppProfiles.TryGetValue(appKey, out var profile))
        {
            profile = new AppProfile();
            device.AppProfiles[appKey] = profile;
        }
        profile.Name = name;
        profile.Path = path;
        profile.Package = package;
        return profile;
    }

    public void DeleteAppProfile(string deviceKey, string appKey)
    {
        if (Devices.TryGetValue(deviceKey, out var d))
            d.AppProfiles.Remove(appKey);
    }

    /// <summary>
    /// What Default does for one slot — a button's plain click or one of its swipes —
    /// i.e. what an app profile gets wherever it stores nothing.
    /// </summary>
    public Actions.MouseAction DefaultAction(string deviceKey, ButtonId button, GestureDirection direction) =>
        direction != GestureDirection.Click || GestureButtons(deviceKey).Contains(button)
            ? DefaultGestureAction(deviceKey, button, direction)
            : DefaultClickAction(deviceKey, button);

    /// <summary>
    /// Default's plain-click action for a button that is NOT diverted (it reaches the
    /// OS mouse hook): the stored single action, a gesture map's Click, or the
    /// button's built-in default. A gesture map with no Click has no opinion on the
    /// plain press, so the built-in default stands.
    /// </summary>
    public Actions.MouseAction DefaultClickAction(string deviceKey, ButtonId button)
    {
        if (Devices.TryGetValue(deviceKey, out var d) && d.Bindings.TryGetValue(button, out var binding)
            && !(binding.IsGesture() && binding.DirectionAction(GestureDirection.Click) is null))
            return binding.ClickAction();
        return Bindings.DefaultBinding(button);
    }

    /// <summary>
    /// Default's action for one direction of a button that IS diverted for gestures
    /// (its click and swipes are dispatched from here, not the OS hook). A stored
    /// gesture map answers for itself; the dedicated gesture button falls back to the
    /// built-in per-direction defaults. A button with only a single action — diverted
    /// because an app profile gives it a swipe — keeps that action as its click and
    /// has no swipes.
    /// </summary>
    public Actions.MouseAction DefaultGestureAction(string deviceKey, ButtonId button, GestureDirection direction)
    {
        var binding = Devices.TryGetValue(deviceKey, out var d) && d.Bindings.TryGetValue(button, out var b) ? b : null;
        switch (binding)
        {
            case Binding.Gesture g:
                return g.Map.TryGetValue(direction, out var a) ? a
                    : button == ButtonId.GestureButton ? Bindings.DefaultGestureBinding(direction)
                    : Actions.MouseAction.None;
            case Binding.Single s:
                return direction == GestureDirection.Click ? s.Action : Actions.MouseAction.None;
            default:
                return button == ButtonId.GestureButton ? Bindings.DefaultGestureBinding(direction)
                    : direction == GestureDirection.Click ? Bindings.DefaultBinding(button)
                    : Actions.MouseAction.None;
        }
    }

    /// <summary>The action <paramref name="appKey"/>'s profile stores for one slot, or <c>null</c> when it follows Default.</summary>
    public Actions.MouseAction? AppOverride(string deviceKey, string? appKey, ButtonId button, GestureDirection direction) =>
        appKey is not null
        && Devices.TryGetValue(deviceKey, out var d)
        && d.AppProfiles.TryGetValue(appKey, out var profile)
        && profile.Overrides.TryGetValue(button, out var map)
        && map.TryGetValue(direction, out var action)
            ? action
            : null;

    /// <summary>
    /// Record what <paramref name="appKey"/>'s profile does for one slot. Storing
    /// Default's own action removes the entry instead, so "stored" always means
    /// "differs from Default". The profile itself stays even when it stores nothing.
    /// A no-op for an app with no profile.
    /// </summary>
    public void SetAppOverride(string deviceKey, string appKey, ButtonId button, GestureDirection direction, Actions.MouseAction action)
    {
        if (!Devices.TryGetValue(deviceKey, out var d) || !d.AppProfiles.TryGetValue(appKey, out var profile))
            return;
        // Compare against Default with this slot's own entry out of the way: a swipe
        // stored here can be what diverts the button, which changes Default's click.
        if (profile.Overrides.TryGetValue(button, out var map))
        {
            map.Remove(direction);
            if (map.Count == 0) profile.Overrides.Remove(button);
        }
        if (action.Equals(DefaultAction(deviceKey, button, direction)))
            return;
        if (!profile.Overrides.TryGetValue(button, out map))
        {
            map = new SortedDictionary<GestureDirection, Actions.MouseAction>();
            profile.Overrides[button] = map;
        }
        map[direction] = action;
    }

    /// <summary>Make <paramref name="appKey"/>'s profile identical to Default by dropping everything it stores.</summary>
    public void ResetAppProfile(string deviceKey, string appKey)
    {
        if (Devices.TryGetValue(deviceKey, out var d) && d.AppProfiles.TryGetValue(appKey, out var profile))
            profile.Overrides.Clear();
    }

    /// <summary>
    /// Replace <paramref name="toKey"/>'s stored assignments with a copy of
    /// <paramref name="fromKey"/>'s. Both are relative to the same Default, so the two
    /// profiles then behave identically.
    /// </summary>
    public void CopyAppProfile(string deviceKey, string fromKey, string toKey)
    {
        if (fromKey == toKey
            || !Devices.TryGetValue(deviceKey, out var d)
            || !d.AppProfiles.TryGetValue(fromKey, out var from)
            || !d.AppProfiles.TryGetValue(toKey, out var to))
            return;
        to.Overrides.Clear();
        foreach (var (button, map) in from.Overrides)
            to.Overrides[button] = new SortedDictionary<GestureDirection, Actions.MouseAction>(map);
    }

    /// <summary>
    /// Drop every stored app assignment that equals Default's. Run after a Default
    /// edit (and after load): an assignment that has become the same as Default
    /// follows Default from then on.
    /// </summary>
    public void PruneRedundantOverrides(string deviceKey)
    {
        if (!Devices.TryGetValue(deviceKey, out var d)) return;
        foreach (var profile in d.AppProfiles.Values)
            foreach (var button in profile.Overrides.Keys.ToList())
            {
                var map = profile.Overrides[button];
                foreach (var direction in map.Keys.ToList())
                    if (map[direction].Equals(DefaultAction(deviceKey, button, direction)))
                        map.Remove(direction);
                if (map.Count == 0) profile.Overrides.Remove(button);
            }
    }

    /// <summary>
    /// What the mouse does for one slot while <paramref name="appKey"/> is in front:
    /// that app's stored assignment, else Default's.
    /// </summary>
    public Actions.MouseAction EffectiveAction(string deviceKey, string? appKey, ButtonId button, GestureDirection direction) =>
        AppOverride(deviceKey, appKey, button, direction) ?? DefaultAction(deviceKey, button, direction);

    // ── Per-device scalars ───────────────────────────────────────────────────

    public string? SelectedDeviceKey() => SelectedDevice;
    public void SetSelectedDevice(string? key) => SelectedDevice = key;

    public List<uint> DpiPresets(string deviceKey) =>
        Devices.TryGetValue(deviceKey, out var d) ? [.. d.DpiPresets] : [];

    public void SetDpiPresets(string deviceKey, List<uint> presets) =>
        Device(deviceKey).DpiPresets = presets;

    public DeviceIdentity? DeviceIdentity(string deviceKey) =>
        Devices.TryGetValue(deviceKey, out var d) ? d.Identity : null;

    public void SetDeviceIdentity(string deviceKey, DeviceIdentity identity) =>
        Device(deviceKey).Identity = identity;

    public IEnumerable<(string Key, DeviceIdentity Identity)> KnownIdentities() =>
        Devices.Where(kv => kv.Value.Identity is not null).Select(kv => (kv.Key, kv.Value.Identity!));

    public Lighting? Lighting(string deviceKey) =>
        Devices.TryGetValue(deviceKey, out var d) ? d.Lighting : null;

    public void SetLighting(string deviceKey, Lighting lighting) =>
        Device(deviceKey).Lighting = lighting;

    /// <summary>
    /// Record which lighting source is active (0 = "No profile" custom/host, N ≥ 1 =
    /// onboard profile N) without disturbing the stored colours, so the custom colours
    /// can be re-applied after the keyboard sleeps. Creates a default Lighting if none.
    /// </summary>
    public void SetLightingProfile(string deviceKey, int profile)
    {
        var device = Device(deviceKey);
        device.Lighting = (device.Lighting ?? new Lighting()) with { Profile = profile };
    }

    public uint? Dpi(string deviceKey) =>
        Devices.TryGetValue(deviceKey, out var d) ? d.Dpi : null;

    public void SetDpi(string deviceKey, uint dpi) => Device(deviceKey).Dpi = dpi;

    public SmartShift? SmartShift(string deviceKey) =>
        Devices.TryGetValue(deviceKey, out var d) ? d.SmartShift : null;

    public void SetSmartShift(string deviceKey, SmartShift smartshift) =>
        Device(deviceKey).SmartShift = smartshift;

    public bool InvertScroll(string deviceKey) =>
        Devices.TryGetValue(deviceKey, out var d) && d.InvertScroll;

    public void SetInvertScroll(string deviceKey, bool invert) =>
        Device(deviceKey).InvertScroll = invert;

    public bool SmoothScroll(string deviceKey) =>
        Devices.TryGetValue(deviceKey, out var d) && d.SmoothScroll;

    public void SetSmoothScroll(string deviceKey, bool enabled) =>
        Device(deviceKey).SmoothScroll = enabled;

    /// <summary>The saved UVC controls for a camera (control/auto name → value), if any.</summary>
    public SortedDictionary<string, int>? CameraControls(string deviceKey) =>
        Devices.TryGetValue(deviceKey, out var d) ? d.CameraControls : null;

    /// <summary>Persist one UVC control or auto toggle (0/1) for a camera.</summary>
    public void SetCameraControl(string deviceKey, string name, int value)
    {
        var device = Device(deviceKey);
        device.CameraControls ??= new SortedDictionary<string, int>(StringComparer.Ordinal);
        device.CameraControls[name] = value;
    }

    /// <summary>The saved custom camera profiles for a camera (name → snapshot).</summary>
    public SortedDictionary<string, SortedDictionary<string, int>> CameraProfiles(string deviceKey) =>
        Devices.TryGetValue(deviceKey, out var d) ? d.CameraProfiles : new(StringComparer.Ordinal);

    /// <summary>Save (or overwrite) a custom camera profile.</summary>
    public void SaveCameraProfile(string deviceKey, string name, SortedDictionary<string, int> snapshot) =>
        Device(deviceKey).CameraProfiles[name] = new SortedDictionary<string, int>(snapshot, StringComparer.Ordinal);

    /// <summary>Delete a custom camera profile, clearing the active selection if it was that one.</summary>
    public void DeleteCameraProfile(string deviceKey, string name)
    {
        if (!Devices.TryGetValue(deviceKey, out var device)) return;
        device.CameraProfiles.Remove(name);
        if (device.CameraProfile == name)
            device.CameraProfile = null;
    }

    /// <summary>The camera profile last applied, if any.</summary>
    public string? CameraActiveProfile(string deviceKey) =>
        Devices.TryGetValue(deviceKey, out var d) ? d.CameraProfile : null;

    public void SetCameraActiveProfile(string deviceKey, string? name) =>
        Device(deviceKey).CameraProfile = name;

    /// <summary>The resolution and frame rate saved for a camera's live preview, if any.</summary>
    public CameraStreamMode? CameraStreamMode(string deviceKey) =>
        Devices.TryGetValue(deviceKey, out var d) ? d.CameraStreamMode : null;

    public void SetCameraStreamMode(string deviceKey, CameraStreamMode mode) =>
        Device(deviceKey).CameraStreamMode = mode;

    private DeviceConfig Device(string deviceKey)
    {
        if (!Devices.TryGetValue(deviceKey, out var d))
        {
            d = new DeviceConfig();
            Devices[deviceKey] = d;
        }
        return d;
    }
}
