// Minimal CLI entry point (a richer System.CommandLine surface is a later polish).
// Command handlers live in the Commands.*.cs partials; Scan.cs holds the shared
// enumeration entry.

// The help text: every command in the switch below, in the order and wording of the
// "CLI usage" section of README.md. Keep the three in step.
const string usage = """
    Usage: OpenLogi.Cli [command] [arguments]

    Commands (list is the default):
      list                      enumerate receivers, paired devices, and webcams
      diag                      dump HID++ feature tables per device
      hosts                     list paired hosts on multi-host devices
      kbinfo                    keyboard brightness and RGB effect inventory
      light <RRGGBB>            set device lighting to a solid color
      v10probe                  identify HID++ 1.0 devices and dump legacy registers
      camera [get | set <name> <value>] [--id <id>]   read or set webcam controls
      snapshot <out.png> [--id <id>]   save one webcam frame as PNG

    Inspection diagnostics:
      controls                  dump the reprogrammable-controls (0x1b04) table per device
      assets                    fetch each device's render image into the cache and print its path

    Lighting diagnostics:
      bright <0-100>            set backlight brightness (100 if omitted)
      effect <index> [hex ...]  apply a built-in RGB effect; kbinfo lists the indexes
      perkey [RRGGBB]           set every key to one color
      setkey <zone> [RRGGBB]    color a single key zone
      zoneprobe [start]         light 8 consecutive key zones in distinct colors
      anim [breathing | cycle] [RRGGBB]   run a breathing or color-cycle animation

    Onboard-profile diagnostics:
      kbmode <onboard | host>   switch between onboard-profile and host mode
      profiles [n]              show onboard profile info; with n, switch to profile n
      dumpprofile [sector]      hex-dump an onboard memory sector (default 1)
      crccheck [sector]         verify a sector's stored CRC (default 1)
      writeprofile [sector]     rewrite a sector unchanged to test writing (default 3)
      copyprofile <src> <dst>   copy one sector over another
      patchprofile <sector> <offset> <hex ...>   overwrite bytes inside a sector

    Receiver and raw HID++ diagnostics:
      pair [seconds]            open a Unifying/LIGHTSPEED pairing window (default 60 s)
      powerprobe                read the hidden power-modes feature (0x1830)
      powerset [mode]           experimental: set a power mode through 0x1830
      rawfeat <feature> <fn> [hex ...]   call any HID++ 2.0 feature function

    Options:
      --rx                      scan receivers only, skipping directly connected devices
      -h, --help                show this help

    Sector numbers, profile numbers, and effect indexes are decimal; zone ids, offsets,
    power modes, feature ids, function numbers, and byte values are hex.

    The diagnostic commands are development probes: most act on every connected device
    that supports them, and argument checking is minimal. writeprofile, copyprofile, and
    patchprofile rewrite the device's onboard profile memory; powerset and rawfeat send
    raw requests whose effect depends on the device.
    """;

// `--help` / `-h` anywhere in the args prints the usage and exits before any command
// runs: handlers fall back to a default when an argument doesn't parse (`bright` sets
// 100, `kbmode` switches to onboard), so a help flag must never reach them.
if (args.Contains("--help") || args.Contains("-h"))
{
    Console.WriteLine(usage);
    return 0;
}

// `--rx` anywhere in the args scopes every enumeration to receiver nodes only,
// skipping the ping timeouts of direct devices (Yeti, BLE mice) — the sweep drops
// from ~8-10 s to ~1-2 s, which matters when racing a parked keyboard's wake window.
if (args.Contains("--rx"))
{
    Scan.ReceiversOnly = true;
    args = [.. args.Where(a => a != "--rx")];
}
var command = args.Length > 0 ? args[0] : "list";

switch (command)
{
    case "list":
        await Commands.ListAsync();
        break;
    case "diag":
        await Commands.DiagAsync();
        break;
    case "controls":
        await Commands.ControlsAsync();
        break;
    case "assets":
        await Commands.AssetsAsync();
        break;
    case "light":
        await Commands.LightAsync(args.Length > 1 ? args[1] : "ffffff");
        break;
    case "hosts":
        await Commands.HostsAsync();
        break;
    case "kbinfo":
        await Commands.KbInfoAsync();
        break;
    case "bright":
        await Commands.BrightAsync(args);
        break;
    case "kbmode":
        await Commands.KbModeAsync(args.Length > 1 ? args[1] : "onboard");
        break;
    case "profiles":
        await Commands.ProfilesAsync(args);
        break;
    case "dumpprofile":
        await Commands.DumpProfileAsync(args.Length > 1 && ushort.TryParse(args[1], out var sid) ? sid : (ushort)1);
        break;
    case "crccheck":
        await Commands.CrcCheckAsync(args.Length > 1 && ushort.TryParse(args[1], out var cs) ? cs : (ushort)1);
        break;
    case "writeprofile":
        await Commands.WriteProfileRoundTripAsync(args.Length > 1 && ushort.TryParse(args[1], out var ws) ? ws : (ushort)3);
        break;
    case "copyprofile":
        await Commands.CopyProfileAsync(ushort.Parse(args[1]), ushort.Parse(args[2]));
        break;
    case "patchprofile":
        await Commands.PatchProfileAsync(ushort.Parse(args[1]), Convert.ToInt32(args[2], 16),
            args[3..].Select(h => Convert.ToByte(h, 16)).ToArray());
        break;
    case "effect":
        await Commands.EffectAsync(args);
        break;
    case "perkey":
        await Commands.PerKeyAsync(args.Length > 1 ? args[1] : "ff0000");
        break;
    case "setkey":
        await Commands.SetKeyAsync(Convert.ToByte(args[1], 16), args.Length > 2 ? args[2] : "ff0000");
        break;
    case "zoneprobe":
        await Commands.ZoneProbeAsync(args.Length > 1 ? Convert.ToByte(args[1], 16) : (byte)0);
        break;
    case "anim":
        await Commands.AnimAsync(args.Length > 1 ? args[1] : "breathing", args.Length > 2 ? args[2] : "00ff00");
        break;
    case "pair":
        await Commands.PairAsync(args.Length > 1 && byte.TryParse(args[1], out var pt) ? pt : (byte)60);
        break;
    case "powerprobe":
        await Commands.PowerProbeAsync();
        break;
    case "powerset":
        await Commands.PowerSetAsync(args.Length > 1 ? Convert.ToByte(args[1], 16) : (byte)0);
        break;
    case "v10probe":
        await Commands.V10ProbeAsync();
        break;
    case "rawfeat":
        await Commands.RawFeatureAsync(Convert.ToUInt16(args[1], 16),
            args.Length > 2 ? Convert.ToByte(args[2], 16) : (byte)0,
            args[3..].Select(h => Convert.ToByte(h, 16)).ToArray());
        break;
    case "camera":
        return await Commands.CameraAsync(args[1..]);
    case "snapshot":
        return await Commands.SnapshotAsync(args[1..]);
    default:
        Console.Error.WriteLine($"unknown command '{command}'.");
        Console.Error.WriteLine();
        Console.Error.WriteLine(usage);
        return 1;
}

return 0;
