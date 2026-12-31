using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Heron.AI.ComputerUse;

internal sealed record ScreenshotCapture(string Path, int Width, int Height, double Scale, string Method, byte[] Png);

[SupportedOSPlatform("windows")]
internal static class Win32Native
{
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const uint SRCCOPY = 0x00CC0020;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int SW_RESTORE = 9;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x01000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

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

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int X, int Y);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr ho);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr hdcDest, int xDest, int yDest, int w, int h, IntPtr hdcSrc, int xSrc, int ySrc, uint rop);

    internal static IntPtr ForegroundWindow() => GetForegroundWindow();
    internal static bool IsValidWindow(IntPtr hwnd) => hwnd != IntPtr.Zero && IsWindow(hwnd);
    internal static bool IsMinimized(IntPtr hwnd) => IsIconic(hwnd);

    internal static UiRect GetBounds(IntPtr hwnd)
    {
        if (GetWindowRect(hwnd, out var r) && r.Right > r.Left && r.Bottom > r.Top)
            return new UiRect(r.Left, r.Top, r.Right, r.Bottom);
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out var dwm, Marshal.SizeOf<RECT>()) == 0 &&
            dwm.Right > dwm.Left && dwm.Bottom > dwm.Top)
            return new UiRect(dwm.Left, dwm.Top, dwm.Right, dwm.Bottom);
        return new UiRect(0, 0, 0, 0);
    }

    internal static IReadOnlyList<WindowSummary> ListWindows(string? processFilter = null, string? titleFilter = null,
        int? pidFilter = null, bool includeUntitled = false)
    {
        using var current = Process.GetCurrentProcess();
        var currentSession = current.SessionId;
        var fg = GetForegroundWindow();
        var results = new List<WindowSummary>();
        var titleBuf = new StringBuilder(256);
        var classBuf = new StringBuilder(128);
        var procNames = new Dictionary<int, (string Name, int SessionId)>();

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid <= 0) return true;
            if (pidFilter.HasValue && pid != pidFilter.Value) return true;

            if (!procNames.TryGetValue(pid, out var pinfo))
            {
                try
                {
                    using var p = Process.GetProcessById(pid);
                    pinfo = (p.ProcessName, p.SessionId);
                }
                catch { pinfo = ("", -1); }
                procNames[pid] = pinfo;
            }
            if (pinfo.SessionId != currentSession) return true;

            titleBuf.Clear();
            GetWindowText(hwnd, titleBuf, titleBuf.Capacity);
            var title = titleBuf.ToString().Trim();
            classBuf.Clear();
            GetClassName(hwnd, classBuf, classBuf.Capacity);
            var cls = classBuf.ToString();

            // Class names are only hints for automatic selection. Any engine can opt in by selector.
            var isGame = cls is "UnrealWindow" or "UnityWndClass" or "Valve001";
            if (title.Length == 0 && !isGame && !includeUntitled) return true;
            var bounds = GetBounds(hwnd);
            var minimized = IsIconic(hwnd);
            if (!minimized && (bounds.Width < 20 || bounds.Height < 20)) return true;

            if (!string.IsNullOrWhiteSpace(processFilter) &&
                !pinfo.Name.Contains(processFilter, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrWhiteSpace(titleFilter) &&
                !title.Contains(titleFilter, StringComparison.OrdinalIgnoreCase))
                return true;

            var dpi = (int)GetDpiForWindow(hwnd);
            if (dpi <= 0) dpi = 96;

            results.Add(new WindowSummary(
                hwnd.ToInt64(), pid, pinfo.Name, title, cls, bounds, dpi, minimized, hwnd == fg, isGame));
            return true;
        }, IntPtr.Zero);

        return results;
    }

    internal static async Task<bool> FocusWindowAsync(IntPtr hwnd, CancellationToken token, int? expectedPid = null)
    {
        if (!IsValidWindow(hwnd)) return false;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (!IsValidWindow(hwnd) || (expectedPid.HasValue &&
                (GetWindowThreadProcessId(hwnd, out var owner) == 0 || owner != expectedPid.Value))) return false;
            if (IsIconic(hwnd)) ShowWindowAsync(hwnd, SW_RESTORE);
            else if (GetForegroundWindow() == hwnd) return true;
            else if (attempt < 3) SetForegroundWindow(hwnd);
            await Task.Delay(80, token).ConfigureAwait(false);
        }
        return GetForegroundWindow() == hwnd;
    }

    internal static ScreenshotCapture CaptureWindowPng(IntPtr hwnd, string outputDirectory, double? scale = null, int? maxEdge = 1280)
    {
        return SaveFrame(CaptureFrame(hwnd), outputDirectory, scale, maxEdge);
    }

    internal static ScreenshotCapture SaveFrame((byte[] Pixels, int Width, int Height, string Method) frame,
        string outputDirectory, double? scale, int? maxEdge)
    {
        var (raw, width, height, method) = frame;
        var (scaled, outW, outH, actualScale) = PngEncoder.DownscaleBgra32(raw, width, height, scale, maxEdge);
        var png = PngEncoder.EncodeBgra32(scaled, outW, outH);

        Directory.CreateDirectory(outputDirectory);
        PruneOldScreenshots(outputDirectory, keepCount: 30);
        var file = Path.Combine(outputDirectory, $"cu-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}.png");
        File.WriteAllBytes(file, png);
        return new ScreenshotCapture(file, outW, outH, Math.Round(actualScale, 4), method, png);
    }

    internal static bool Matches(WindowSummary window) =>
        GetWindowThreadProcessId((IntPtr)window.Hwnd, out var pid) != 0 && pid == window.Pid &&
        GetBounds((IntPtr)window.Hwnd) == window.Bounds;

    internal static (byte[] Pixels, int Width, int Height, string Method) CaptureFrame(IntPtr hwnd, byte[]? buffer = null)
    {
        if (!IsValidWindow(hwnd))
            throw new ComputerUseException("window_stale", "The target window is closed or invalid.");
        if (IsIconic(hwnd))
            throw new ComputerUseException("screenshot_failed", "Cannot capture the target window because it is minimized.");

        var bounds = GetBounds(hwnd);
        if (bounds.IsEmpty)
            throw new ComputerUseException("screenshot_failed", "Target window dimensions are missing.");

        var width = bounds.Width;
        var height = bounds.Height;
        var screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
            throw new ComputerUseException("screenshot_failed", "Failed to obtain the desktop device context.");

        var memDc = IntPtr.Zero;
        var dib = IntPtr.Zero;
        var oldObj = IntPtr.Zero;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0 // BI_RGB
                }
            };
            dib = CreateDIBSection(memDc, ref bmi, 0, out var bitsPtr, IntPtr.Zero, 0);
            if (dib == IntPtr.Zero || bitsPtr == IntPtr.Zero)
                throw new ComputerUseException("screenshot_failed", "Failed to allocate the screenshot buffer.");

            oldObj = SelectObject(memDc, dib);
            var method = "print_window";
            var ok = PrintWindow(hwnd, memDc, PW_RENDERFULLCONTENT);
            var size = checked(width * height * 4);
            var raw = buffer?.Length == size ? buffer : new byte[size];
            if (ok) Marshal.Copy(bitsPtr, raw, 0, raw.Length);

            if (!ok || IsMostlyBlank(raw))
            {
                if (!BitBlt(memDc, 0, 0, width, height, screenDc, bounds.Left, bounds.Top, SRCCOPY))
                    throw new ComputerUseException("screenshot_failed", "Failed to read the screen region.");
                Marshal.Copy(bitsPtr, raw, 0, raw.Length);
                method = "screen_fallback";
            }

            return (raw, width, height, method);
        }
        finally
        {
            if (oldObj != IntPtr.Zero && memDc != IntPtr.Zero) SelectObject(memDc, oldObj);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    internal static void MouseClick(int screenX, int screenY, string button = "left", int clicks = 1, string? modifiers = null, IntPtr gameWindow = default) =>
        MouseClickAsync(screenX, screenY, button, clicks, modifiers, gameWindow, CancellationToken.None).GetAwaiter().GetResult();

    internal static async Task MouseClickAsync(int screenX, int screenY, string button = "left", int clicks = 1, string? modifiers = null, IntPtr gameWindow = default, CancellationToken token = default)
    {
        var saved = GetCursorPos(out var prev);
        var mods = ShortcutGuard.ParseModifiers(modifiers);
        try
        {
            var inputs = new List<INPUT>();
            AddModifiers(inputs, mods, down: true);
            MoveTo(inputs, screenX, screenY);

            var (downFlag, upFlag) = button.ToLowerInvariant() switch
            {
                "right" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
                "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
                _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP)
            };

            var count = Math.Clamp(clicks, 1, 3);
            if (gameWindow != IntPtr.Zero)
            {
                // Frame-polled windows need distinct move, press and release frames.
                var move = new List<INPUT>();
                MoveTo(move, screenX, screenY);
                DispatchInputs(move);
                await Task.Delay(120, token).ConfigureAwait(false);
                for (var i = 0; i < count; i++)
                {
                    if (GetForegroundWindow() != gameWindow || !GetCursorPos(out var cursor) ||
                        Math.Abs(cursor.X - screenX) > 1 || Math.Abs(cursor.Y - screenY) > 1)
                        throw new ComputerUseException("window_stale", "Window focus or mouse position has changed. Take a new screenshot.");
                    var down = new List<INPUT>();
                    AddModifiers(down, mods, down: true);
                    down.Add(MouseEvent(downFlag));
                    var up = new List<INPUT> { MouseEvent(upFlag) };
                    AddModifiers(up, mods, down: false);
                    try
                    {
                        DispatchInputs(down);
                        await Task.Delay(90, token).ConfigureAwait(false);
                    }
                    finally { DispatchInputs(up); }
                    await Task.Delay(100, token).ConfigureAwait(false);
                }
                return;
            }
            for (var i = 0; i < count; i++)
            {
                inputs.Add(MouseEvent(downFlag));
                inputs.Add(MouseEvent(upFlag));
            }
            AddModifiers(inputs, mods, down: false);
            DispatchInputs(inputs);
        }
        finally
        {
            if (saved) SetCursorPos(prev.X, prev.Y);
        }
    }

    internal static void MouseDrag(int fromX, int fromY, int toX, int toY)
    {
        var saved = GetCursorPos(out var prev);
        try
        {
            var start = new List<INPUT>();
            MoveTo(start, fromX, fromY);
            start.Add(MouseEvent(MOUSEEVENTF_LEFTDOWN));
            DispatchInputs(start);
            Thread.Sleep(40);

            const int steps = 8;
            for (var i = 1; i <= steps; i++)
            {
                var ix = fromX + (toX - fromX) * i / steps;
                var iy = fromY + (toY - fromY) * i / steps;
                var move = new List<INPUT>();
                MoveTo(move, ix, iy);
                DispatchInputs(move);
                Thread.Sleep(12);
            }

            var end = new List<INPUT>();
            MoveTo(end, toX, toY);
            end.Add(MouseEvent(MOUSEEVENTF_LEFTUP));
            DispatchInputs(end);
        }
        finally
        {
            if (saved) SetCursorPos(prev.X, prev.Y);
        }
    }

    internal static void MouseWheel(int screenX, int screenY, string direction, double pages = 1.0)
    {
        var saved = GetCursorPos(out var prev);
        try
        {
            var inputs = new List<INPUT>();
            MoveTo(inputs, screenX, screenY);
            var notches = (int)Math.Round(Math.Clamp(pages, 0.25, 10.0) * 3 * 120);
            var (flag, delta) = direction.ToLowerInvariant() switch
            {
                "up" => (MOUSEEVENTF_WHEEL, notches),
                "down" => (MOUSEEVENTF_WHEEL, -notches),
                "right" => (MOUSEEVENTF_HWHEEL, notches),
                "left" => (MOUSEEVENTF_HWHEEL, -notches),
                _ => throw new ComputerUseException("invalid_argument", $"Unsupported scroll direction: {direction}")
            };
            inputs.Add(new INPUT
            {
                type = INPUT_MOUSE,
                U = new InputUnion { mi = new MOUSEINPUT { dwFlags = flag, mouseData = unchecked((uint)delta) } }
            });
            DispatchInputs(inputs);
        }
        finally
        {
            if (saved) SetCursorPos(prev.X, prev.Y);
        }
    }

    internal static void SendKeyChord(string? modifiers, string key)
    {
        var mods = ShortcutGuard.ParseModifiers(modifiers);
        var vk = ResolveVirtualKey(key);
        var inputs = new List<INPUT>();
        AddModifiers(inputs, mods, down: true);
        inputs.Add(KeyEvent(vk, down: true));
        inputs.Add(KeyEvent(vk, down: false));
        AddModifiers(inputs, mods, down: false);
        DispatchInputs(inputs);
    }

    internal static void TypeUnicodeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (var ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                inputs.Add(KeyEvent(0x0D, down: true));
                inputs.Add(KeyEvent(0x0D, down: false));
                continue;
            }
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE } }
            });
            inputs.Add(new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } }
            });
        }
        DispatchInputs(inputs);
    }

    private static void MoveTo(List<INPUT> inputs, int screenX, int screenY)
    {
        var vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        var vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        var vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        var vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        var nx = (int)Math.Round((screenX - vx + 0.5) * 65536.0 / vw);
        var ny = (int)Math.Round((screenY - vy + 0.5) * 65536.0 / vh);
        inputs.Add(new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = nx,
                    dy = ny,
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
                }
            }
        });
    }

    private static INPUT MouseEvent(uint flags) => new()
    {
        type = INPUT_MOUSE,
        U = new InputUnion { mi = new MOUSEINPUT { dwFlags = flags } }
    };

    private static INPUT KeyEvent(ushort vk, bool down)
    {
        var flags = down ? 0u : KEYEVENTF_KEYUP;
        if (vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x2E or 0x5B or 0x5C)
            flags |= KEYEVENTF_EXTENDEDKEY;
        return new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = flags } }
        };
    }

    private static void AddModifiers(List<INPUT> inputs, (bool Ctrl, bool Alt, bool Shift, bool Win) mods, bool down)
    {
        if (down)
        {
            if (mods.Ctrl) inputs.Add(KeyEvent(0x11, true));
            if (mods.Alt) inputs.Add(KeyEvent(0x12, true));
            if (mods.Shift) inputs.Add(KeyEvent(0x10, true));
            if (mods.Win) inputs.Add(KeyEvent(0x5B, true));
        }
        else
        {
            if (mods.Win) inputs.Add(KeyEvent(0x5B, false));
            if (mods.Shift) inputs.Add(KeyEvent(0x10, false));
            if (mods.Alt) inputs.Add(KeyEvent(0x12, false));
            if (mods.Ctrl) inputs.Add(KeyEvent(0x11, false));
        }
    }

    private static void DispatchInputs(List<INPUT> inputs)
    {
        if (inputs.Count == 0) return;
        var arr = inputs.ToArray();
        if (SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>()) != arr.Length)
            throw new ComputerUseException("input_failed", "Windows did not accept all input events.");
    }

    internal static ushort ResolveVirtualKey(string key)
    {
        var norm = ShortcutGuard.NormalizeKeyName(key);
        if (norm.Length == 1)
        {
            var ch = norm[0];
            if (ch is >= 'A' and <= 'Z') return ch;
            if (ch is >= '0' and <= '9') return ch;
        }
        return norm switch
        {
            "RETURN" => 0x0D,
            "TAB" => 0x09,
            "ESCAPE" => 0x1B,
            "SPACE" => 0x20,
            "BACKSPACE" => 0x08,
            "DELETE" => 0x2E,
            "INSERT" => 0x2D,
            "HOME" => 0x24,
            "END" => 0x23,
            "PAGEUP" or "PGUP" => 0x21,
            "PAGEDOWN" or "PGDN" => 0x22,
            "LEFT" or "ARROWLEFT" => 0x25,
            "UP" or "ARROWUP" => 0x26,
            "RIGHT" or "ARROWRIGHT" => 0x27,
            "DOWN" or "ARROWDOWN" => 0x28,
            "F1" => 0x70, "F2" => 0x71, "F3" => 0x72, "F4" => 0x73,
            "F5" => 0x74, "F6" => 0x75, "F7" => 0x76, "F8" => 0x77,
            "F9" => 0x78, "F10" => 0x79, "F11" => 0x7A, "F12" => 0x7B,
            _ => throw new ComputerUseException("invalid_argument", $"Unsupported key name: {key}")
        };
    }

    private static bool IsMostlyBlank(byte[] bgra)
    {
        if (bgra.Length < 400) return true;
        var step = Math.Max(4, (bgra.Length / 4 / 200) * 4);
        var b0 = bgra[0];
        var g0 = bgra[1];
        var r0 = bgra[2];
        var nonZero = 0;
        var varied = 0;
        for (var i = 0; i + 3 < bgra.Length; i += step)
        {
            if ((bgra[i] | bgra[i + 1] | bgra[i + 2]) != 0) nonZero++;
            if (Math.Abs(bgra[i] - b0) > 4 || Math.Abs(bgra[i + 1] - g0) > 4 || Math.Abs(bgra[i + 2] - r0) > 4) varied++;
        }
        return nonZero == 0 || varied < 2;
    }

    private static void PruneOldScreenshots(string dir, int keepCount)
    {
        try
        {
            var files = new DirectoryInfo(dir).GetFiles("cu-*.png").OrderByDescending(f => f.LastWriteTimeUtc).Skip(keepCount);
            foreach (var f in files)
                try { f.Delete(); } catch { }
        }
        catch { }
    }
}
