# Application profiles for the mouse Buttons tab

> **Status:** implemented as described here (pull request #23, issue #17); unit tests pass.
> Live per-app dispatch on a real mouse is not yet verified on hardware (see the end of Tests).

Per-application button and gesture assignments: the mouse does one thing in Chrome and
another in Blender, with a "Default" profile covering every app that has no profile of its own.

## Starting point

What the code looked like before this feature — the reasons behind the design below.

- **Tabs** — the "Buttons / Pointer / … / Device" line is the header strip of the `TabControl`
  in `src/OpenLogi.App/Views/MainWindow.axaml`. The Buttons tab is a
  `ScrollViewer` holding the mouse diagram and, to its right, the button panel.
- **What the Buttons tab edits** — `MainWindowViewModel.Diagram.cs` (`RebuildButtonBindings`,
  `Persist`) and `MainWindowViewModel.Gestures.cs` (`BuildDirectionEditors`, `PersistGesture`)
  always read and write the device-wide bindings: every call passes `null` as the app
  (`BindingMaps.BindingsFor(_config, configKey, null)`).
- **Where assignments are stored** — `DeviceConfig.Bindings` (`ButtonId → Binding`), saved as
  `[devices.<key>.bindings]` by `ConfigCodec`. A `Binding` is either one action (`Single`) or a
  map of direction → action (`Gesture`; the directions are the `GestureDirection` enum:
  Up, Down, Left, Right, Click).
- **Per-app storage existed, half-built** — `DeviceConfig.PerAppBindings`
  (`app → ButtonId → MouseAction`), saved as `per_app_bindings`. It holds click actions only
  (no swipes), has no display name, and `Config.SetPerAppBinding` deletes an app's entry as soon
  as it is empty, so a profile with no overrides cannot exist. Nothing in the UI wrote it; only
  `ConfigTests` and `AgentTests` did.
- **Per-app dispatch existed for clicks** — `AgentRuntime.OnMouseEvent` and
  `DispatchDivertedButton` call `MouseHook.FrontmostProcessPath()` (lower-cased full exe path of
  the foreground window) and pass it to `BindingMaps.BindingsFor`, which overlays
  `PerAppBindings` through `Config.EffectiveBindings`.
- **Gestures were not per-app** — `AgentRuntime.DispatchGesture` calls
  `BindingMaps.GestureBindingsFor(config, configKey, button)` with no app.
- **Which buttons are diverted for gestures** — `Config.GestureButtons(deviceKey)`: every button
  whose stored binding is a gesture map, plus the dedicated gesture button. 
  `StartMouseCapturesAsync` (`MainWindowViewModel.Captures.cs`) diverts exactly that list over
  HID++, and `RestartGestureCaptureForSelectedAsync` re-arms it when the list changes.
- **Action rows** — the Click row and the four swipe rows share the `GestureDirectionRow`
  template in `MainWindow.axaml`, backed by `GestureDirectionBindingViewModel`; the
  diagram's hotspot flyout uses `ButtonBindingViewModel`. Both derive from `ActionPickerEditor`.
- **Icons** — the app draws its own vector shapes (`Path Data=…`, `Geometry.Parse` in
  `TrayBatteryIcon.cs`). Nothing in the app extracted icons from other programs.
- **Dialogs** — modal windows are opened from `MainWindow.axaml.cs` and handed to the view model
  as a delegate (`ShortcutRecorder`); confirmations use `ConfirmWindow`.
- **Schema** — `Config.SchemaVersion` was 3; a file with a higher number is refused.

## Goal

1. A **profile strip** at the top of the Buttons tab, directly under the tab header line:
   `Default`, one tile per app profile, then `+` and a pencil, with left/right arrows on the far
   right when the tiles do not fit.
2. The Buttons tab edits **the selected profile**. The mouse uses **the foreground app's
   profile** (or Default) for both clicks and gestures.
3. **Add** a profile by picking an app that has none yet; **manage** profiles (delete, copy,
   reset to default) from the pencil.
4. In an app profile, every assignment that is the same as Default carries a **small Windows
   icon**; one that differs carries a **reset arrow** that puts it back to Default's.

Design principles:

- **An app profile stores only what differs from Default.** An assignment that is not stored is
  taken from Default at the moment the button is pressed. "Same as Default" and "not stored" are
  therefore one and the same thing, which is what the small Windows icon shows. A later edit to
  Default reaches every profile that has not changed that assignment. (Confirmed: profiles
  follow Default; they are not a one-time copy.)
- **Redefine the existing per-app storage instead of adding a second one.** `PerAppBindings` is
  unused by the UI, so it is replaced, not kept alongside.
- **No guessed fallbacks.** An app with no profile uses Default. A profile whose exe is gone
  keeps its stored name and shows a generic app icon — it is never silently mapped to another app.
- **Device-wide things stay device-wide**: the "Enable gestures" switch, DPI, SmartShift, smooth
  scrolling and scroll direction are not part of a profile.

## Behaviour

### Profile strip

```
 Buttons   Pointer   Device
 ─────────────────────────────────────────────────────────────
 [+] [✎] │ [Win] [Chrome] [Blender] [Code]              [‹] [›]
 ─────────────────────────────────────────────────────────────
   (mouse diagram)                        (button panel)
```

- **Order**, left to right: `+`, pencil, a thin vertical separator, then the profile tiles —
  Default first, then app profiles sorted by display name (case-insensitive). (`[Win]` in the
  sketch is the Windows-logo tile for Default.)
- **Tile**: 40×40 button with a 24 px icon. Default uses a Windows-logo shape drawn as a vector
  `Path` (four squares); app profiles use the app's own icon. The selected tile has the accent
  underline (`#2563EB`, the colour the diagram highlight already uses).
- **Tooltip**: "Default" for the first tile; for the others the app's name and, under it in
  dimmed text, the full path of its exe. A packaged app's profile stores no path, so its path is
  asked from the package when the strip is built; if the package is gone the tooltip is the name alone.
- **`+`** opens the app picker. **Pencil** opens the profiles dialog; it is disabled while only
  Default exists. Both are fixed at the left end of the line, before the tiles, and do not
  scroll with them.
- **Overflow**: the tiles live in a horizontal scroller with hidden scrollbars that fills the
  space between the pencil and the right edge. When the tiles
  are wider than the space, `‹` and `›` appear at the right end of the line; each is disabled at
  its end of the list, scrolls by one tile per click and repeats while held (`RepeatButton`).
  The mouse wheel over the strip also scrolls it. Selecting or adding a profile scrolls its tile
  into view. When everything fits, the arrows are not shown.
- **Selection** is which profile the tab edits. It is not saved: the tab opens on Default, and
  goes back to Default when another device is selected. It has no effect on what the mouse does.

### Editing in an app profile

- Every editor on the tab — diagram hotspot flyouts, the panel's Click row, the four swipe rows,
  the Gestures preset dropdown — shows the profile's effective values (its own where stored,
  otherwise Default's) and writes to the selected profile.
- Picking an action equal to Default's removes the stored override (the icon appears). Picking
  anything else stores it (the icon disappears).
- **Small Windows icon** (12 px, same shape as the Default tile, tooltip "Same as Default"):
  - in the panel, between the dropdown and the "Change…" button of the Click row and each swipe row;
  - in the hotspot flyout, on the same rows;
  - on the diagram label, before the action name (for a button whose label reads "Gestures":
    only when all five of its directions come from Default).
  
  It is never shown while Default is selected, so it only ever appears once an app profile exists.
- **Reset arrow** (tooltip "Reset to Default"): in the same spot on the Click row, each swipe row
  and the hotspot flyout rows, shown instead of the Windows icon when the row stores its own
  value. Clicking it removes that override. The Gestures preset row has the pair for the four
  swipes together: the Windows icon when all four are Default's, otherwise an arrow
  ("Reset gestures to Default") that resets all of them.
- The Gestures preset dropdown applies its four swipes through the same path, so a preset that
  matches Default leaves nothing stored.
- "Enable gestures" stays visible and keeps acting on the whole device.
- Ctrl+Z history is cleared when the selected profile changes (it already is when the selected
  button changes).

### Adding a profile — the app picker

Modelled on Logitech Options+ "Add application": a list of installed applications with their
icons, plus a way to pick an executable by hand. *(Written from memory of Options+, not checked
against a current install.)*

- Modal `AppPickerWindow`: search box on top, scrolling list of rows (icon + name), then
  "Browse…" and "Rescan" on the left, "Add" and "Cancel" on the right. Double-click or Enter on
  a row adds it. Hovering a row shows the full path of its exe.
- **Search** matches the displayed name only — not the path and not the exe file name.
- **The list is scanned once and kept in memory** for the rest of the session, so the dialog
  opens at once from the second time on. What is kept is the full merged list; the apps that
  already have a profile on this device are filtered out each time the dialog opens. An app
  installed or started after the scan shows up only after **Rescan**, which runs the scan again.
- **The list** is the union of, de-duplicated by app key:
  - Start-menu shortcuts (`.lnk`) under the all-users and current-user Programs folders, each
    resolved to its target `.exe`; shortcuts whose target is not an `.exe` or cannot be resolved
    are skipped;
  - installed packaged apps (Microsoft Store / MSIX), whether running or not — these have no
    `.lnk` shortcut, so the first source never sees them. This covers UWP apps (Calculator,
    Settings) and packaged desktop apps (Windows Terminal, Notepad) alike. See "Packaged apps"
    under Windows services;
  - processes that currently own a visible top-level window. A window owned by
    `ApplicationFrameHost.exe` is resolved to the UWP app inside it with the same child-window
    lookup the agent uses (see Agent), so a running UWP app is listed under its own exe.
- **Left out**: apps that already have a profile on this device, OpenLogi itself, and
  `ApplicationFrameHost.exe`.
- When the same app key comes from several sources, the entry is taken from the first that has
  it, in this order: packaged app, Start-menu shortcut, running process.
- **Name** shown and stored: the packaged app's display name, or the Start-menu shortcut's name,
  otherwise the exe's `FileDescription`, otherwise the file name without `.exe`.
- **Browse…** opens a file picker filtered to `*.exe`. Choosing an exe that already has a
  profile selects that profile instead of creating a second one.
- The new profile starts with nothing stored (identical to Default), becomes the selected tile
  and is scrolled into view.

### Managing profiles — the pencil

Modal `ProfilesWindow` listing every profile, Default first:

| Row | Controls |
|---|---|
| Default | icon, name — no actions |
| App profile | icon, name, **Copy from…** (a button that lists the other app profiles), **Reset to default**, **Delete** |

- **Reset to default** makes the profile identical to Default by removing everything it stores.
- **Copy from X** replaces the profile's stored overrides with a copy of X's. Both are relative
  to the same Default, so the two profiles then behave identically.
- **Delete** removes the profile; if it was the selected tile, Default becomes selected.
- Each of the three asks first through `ConfirmWindow`, naming the profile(s) involved.
- Copying *into* Default is not offered: it would rewrite the device's own bindings and change
  which buttons are diverted for every app.

## Design

### Stored data

`DeviceConfig.PerAppBindings` is replaced by:

```csharp
public SortedDictionary<string, AppProfile> AppProfiles { get; set; } = new(StringComparer.Ordinal);

public sealed class AppProfile
{
    public string Name { get; set; } = "";      // tooltip / list text; survives the exe being removed
    public string? Path { get; set; }           // last known full exe path, used only to load the icon
    public string? Package { get; set; }        // package family name for a Store/MSIX app, used only to load its logo
    public SortedDictionary<ButtonId, SortedDictionary<GestureDirection, MouseAction>> Overrides { get; set; } = new();
}
```

- A new class is needed because the old map has nowhere to keep the name and path, cannot hold
  swipes, and cannot represent a profile with no overrides.
- `Overrides` is always keyed by direction, and a plain click is the `Click` direction. This
  gives one way to write each assignment (a `Binding` would allow both `Single(x)` and
  `Gesture{Click=x}` for the same thing).
- **App key** (the dictionary key): the lower-cased exe **file name**, e.g. `chrome.exe`. The
  full path is not used for matching because many apps install into versioned folders
  (`…\app-1.0.9163\Discord.exe`) and the profile would stop matching after every update.

On disk:

```toml
[devices.2b042.app_profiles."chrome.exe"]
name = "Google Chrome"
path = 'C:\Program Files\Google\Chrome\Application\chrome.exe'

[devices.2b042.app_profiles."chrome.exe".buttons.Back]
Click = "Undo"

[devices.2b042.app_profiles."chrome.exe".buttons.GestureButton]
Left = "PrevTab"
Up = { CustomShortcut = "Ctrl+Shift+T" }
```

A packaged app stores its family name instead of a path, because its install folder changes
with every update:

```toml
[devices.2b042.app_profiles."calculatorapp.exe"]
name = "Calculator"
package = "Microsoft.WindowsCalculator_8wekyb3d8bbwe"
```

- `ConfigCodec` reuses `SerializeAction` / `ParseAction` and `SerializeGestureMap` for the inner tables.
- `per_app_bindings` is no longer read or written.
- `Config.SchemaVersion` becomes 4, so an older build refuses the file rather than saving it
  back without the profiles.

### Resolving an assignment

One rule for every (button, direction) slot, where direction is Click or one of the four swipes:

> profile's stored override for the slot, if the foreground app has a profile and stores one;
> otherwise exactly what Default gives today.

`Config` API (replacing `EffectiveBindings` and `SetPerAppBinding`):

| Method | What it does |
|---|---|
| `AppProfiles(deviceKey)` | the profiles, for the strip and dialogs |
| `AddAppProfile(deviceKey, appKey, name, path, package)` | creates an empty profile (a packaged app passes its package family name and no path) |
| `DeleteAppProfile(deviceKey, appKey)` | |
| `AppOverride(deviceKey, appKey, button, direction)` | the stored override or `null` |
| `SetAppOverride(deviceKey, appKey, button, direction, action)` | stores it, or removes it when `action` equals Default's value for that slot; removes a button's table when it empties (the profile itself stays) |
| `ResetAppProfile(deviceKey, appKey)` | clears `Overrides` |
| `CopyAppProfile(deviceKey, fromKey, toKey)` | deep-copies `Overrides` |
| `DefaultAction(deviceKey, button, direction)` | what Default does for one slot — what a profile gets where it stores nothing |
| `EffectiveAction(deviceKey, appKey, button, direction)` | the stored override, else `DefaultAction` |
| `PruneRedundantOverrides(deviceKey)` | removes every override that equals Default; called after any Default edit and after load, so "stored" always means "differs from Default" |

`BindingMaps` (`src/OpenLogi.Agent/Bindings.cs`):

- `BindingsFor(config, configKey, appKey)` — builds the Default click map as now, then applies
  the profile's `Click` overrides.
- `GestureBindingsFor(config, configKey, button, appKey)` — new last parameter; per direction,
  the profile's override, else today's value. Still empty when the button is not in
  `GestureButtons`.
- `OsHookGesturesFor` (unused on Windows) is switched to the same lookup so it still compiles
  against the new storage.

### Which buttons are diverted

Diverting a button is done on the mouse over HID++ and takes a moment, so it cannot follow the
foreground app. `Config.GestureButtons(deviceKey)` therefore becomes: today's list **plus** any
button for which some app profile stores a swipe (Up/Down/Left/Right) other than Do Nothing.
Still empty while gestures are switched off.

- A button diverted only because of an app profile behaves normally elsewhere: its swipes resolve
  to Do Nothing and its click to Default's action.
- Every write that can change the list — `SetAppOverride` on a swipe, reset, copy, delete —
  compares `GestureButtons` before and after and calls `RestartGestureCaptureForSelectedAsync`
  when it changed (the `wasActive` check in `PersistGesture`, generalised).
- The swipe rows are only shown for buttons the device can divert (`GestureOwnerChoice.CanGesture`),
  so a profile cannot store swipes for a button that cannot gesture.

### Agent

- **UWP lookup** — `MouseHook.FrontmostProcessPath()` gains one step. A true UWP app (Calculator,
  Settings, Microsoft Store) does not own its top-level window: the foreground window belongs to
  `ApplicationFrameHost.exe` and the real app owns a child window inside it. So when the
  foreground window's process is `applicationframehost.exe`, enumerate that window's child
  windows (`EnumChildWindows`) and use the first one whose process id differs from the frame's;
  its exe path is the result. If no such child exists (the app is still starting), the result is
  `null` and Default is used — the frame host itself is never returned as an app.
- All of this lives in a new `ForegroundApp` class in `OpenLogi.Input`
  (`MouseHook.FrontmostProcessPath()` forwards to it).
- `ForegroundApp.FrontmostAppKey()` — the file name of the foreground app's exe path. It remembers
  the last foreground window handle and its key, so the process is only queried when the
  foreground window changes (this now runs on every button event that matters).
- `AgentRuntime.OnMouseEvent` and `DispatchDivertedButton` pass the app key instead of the path.
- `AgentRuntime.DispatchGesture` looks the app key up on the injection thread (it is already off
  the HID++ pump) and passes it to `GestureBindingsFor`.
- The profile used is the foreground app's at the moment the action fires.

### View model

- New `MainWindowViewModel.Profiles.cs` (the names carry `App` because `Profiles` is already
  the keyboard's onboard lighting profiles):
  - `ObservableCollection<ProfileTileViewModel> AppProfileTiles` (app key — `null` for Default —, name, exe path, icon bitmap);
  - `SelectedAppProfile`; changing it reseeds the diagram's pickers in place (the diagram keeps
    its picker objects) and rebuilds the panel's rows;
  - `AddAppProfileCommand`, `EditAppProfilesCommand`, calling window-installed delegates `AppPicker`
    and `ProfilesEditor` (same pattern as `ShortcutRecorder`, no-ops when headless);
  - rebuilt in the same place the bindings are rebuilt on device selection.
- `RebuildButtonBindings`, `BuildDirectionEditors`, `GestureSummaryText`: pass the selected app
  key to `BindingMaps` instead of `null`.
- `Persist` / `PersistGesture`: with an app profile selected, both write
  `SetAppOverride(ck, appKey, button, direction, action)` (a click is `GestureDirection.Click`);
  `ClickEditRoutesToGesture` only applies to Default, and looks only at Default's own gesture
  buttons (`Config.DefaultGestureButtons`) — a button diverted merely because an app profile
  gives it a swipe keeps a single binding in Default. Mirroring between the diagram picker and
  the Click row is unchanged. After a Default edit, call `PruneRedundantOverrides`.
- `ActionPickerEditor` gets an observable `UsesDefault` flag; the owner sets it after each seed
  and each persist from `AppOverride(...) is null` (always `false` while Default is selected).
  `ButtonBindingViewModel` exposes the combined flag for the diagram label. Each editor also
  knows Default's action for its slot (`DefaultAction`), which is what `ResetToDefaultCommand`
  picks; `CanResetToDefault` is "has a Default action and does not use it".

### Views

- `MainWindow.axaml`: wrap the Buttons tab content in a `DockPanel`; the strip is docked to the
  top, the existing `ScrollViewer` fills the rest. Add the marker to `GestureDirectionRow`
  (new `Auto` column), the hotspot flyout rows and the diagram label.
- `Controls/ProfileStrip.axaml` (+ code-behind): a `Grid` with columns `Auto,Auto,Auto,*,Auto` —
  `+`, pencil, separator, the tiles in a `ScrollViewer`, and the two arrow `RepeatButton`s.
  Code-behind owns only layout concerns: arrow visibility (`Extent.Width > Viewport.Width`),
  arrow enabled state, wheel scrolling and bring-into-view.
- `Views/AppPickerWindow.axaml`, `Views/ProfilesWindow.axaml` with their view models.

### Window size

The main window starts at 900×600 (minimum 720×480) and its size is not saved. That is not
always enough for the Buttons tab: what the tab needs depends on the device's picture, on
whether the gesture rows are showing, and on the language. So the size is measured instead of
guessed. `MainWindow.FitToButtonsTab` watches the Buttons tab's `ScrollViewer`; whenever its
content is larger than what it shows, the window grows by the difference
(`MainWindow.GrowthToFit`, a pure function).

- The window only grows, never shrinks, and never past the working area of its screen; if
  growing would push it off the screen it is moved back on.
- It happens when the Buttons tab is first shown, and again if the panel gets taller later
  (gestures switched on, for example).
- Once the user resizes the window by hand, it is left alone for the rest of the run.

### Windows services (`src/OpenLogi.App/Services`)

- `InstalledApps` — merges the three sources (packaged apps, Start-menu shortcuts, windowed
  processes); returns app key, name, path or package, icon. Runs off the UI thread; the picker
  shows a progress bar until it returns. The merged list is kept in a static field;
  `ScanAsync(excludeKeys, rescan)` reuses it unless `rescan` is set.
- `ShellInterop` — resolves a `.lnk` to its target through the shell's `IShellLinkW`, and draws
  an exe's icon into a bitmap. Written as source-generated COM / `LibraryImport`, like the
  camera code, because built-in COM is switched off in the trimmed release build.
- `AppIconCache` — profile → Avalonia `Bitmap`, cached in memory for the session. For a profile
  with a `package`, the package's logo (see below); otherwise the exe's icon extracted with the
  shell (`PrivateExtractIconsW` → icon handle → pixels) at 48 px. Returns `null` when the package is
  no longer installed, the file is missing, or there is no icon; the tile and rows then show a
  generic vector app shape.
- **Packaged apps** (`PackagedApps`) — uses the documented Windows API for this,
  `Windows.Management.Deployment.PackageManager`:
  - `FindPackagesForUser("")` lists the current user's packages (no elevation needed).
    Framework and resource packages are skipped.
  - For each package, `GetAppListEntriesAsync()` gives the apps it shows in the Start menu,
    each with a localized display name and a logo (`DisplayInfo.GetLogo`, requested at 96 px).
  - **The logo's transparent margin is cut off.** Many packages (Files, Game Bar, Family) ship
    only a logo drawn for a Start tile: a small glyph in the middle of an empty canvas, which at
    24 px would show as a speck. The logo is cropped to the rectangle holding its visible pixels
    (`ContentBounds`, a pure function; alpha of 8 or less counts as empty so a soft shadow's edge
    does not keep the margin). It is requested larger than shown so enough pixels remain.
  - The exe name — the profile key — is not in that API. It is read from the package's
    `AppxManifest.xml` in its install folder: the `<Application>` element whose `Id` matches the
    entry carries `Executable="CalculatorApp.exe"`. Reading the manifest is a pure function over
    the XML text. Entries with no `Executable` (web-hosted apps) are skipped.
  - Result per app: app key, display name, package family name, logo.
  - To load a tile's logo later, `FindPackagesForUser("", familyName)` finds the package again;
    the same lookup gives the exe's full path for the tile's tooltip (`ExePathAsync`).
  - A running packaged app found by the process scan has the same app key as its entry from
    this scan, and the packaged entry wins the merge — so it is listed once, with its logo.
- **Project change this needs**: the Windows API above is only available to a project that
  targets a specific Windows version. `OpenLogi.App.csproj` changes from `net10.0-windows` to
  `net10.0-windows10.0.19041.0` (Windows 10 2004, the oldest version whose API set includes
  everything used here), and `OpenLogi.Tests` follows since it references the app. This pulls
  in Microsoft's Windows API projection library; in the trimmed release publish it comes to
  under 1 MB (measured: two DLLs, about 0.6 MB). Nothing else in the solution changes target.

## Localization

New keys in `Strings.resx`, mirrored in `Strings.de.resx` and `Strings.zh-Hans.resx`:

| Key | English |
|---|---|
| `AppProfiles_Default` | Default |
| `AppProfiles_Add` | Add application profile |
| `AppProfiles_Edit` | Manage profiles |
| `AppProfiles_ScrollLeft` / `AppProfiles_ScrollRight` | Scroll left / Scroll right |
| `AppProfiles_SameAsDefault` | Same as Default |
| `AppProfiles_ResetToDefault` | Reset to Default |
| `AppProfiles_ResetGesturesToDefault` | Reset gestures to Default |
| `AppPicker_Title` | Add application |
| `AppPicker_Search` | Search applications |
| `AppPicker_Browse` | Browse… |
| `AppPicker_Rescan` | Rescan |
| `AppPicker_Loading` | Looking for applications… |
| `AppPicker_Empty` | No applications found |
| `AppPicker_Add` / `AppPicker_Cancel` | Add / Cancel |
| `AppPicker_Programs` | Programs (the `*.exe` filter name in Browse…) |
| `ProfilesEditor_Title` | Profiles |
| `ProfilesEditor_CopyFrom` / `ProfilesEditor_Copy` | Copy from… / Copy |
| `ProfilesEditor_Reset` | Reset to default |
| `ProfilesEditor_Delete` | Delete |
| `ProfilesEditor_Close` | Close |
| `ProfilesEditor_ResetTitle` / `…ResetBody` | Reset {0} to default? / All button and gesture settings of this profile will be replaced with those of the Default profile. |
| `ProfilesEditor_CopyTitle` / `…CopyBody` | Copy settings from {1} to {0}? / All button and gesture settings of {0} will be replaced. |
| `ProfilesEditor_DeleteTitle` / `…DeleteBody` | Delete the profile for {0}? / Its button and gesture settings will be removed. {0} will use the Default profile. |

The keys are prefixed `AppProfiles_` because `Profile_` is already the lighting profiles'.
Run the localization coverage tests from `AGENTS.md` after the change.

## Tests

- `ConfigTests` / `BindingSerializationTests`: `app_profiles` round-trip (empty profile, click
  override, swipe override, shortcut payload); `per_app_bindings` ignored; version 4 written,
  version 5 refused. The two existing `PerApp…` tests are rewritten against the new API.
- Config rules: override wins over Default; unset slot follows a later Default change;
  `SetAppOverride` with Default's value removes the entry; `PruneRedundantOverrides` after a
  Default edit; reset, copy, delete.
- `GestureButtons`: includes a button with an app-only swipe; excludes it when that swipe is
  Do Nothing, after reset/delete, and while gestures are off.
- `AgentTests`: `BindingsFor` and `GestureBindingsFor` with and without a matching app key;
  `PerAppOverrideDropsOwnerFromOsHookGestureSet` updated.
- View model (headless): selecting a profile reseeds the editors; an edit in a profile leaves
  `DeviceConfig.Bindings` untouched; `UsesDefault` flips on edit and back on re-picking
  Default's action; deleting the selected profile selects Default; profile order.
- App picker view model: apps with a profile are filtered out; the search matches the displayed
  name only (not the path or exe name); opening reuses the kept list and only Rescan asks for a
  fresh scan; browse to an existing profile's exe selects it.
- Logo margin: `ContentBounds` finds the visible rectangle, ignores faint alpha, and returns
  nothing for a fully transparent image.
- Window size: `GrowthToFit` is zero when the content fits, the missing amount when it does not,
  and capped at the screen.
- Packaged apps: manifest parsing (finds the `Executable` for an application id, handles several
  `<Application>` elements, returns nothing when there is no `Executable`); `package` round-trips
  in the config; the picker's source precedence when one app key comes from several sources.
- UWP lookup: the choice of child window is a pure function over (frame pid, child pids) so it
  can be tested without real windows — picks the first foreign pid, returns none when every
  child belongs to the frame.
- Not coverable by unit tests, needs hands on hardware: a profile for Calculator switching live,
  live per-app click and swipe dispatch,
  re-arm after an app-only swipe is added, strip overflow at real window sizes and DPI scales,
  the window growing to fit the Buttons tab.

## Limits in this version

- A packaged app added through Browse… (rather than from the list) is stored by path, so its
  tile shows whatever icon the exe carries — for a UWP app usually none, i.e. the generic shape.
- Two different programs with the same exe file name share one profile.
- A Middle/Back/Forward button that gets a swipe in any profile is diverted everywhere; like any
  gesture button today, its click then fires on release, so press-and-hold drags on it stop working.
- Profiles are per device; there is no "apply to all my mice".
- The picker's kept list can be stale: an app installed or started since the scan needs Rescan.
- The window size and position are not saved between runs.
- A window running elevated while OpenLogi is not: the foreground process may not be readable,
  and Default is used.
