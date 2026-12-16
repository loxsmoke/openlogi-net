# openlogi-net

[![CI](https://github.com/loxsmoke/openlogi-net/actions/workflows/ci.yml/badge.svg)](https://github.com/loxsmoke/openlogi-net/actions/workflows/ci.yml)
[![Download – Releases](https://img.shields.io/github/v/release/loxsmoke/openlogi-net?label=Download%20%E2%80%93%20Releases&logo=github)](https://github.com/loxsmoke/openlogi-net/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/loxsmoke/openlogi-net/total?label=Downloads&logo=github)](https://github.com/loxsmoke/openlogi-net/releases)

📥 **[Download the latest release](https://github.com/loxsmoke/openlogi-net/releases/latest)** — installer or portable build.

**A native, local-first alternative to Logitech Options+ for Windows.** Remap
buttons, set up hold-and-swipe mouse gestures, drive DPI and SmartShift, control
RGB lighting, switch profiles over HID++, and tune Logitech webcams — without a
Logitech account, telemetry, or the Options+ install.

This project started as a C# / .NET 10 /
[Avalonia](https://avaloniaui.net/) port of
[AprilNEA/OpenLogi](https://github.com/AprilNEA/OpenLogi), which is written in
Rust. It has since diverged into a Windows-focused app with its own HID++ stack,
UI, configuration model, diagnostics, and device-support roadmap.

<p align="center">
    <img src="images/screenshot.png" width="640" alt="OpenLogi.net device view"/>
</p>

---

## What it is

openlogi-net talks to Logitech HID++ devices — mice and keyboards — over a Logi
Bolt / Unifying / LIGHTSPEED receiver (including the Powerplay mat's embedded
receiver), or a Bluetooth-direct / wired connection, without
running Logi Options+. Everything is local: there is no account, no cloud
sync, and no telemetry.

Logitech webcams (Brio, C920, StreamCam, …) are supported too. They are
standard USB Video Class devices rather than HID++ devices, so they get their
own Camera tab.

The desktop app currently supports
<img src="https://flagcdn.com/16x12/us.png" width="16" height="12" alt="United States flag"> English US,
<img src="https://flagcdn.com/16x12/de.png" width="16" height="12" alt="Germany flag"> German, and
<img src="https://flagcdn.com/16x12/cn.png" width="16" height="12" alt="China flag"> Simplified Chinese.
Its "System" language option follows the operating system when possible, with
English US as the fallback.

It ships two binaries:

- **OpenLogi.App** — an Avalonia desktop app with an interactive device view,
  a per-button action picker, a gesture editor with per-direction actions and
  presets, DPI and SmartShift controls, RGB lighting (per-key colors and
  effects), per-application profiles, a webcam page with live preview and
  image controls, and a system-tray presence.
- **OpenLogi.Cli** — a headless command-line tool for device inventory,
  on-device HID++ diagnostics, asset prefetch, lighting/profile probes, and
  webcam controls and snapshots.

## What it does

- **Discover devices** behind Bolt / Unifying / LIGHTSPEED receivers and direct
  Bluetooth / wired connections, with per-device online state and battery level.
  Older HID++ 1.0 devices are recognized as read-only devices: known WPIDs are
  resolved through a legacy catalog (for example Marathon M705, M510,
  Performance MX, K800, Anywhere MX, M505, and M350), their battery is read from
  the old HID++ 1.0 battery registers when available, and the UI labels them as
  identity-and-battery-only until configurable settings are implemented.
- **Battery level** of each device is shown in the system tray. See
  [docs/battery_icon.md](docs/battery_icon.md).
- **Remap buttons** to a catalog of actions and custom keyboard shortcuts.
- **Mouse gestures** — hold a button and swipe up / down / left / right for four
  actions, with a plain tap as a fifth. Works with the dedicated MX gesture
  button *or* any capable button (Middle, Back, Forward, the wheel-mode button) —
  several at once — with Options+-style presets (Windows & Desktops, Media &
  Volume, Arrange Windows…) or fully custom per-direction actions. See
  [docs/MOUSE_GESTURES.md](docs/MOUSE_GESTURES.md).
- **DPI control** — read and set sensitivity, with presets.
- **SmartShift** — toggle the wheel ratchet mode and tune sensitivity.
- **Shake to locate the pointer** — wiggle the mouse back and forth and the
  pointer grows, macOS-style, up to 3× while you keep shaking, then eases
  smoothly back once you stop. Off by default; on the Pointer tab.
- **RGB lighting** — solid colors, per-key colors, brightness, and built-in
  effects on supported keyboards.
- **Onboard profiles** — read, switch, and write the device's onboard
  profile sectors; per-application profile overlays in the GUI.
- **Host switching** — list and switch between paired hosts on multi-host
  devices.
- **Webcams** — any Logitech UVC camera appears as a device tile with a live
  preview and the camera's own image controls (exposure, white balance, focus,
  zoom, brightness, contrast, …) with Auto modes, built-in Streaming / Video
  call profiles, and your own saved profiles. The preview shares the camera
  with other apps by default (Windows 11 24H2 or later); an optional exclusive
  mode unlocks resolution and frame-rate pickers. Settings are re-applied when
  the camera's page opens, since cameras forget them on power loss. See
  [docs/camera.md](docs/camera.md).

> [!NOTE]
> openlogi-net is under active development and not yet stable. Features and
> configuration may still change between releases.

> [!WARNING]
> **Dongle (receiver) support may be unreliable.** The app has not been tested
> with most Bolt / Unifying / LIGHTSPEED dongles and the devices behind them.
> A device reached through a dongle can show up as asleep moments after you
> used it, and settings or lighting may only apply while it is actively in
> use. Bluetooth and wired connections are not affected.
> Unifying receivers that Windows splits into two HID collections are handled
> as of 0.25.0.

## How it differs from the original OpenLogi

The upstream [OpenLogi](https://github.com/AprilNEA/OpenLogi) is a Rust + GPUI
application that treats **macOS and Linux** as first-class platforms and ships
Windows only as an early, untested preview. openlogi-net began as a port of that
idea, but it now intentionally follows its own Windows-first direction:

| | Original OpenLogi | openlogi-net |
|---|---|---|
| Language / UI | Rust + GPUI | C# / .NET 10 + Avalonia |
| Primary platform | macOS + Linux | **Windows** |
| HID++ transport | macOS/Linux HID stacks | Windows raw HID |
| Mouse gestures | One gesture button per device (MX gesture button, or OS-hook capture) | **Any capable button, several at once**, all over HID++, with gesture-set presets |
| Legacy devices | Outside the current Windows focus | Read-only HID++ 1.0 inventory with catalog names and battery reporting |
| Webcams | Preview takes the camera exclusively | Preview **shares the camera** by default; exclusive only on request |
| Distribution | `.dmg`, Homebrew, `.deb`/`.rpm` | Windows installer + portable zip |

Although early pieces were translated from the Rust project, openlogi-net is now
an independent codebase rather than a line-for-line port or a fork. The Windows
raw-HID transport, Avalonia UI, tray/update flow, localization system,
multi-button gesture support, pointer locator, onboard-profile
work, and HID++ 1.0 read-only inventory are implemented here around the needs of
the .NET app. Webcam support is a more recent port of the upstream camera
code, adapted to share the camera with other apps. It is **not affiliated with
Logitech or with the upstream OpenLogi project.**

## Download

Grab the latest installer or portable build from the
[**Releases page**](https://github.com/loxsmoke/openlogi-net/releases/latest).

## Install

> [!IMPORTANT]
> Quit **Logi Options+** first — the two applications fight over HID++ access,
> and only one can own a given receiver at a time. Leaving Logitech software
> running can also silently undo device-side settings this app applies.

- **Installer** — download `OpenLogi.net-<version>-setup.exe` from the latest
  release and run it. It installs to `Program Files`, adds Start-menu (and
  optional desktop) shortcuts, and registers an uninstaller.
- **Portable** — download `OpenLogi.net-<version>-win-x64-portable.zip`,
  extract it anywhere, and run `OpenLogi.App.exe`. No installation required.

Both builds are self-contained — the .NET runtime is bundled, so nothing else
needs to be installed.

### Update checks

Update checks are enabled by default. The setting can be changed in Settings.

When enabled, OpenLogi.net checks GitHub on launch/open and then every 24 hours
while the app remains running. Releases are offered only after they have been
public for at least 24 hours, so brand-new releases and hotfixes can soak before
users see them. The app only considers GitHub's `/releases/latest` response; if
a fresh hotfix supersedes an older release, the older offer is withdrawn until
the hotfix itself ages past the 24-hour gate.

When an eligible update is found, the app shows an in-window banner with Install,
Download, View on GitHub, and Dismiss actions. If the window is hidden in the
system tray when a new update offer appears, OpenLogi.net also shows a tray
notification for that version; clicking the notification restores the app.
Choosing Install runs the installer silently and restarts OpenLogi.net when it
finishes.

## CLI usage

The CLI is a single executable; run it with a subcommand:

```
OpenLogi.Cli list      # enumerate receivers, paired devices, and webcams
OpenLogi.Cli diag      # dump HID++ feature tables per device
OpenLogi.Cli hosts     # list paired hosts on multi-host devices
OpenLogi.Cli kbinfo    # keyboard brightness and RGB effect inventory
OpenLogi.Cli light <RRGGBB>   # set device lighting to a solid color
OpenLogi.Cli v10probe  # identify HID++ 1.0 devices and dump legacy registers
OpenLogi.Cli camera [get | set <name> <value>] [--id <id>]   # read or set webcam controls
OpenLogi.Cli snapshot <out.png> [--id <id>]                  # save one webcam frame as PNG
```

Run with no arguments to default to `list`, or pass `--help` or `-h` to show
command usage. Add `--rx` to scan receivers only, skipping directly connected
devices; that is much faster when the device you want is behind a receiver.

More subcommands exist for diagnostics and development:

```
# inspection
OpenLogi.Cli controls   # dump the reprogrammable-controls (0x1b04) table per device
OpenLogi.Cli assets     # fetch each device's render image into the cache and print its path

# lighting
OpenLogi.Cli bright <0-100>            # set backlight brightness (100 if omitted)
OpenLogi.Cli effect <index> [hex ...]  # apply a built-in RGB effect; kbinfo lists the indexes
OpenLogi.Cli perkey [RRGGBB]           # set every key to one color
OpenLogi.Cli setkey <zone> [RRGGBB]    # color a single key zone
OpenLogi.Cli zoneprobe [start]         # light 8 consecutive key zones in distinct colors
OpenLogi.Cli anim [breathing | cycle] [RRGGBB]   # run a breathing or color-cycle animation

# onboard profiles
OpenLogi.Cli kbmode <onboard | host>  # switch between onboard-profile and host mode
OpenLogi.Cli profiles [n]             # show onboard profile info; with n, switch to profile n
OpenLogi.Cli dumpprofile [sector]     # hex-dump an onboard memory sector (default 1)
OpenLogi.Cli crccheck [sector]        # verify a sector's stored CRC (default 1)
OpenLogi.Cli writeprofile [sector]    # rewrite a sector unchanged to test writing (default 3)
OpenLogi.Cli copyprofile <src> <dst>  # copy one sector over another
OpenLogi.Cli patchprofile <sector> <offset> <hex ...>   # overwrite bytes inside a sector

# receivers and raw HID++
OpenLogi.Cli pair [seconds]    # open a Unifying/LIGHTSPEED pairing window (default 60 s)
OpenLogi.Cli powerprobe        # read the hidden power-modes feature (0x1830)
OpenLogi.Cli powerset [mode]   # experimental: set a power mode through 0x1830
OpenLogi.Cli rawfeat <feature> <fn> [hex ...]   # call any HID++ 2.0 feature function
```

Sector numbers, profile numbers, and effect indexes are decimal; zone ids,
offsets, power modes, feature ids, function numbers, and byte values are hex.
The lighting probes (`effect`, `perkey`, `setkey`, `zoneprobe`, `anim`) hold
their result for 8 to 12 seconds per device before exiting.

These are development probes: most act on every connected device that supports
them, and argument checking is minimal. `writeprofile`, `copyprofile`, and
`patchprofile` rewrite the device's onboard profile memory, and `powerset` and
`rawfeat` send raw requests whose effect depends on the device.

## Development

Build, test, and release-build instructions live in
[docs/development.md](docs/development.md).

## License

Licensed under the [MIT License](LICENSE).

**Not affiliated with Logitech.** "Logitech", "MX Master", and "Options+" are
trademarks of Logitech International S.A.
