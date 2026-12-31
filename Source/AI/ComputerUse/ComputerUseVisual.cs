using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Heron.AI.ComputerUse;

public sealed partial class ComputerUseEngine
{
    private readonly SemaphoreSlim _clickGate = new(1, 1);

    [SupportedOSPlatform("windows")]
    private async Task<JsonElement> ClickCoordinatesAsync(WindowSummary win, JsonElement args, JsonElement points, CancellationToken token)
    {
        ActionVerifier.RequireForeground(GetBool(args, "allow_foreground"), "Coordinate click");
        var hwnd = (IntPtr)win.Hwnd;
        var button = GetString(args, "mouse_button") ?? "left";
        var clicks = GetInt(args, "clicks") ?? 1;
        var modifiers = GetString(args, "modifiers");
        var rawPoints = new List<(double X, double Y)>();

        void ReadPoint(JsonElement point)
        {
            if (point.ValueKind != JsonValueKind.Object || GetDouble(point, "x") is not double x ||
                GetDouble(point, "y") is not double y)
                throw new ComputerUseException("invalid_argument", "Each click position must include numeric x and y values.");
            rawPoints.Add((x, y));
        }

        if (points.ValueKind == JsonValueKind.Undefined) ReadPoint(args);
        else
        {
            if (points.ValueKind != JsonValueKind.Array || points.GetArrayLength() is < 1 or > 12 ||
                args.EnumerateObject().Any(p => p.Name is "element_index" or "x" or "y" or "mouse_button" or "clicks" or "modifiers"))
                throw new ComputerUseException("invalid_argument", "points requires 1-12 positions and cannot be combined with single-point parameters.");
            foreach (var point in points.EnumerateArray()) ReadPoint(point);
        }

        var completed = 0;
        var clock = Stopwatch.StartNew();
        // Restore/focus before mapping coordinates so a minimized window isn't mapped at (-32000, -32000).
        win = await EnsureForegroundAsync(win, token).ConfigureAwait(false);
        var map = PointMapper(args, win);
        var targets = rawPoints.Select(p => map(p.X, p.Y)).ToList();
        foreach (var (x, y) in targets)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!Win32Native.Matches(win) || Win32Native.ForegroundWindow() != hwnd)
                    throw new ComputerUseException("window_stale", "The window or focus has changed. Take a new screenshot.");
                await Win32Native.MouseClickAsync(x, y, button, clicks, modifiers, win.IsGame ? hwnd : IntPtr.Zero, token).ConfigureAwait(false);
                completed++;
            }
            catch (ComputerUseException ex)
            {
                throw new ComputerUseException(ex.Code, ex.Message, new { completed, failed_index = completed });
            }
        }
        var last = targets[^1];
        return JsonSerializer.SerializeToElement(new
        {
            ok = true, op = "click", delivery = "foreground", verification = "unverified",
            verification_detail = "synthetic input", window = FormatWindow(win),
            meta = new { completed, screen_x = last.X, screen_y = last.Y, mouse_button = button, clicks, input_ms = clock.ElapsedMilliseconds }
        });
    }

    [SupportedOSPlatform("windows")]
    private async Task<JsonElement> CaptureResultAsync(WindowSummary win, JsonElement args, JsonElement? action, CancellationToken token)
    {
        var result = action?.EnumerateObject().ToDictionary(p => p.Name, p => (object)p.Value)
            ?? new Dictionary<string, object> { ["ok"] = true, ["op"] = "screenshot", ["delivery"] = "background", ["window"] = FormatWindow(win) };
        var stableMs = Math.Clamp(GetInt(args, "stable_ms") ?? (action.HasValue ? 400 : 0), 0, 3000);
        var timeout = Math.Clamp(GetInt(args, "timeout_ms") ?? Math.Max(2500, stableMs + 500), 1, 20000);
        var poll = Math.Clamp(GetInt(args, "poll_ms") ?? 150, 60, 500);
        var clock = Stopwatch.StartNew();
        var frames = 0;
        var stable = false;
        var since = 0L;
        byte[]? pixels = null;
        byte[]? reference = null;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!Win32Native.Matches(win))
                    throw new ComputerUseException("window_stale", "The target window has closed or changed size.");
                var frame = Win32Native.CaptureFrame((IntPtr)win.Hwnd, pixels);
                pixels = frame.Pixels;
                frames++;
                var now = clock.ElapsedMilliseconds;
                if (stableMs > 0)
                {
                    var sample = Sample(frame.Pixels, frame.Width, frame.Height);
                    if (reference == null || Changed(reference, sample))
                    {
                        reference = sample;
                        since = now;
                    }
                    else stable = now - since >= stableMs;
                }
                if (stableMs == 0 || stable || now >= timeout)
                {
                    token.ThrowIfCancellationRequested();
                    var shot = Win32Native.SaveFrame(frame, _screenshotDirectory, GetDouble(args, "scale"), GetInt(args, "max_edge") ?? 1280);
                    result["screenshot"] = FormatScreenshot(win, shot);
                    result["visual"] = new { state = stableMs == 0 ? "immediate" : stable ? "stable" : "timeout",
                        frames, elapsed_ms = clock.ElapsedMilliseconds, encode_ms = clock.ElapsedMilliseconds - now };
                    break;
                }
                await Task.Delay((int)Math.Min(poll, timeout - now), token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (action.HasValue && ex is not OperationCanceledException)
        {
            // Input was already delivered. A capture failure must not cause a second click.
            result["visual"] = new { state = "capture_failed", error = ex.Message };
        }
        return JsonSerializer.SerializeToElement(result);
    }

    private static byte[] Sample(byte[] pixels, int width, int height)
    {
        const int columns = 96, rows = 54;
        var sample = new byte[columns * rows * 3];
        var i = 0;
        for (var y = 0; y < rows; y++)
        for (var x = 0; x < columns; x++)
        {
            var offset = (((2 * y + 1) * height / (2 * rows)) * width + (2 * x + 1) * width / (2 * columns)) * 4;
            sample[i++] = pixels[offset];
            sample[i++] = pixels[offset + 1];
            sample[i++] = pixels[offset + 2];
        }
        return sample;
    }

    // Compare with the start of the quiet interval so slow fades accumulate.
    private static bool Changed(byte[] a, byte[] b)
    {
        var changes = 0;
        for (var i = 0; i < a.Length; i += 3)
            if ((Math.Abs(a[i] - b[i]) > 16 || Math.Abs(a[i + 1] - b[i + 1]) > 16 ||
                Math.Abs(a[i + 2] - b[i + 2]) > 16) && ++changes > a.Length / 300)
                return true;
        return false;
    }
}
