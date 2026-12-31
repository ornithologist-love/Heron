using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Heron.ClientFramework.AI;

internal static class TerminalShellIcon
{
    private const int Size = 32;

    public static Control Create(Bitmap? bitmap, string id)
    {
        if (bitmap != null)
            return new Image { Source = bitmap, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false };
        return new TextBlock
        {
            Text = id switch { "bash" => "$", "zsh" => "%", "git-bash" => "Git", "cmd" => "C:", _ => ">_" },
            FontSize = 10, FontWeight = FontWeight.Bold, Width = 16, TextAlignment = TextAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
        };
    }

    public static Bitmap? Load(string id, string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        // Git for Windows launches bin/bash.exe, but the branded icon belongs to the launcher.
        if (id == "git-bash")
        {
            var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, ".."));
            path = Path.Combine(root, "git-bash.exe");
            if (!File.Exists(path)) path = Path.Combine(root, "mingw64", "share", "git", "git-for-windows.ico");
        }
        if (ExtractIconExW(path, 0, out var icon, 0, 1) != 1 || icon == 0) return null;
        nint dc = 0, dib = 0, previous = 0;
        try
        {
            dc = CreateCompatibleDC(0);
            if (dc == 0) return null;
            var header = new BitmapInfoHeader { Length = 40, Width = Size, Height = -Size, Planes = 1, Bits = 32 };
            dib = CreateDIBSection(dc, ref header, 0, out var pixels, 0, 0);
            if (dib == 0 || pixels == 0) return null;
            previous = SelectObject(dc, dib);
            if (previous == 0 || previous == -1) return null;

            // Recover transparency for both alpha icons and older monochrome AND masks.
            byte[] dark = new byte[Size * Size * 4], light = new byte[dark.Length];
            Array.Fill(light, (byte)255);
            foreach (var buffer in new[] { dark, light })
            {
                Marshal.Copy(buffer, 0, pixels, buffer.Length);
                if (!DrawIconEx(dc, 0, 0, icon, Size, Size, 0, 0, 3)) return null;
                GdiFlush();
                Marshal.Copy(pixels, buffer, 0, buffer.Length);
            }
            for (var i = 0; i < dark.Length; i += 4)
                dark[i + 3] = (byte)Math.Clamp(255 - light[i] + dark[i], 0, 255);
            Marshal.Copy(dark, 0, pixels, dark.Length);
            return new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, pixels, new PixelSize(Size, Size),
                new Vector(96, 96), Size * 4);
        }
        finally
        {
            if (previous != 0 && previous != -1) SelectObject(dc, previous);
            if (dib != 0) DeleteObject(dib);
            if (dc != 0) DeleteDC(dc);
            DestroyIcon(icon);
        }
    }

    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct BitmapInfoHeader
    {
        public int Length, Width, Height;
        public ushort Planes, Bits;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconExW(string path, int index, out nint large, nint small, uint count);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(nint dc, int x, int y, nint icon, int width, int height, uint step, nint brush, uint flags);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfoHeader header, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
}
