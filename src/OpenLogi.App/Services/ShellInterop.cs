using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace OpenLogi.App.Services;

// Shell plumbing for the application-profile picker: resolving Start-menu
// shortcuts to their target exe, and pulling a program's icon out as a bitmap.
// Source-generated COM, like the camera's — built-in COM is off in the trimmed
// release build.

[GeneratedComInterface]
[Guid("000214F9-0000-0000-C000-000000000046")]
internal partial interface IShellLinkW
{
    // Only the first vtable slot is used.
    [PreserveSig] int GetPath(nint file, int cch, nint findData, uint flags);
}

[GeneratedComInterface]
[Guid("0000010b-0000-0000-C000-000000000046")]
internal partial interface IPersistFile
{
    [PreserveSig] int GetClassID(out Guid classId);
    [PreserveSig] int IsDirty();
    [PreserveSig] int Load([MarshalAs(UnmanagedType.LPWStr)] string fileName, uint mode);
}

internal static partial class ShellInterop
{
    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid IidShellLink = new("000214F9-0000-0000-C000-000000000046");
    private static readonly StrategyBasedComWrappers Wrappers = new();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint obj);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PrivateExtractIconsW(string fileName, int iconIndex, int cx, int cy,
        [Out] nint[] icons, [Out] uint[] iconIds, uint count, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DrawIconEx(nint dc, int x, int y, nint icon, int cx, int cy, uint step, nint brush, uint flags);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleDC(nint dc);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateDIBSection(nint dc, in BITMAPINFOHEADER info, uint usage, out nint bits, nint section, uint offset);

    [LibraryImport("gdi32.dll")]
    private static partial nint SelectObject(nint dc, nint obj);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint obj);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(nint dc);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    private const uint ClsctxInprocServer = 1;
    private const uint DiMask = 0x1, DiNormal = 0x3;

    /// <summary>
    /// The file a <c>.lnk</c> shortcut points at, or <c>null</c> when it has none
    /// (an installer-advertised shortcut) or cannot be read. Call on an STA thread.
    /// </summary>
    public static string? ShortcutTarget(string lnkPath)
    {
        if (CoCreateInstance(ClsidShellLink, 0, ClsctxInprocServer, IidShellLink, out var pointer) < 0 || pointer == 0)
            return null;
        object? wrapper = null;
        try
        {
            wrapper = Wrappers.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.UniqueInstance);
            if (wrapper is not IPersistFile file || file.Load(lnkPath, 0) < 0)
                return null;
            const int capacity = 1024;
            var buffer = Marshal.AllocCoTaskMem(capacity * sizeof(char));
            try
            {
                Marshal.WriteInt16(buffer, 0);
                if (((IShellLinkW)wrapper).GetPath(buffer, capacity, 0, 0) != 0)
                    return null;
                var path = Marshal.PtrToStringUni(buffer);
                return string.IsNullOrWhiteSpace(path) ? null : path;
            }
            finally { Marshal.FreeCoTaskMem(buffer); }
        }
        catch { return null; }
        finally
        {
            Marshal.Release(pointer);
            if (wrapper is ComObject c) c.FinalRelease();
        }
    }

    /// <summary>
    /// The program's own icon at <paramref name="size"/> pixels, or <c>null</c> when
    /// the file is missing or carries no icon.
    /// </summary>
    public static unsafe Bitmap? ExeIcon(string exePath, int size)
    {
        if (!File.Exists(exePath)) return null;
        var icons = new nint[1];
        var ids = new uint[1];
        if (PrivateExtractIconsW(exePath, 0, size, size, icons, ids, 1, 0) is 0 or uint.MaxValue || icons[0] == 0)
            return null;
        var icon = icons[0];
        try
        {
            var color = Render(icon, size, DiNormal);
            if (color is null) return null;
            // An icon without an alpha channel renders with alpha 0 everywhere; its
            // shape is in the mask instead (black = opaque).
            var hasAlpha = false;
            for (var i = 3; i < color.Length; i += 4)
                if (color[i] != 0) { hasAlpha = true; break; }
            if (!hasAlpha)
            {
                var mask = Render(icon, size, DiMask);
                for (var i = 0; i < color.Length; i += 4)
                {
                    var opaque = mask is null || mask[i] == 0;
                    color[i + 3] = opaque ? (byte)255 : (byte)0;
                    if (!opaque) color[i] = color[i + 1] = color[i + 2] = 0;
                }
            }

            var bitmap = new WriteableBitmap(new PixelSize(size, size), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            using (var frame = bitmap.Lock())
                for (var y = 0; y < size; y++)
                    Marshal.Copy(color, y * size * 4, frame.Address + y * frame.RowBytes, size * 4);
            return bitmap;
        }
        catch { return null; }
        finally { DestroyIcon(icon); }
    }

    /// <summary>Draw <paramref name="icon"/> into a top-down 32-bit buffer (BGRA, premultiplied).</summary>
    private static byte[]? Render(nint icon, int size, uint flags)
    {
        var dc = CreateCompatibleDC(0);
        if (dc == 0) return null;
        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = size,
            biHeight = -size, // top-down
            biPlanes = 1,
            biBitCount = 32,
        };
        var dib = CreateDIBSection(dc, header, 0, out var bits, 0, 0);
        if (dib == 0 || bits == 0)
        {
            DeleteDC(dc);
            return null;
        }
        var previous = SelectObject(dc, dib);
        try
        {
            if (!DrawIconEx(dc, 0, 0, icon, size, size, 0, 0, flags)) return null;
            var pixels = new byte[size * size * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return pixels;
        }
        finally
        {
            SelectObject(dc, previous);
            DeleteObject(dib);
            DeleteDC(dc);
        }
    }
}
