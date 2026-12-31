using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;

namespace Heron.AI.ComputerUse;

public sealed partial class ComputerUseEngine : IDisposable
{
    private sealed record ImageSize(int Pid, int Width, int Height);

    private sealed class WindowSessionState
    {
        public IReadOnlyList<UiNode>? PreviousNodes { get; set; }
        public volatile ImageSize? Screenshot;
        public UIASnapshot? LiveSnapshot { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<long, WindowSessionState> _sessions = new();
    private readonly string _screenshotDirectory;
    private UIAWorker? _uia;
    private bool _disposed;

    public ComputerUseEngine(string? screenshotDirectory = null)
    {
        _screenshotDirectory = string.IsNullOrWhiteSpace(screenshotDirectory)
            ? Path.Combine(Path.GetTempPath(), "Heron", "computer-use-screenshots")
            : screenshotDirectory;
    }

    public async Task<JsonElement> InvokeAsync(string workspace, JsonElement args, CancellationToken token)
    {
        try
        {
            if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("op", out var opProp))
                throw new ComputerUseException("invalid_argument", "Missing required parameter op.");

            var op = opProp.GetString()?.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(op))
                throw new ComputerUseException("invalid_argument", "Parameter op cannot be empty.");

            if (op == "capabilities")
                return HandleCapabilities();

            if (!OperatingSystem.IsWindows())
                throw new ComputerUseException("platform_unsupported", "Computer Use native desktop control supports Windows only.");

            return op switch
            {
                "list_windows" => HandleListWindows(args),
                "focus" => await HandleFocusAsync(args, token).ConfigureAwait(false),
                "get_state" => await HandleGetStateAsync(args, token).ConfigureAwait(false),
                "screenshot" => await CaptureResultAsync(ResolveWindow(args), args, null, token).ConfigureAwait(false),
                "wait" => await HandleWaitAsync(args, token).ConfigureAwait(false),
                "click" => await HandleClickAsync(args, token).ConfigureAwait(false),
                "secondary_action" => await HandleSecondaryActionAsync(args, token).ConfigureAwait(false),
                "set_value" => await HandleSetValueAsync(args, token).ConfigureAwait(false),
                "type_text" => await HandleTypeTextAsync(args, token).ConfigureAwait(false),
                "press_key" or "hotkey" => await HandleKeyChordAsync(op, args, token).ConfigureAwait(false),
                "scroll" => await HandleScrollAsync(args, token).ConfigureAwait(false),
                "drag" => await HandleDragAsync(args, token).ConfigureAwait(false),
                _ => throw new ComputerUseException("invalid_argument", $"Unsupported operation op={op}.")
            };
        }
        catch (ComputerUseException ex)
        {
            return JsonSerializer.SerializeToElement(new
            {
                ok = false,
                error = new { code = ex.Code, message = ex.Message, details = ex.Details }
            });
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return JsonSerializer.SerializeToElement(new
            {
                ok = false,
                error = new { code = "internal_error", message = ex.Message }
            });
        }
    }

    private static JsonElement HandleCapabilities()
    {
        return JsonSerializer.SerializeToElement(new
        {
            ok = true,
            op = "capabilities",
            platform = OperatingSystem.IsWindows() ? "windows" : Environment.OSVersion.Platform.ToString(),
            engine = "heron-native-uia-win32",
            background_first = true,
            visual_click = new { points_limit = 12, game_screenshot = true, stable_ms = 400 },
            foreground_gate_param = "allow_foreground",
            supported_ops = new[]
            {
                "capabilities", "list_windows", "focus", "get_state", "screenshot", "wait",
                "click", "secondary_action", "set_value", "type_text", "press_key", "hotkey", "scroll", "drag"
            },
            blocked_system_shortcuts = new[] { "Alt+F4", "Win+L", "Win+R", "Win+X", "Win+D", "Ctrl+Alt+Delete", "Ctrl+Shift+Esc", "Alt+Tab" }
        });
    }

    [SupportedOSPlatform("windows")]
    private static JsonElement HandleListWindows(JsonElement args)
    {
        var process = GetString(args, "process");
        var title = GetString(args, "title");
        var pid = GetInt(args, "pid");
        var windows = Win32Native.ListWindows(process, title, pid, includeUntitled: GetBool(args, "game"));
        return JsonSerializer.SerializeToElement(new
        {
            ok = true,
            op = "list_windows",
            count = windows.Count,
            windows = windows.Select(FormatWindow).ToArray()
        });
    }

    [SupportedOSPlatform("windows")]
    private async Task<JsonElement> HandleFocusAsync(JsonElement args, CancellationToken token)
    {
        var win = ResolveWindow(args, defaultGame: !HasWindowSelector(args));
        var focused = await Win32Native.FocusWindowAsync(new IntPtr(win.Hwnd), token, win.Pid).ConfigureAwait(false);
        if (!focused) throw new ComputerUseException("focus_failed", "Windows did not bring the target window to the foreground.", FormatWindow(win));
        return JsonSerializer.SerializeToElement(new
        {
            ok = focused,
            op = "focus",
            mode = win.IsGame ? "game" : "window",
            pid = win.Pid,
            foreground = focused,
            window = FormatWindow(win with { IsForeground = focused, IsMinimized = false })
        });
    }

    [SupportedOSPlatform("windows")]
    private async Task<JsonElement> HandleGetStateAsync(JsonElement args, CancellationToken token)
    {
        var win = ResolveWindow(args);
        var hwnd = new IntPtr(win.Hwnd);
        var query = GetString(args, "query");
        var elementIndex = GetInt(args, "element_index");
        var maxElements = Math.Clamp(GetInt(args, "max_elements") ?? 200, 1, 1000);
        var maxDepth = Math.Clamp(GetInt(args, "max_depth") ?? 14, 1, 24);
        var fullTree = GetBool(args, "full_tree");
        var includeScreenshot = GetBool(args, "screenshot");
        var scale = GetDouble(args, "scale");
        var maxEdge = GetInt(args, "max_edge") ?? 1280;

        var session = GetSession(win.Hwnd);
        IUIAutomationElement? subtreeRoot = null;
        if (elementIndex.HasValue)
            subtreeRoot = RequireCachedElement(session, elementIndex.Value);

        var uia = EnsureUIA();
        var snapshot = await uia.CaptureSnapshotAsync(hwnd, subtreeRoot, maxElements, maxDepth, token).ConfigureAwait(false);

        IReadOnlyList<UiNode>? previous = null;
        var isFullWindowScan = !elementIndex.HasValue && string.IsNullOrWhiteSpace(query);
        lock (_gate)
        {
            if (isFullWindowScan)
                previous = session.PreviousNodes;
            session.LiveSnapshot = snapshot;
            if (isFullWindowScan)
                session.PreviousNodes = snapshot.Nodes;
        }

        var tree = AccessibilityTreeFormatter.Format(
            snapshot.Nodes,
            win.Bounds,
            previousNodes: previous,
            query: query,
            maxElements: maxElements,
            fullTree: fullTree || !isFullWindowScan,
            truncatedBySnapshot: snapshot.Truncated);

        object? shotObj = null;
        if (includeScreenshot)
        {
            var shot = Win32Native.CaptureWindowPng(hwnd, _screenshotDirectory, scale, maxEdge);
            shotObj = FormatScreenshot(win, shot);
        }

        return JsonSerializer.SerializeToElement(new
        {
            ok = true,
            op = "get_state",
            delivery = "background",
            window = FormatWindow(win),
            tree = FormatTree(tree),
            screenshot = shotObj
        });
    }

    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("windows")]
    private async Task<JsonElement> HandleWaitAsync(JsonElement args, CancellationToken token)
    {
        var timeoutMs = Math.Clamp(GetInt(args, "timeout_ms") ?? 10000, 100, 120000);
        var pollMs = Math.Clamp(GetInt(args, "poll_ms") ?? 150, 50, 1000);
        var text = GetString(args, "text");
        var textGone = GetString(args, "text_gone");
        var waitEnabled = GetBool(args, "enabled");
        var elementIndex = GetInt(args, "element_index");
        var windowTitle = GetString(args, "window_title");
        var processFilter = GetString(args, "process");

        if (string.IsNullOrWhiteSpace(windowTitle) && string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(textGone) && !waitEnabled)
            throw new ComputerUseException("invalid_argument", "wait requires at least one condition: window_title, text, text_gone, or enabled.");

        var sw = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();

            if (!string.IsNullOrWhiteSpace(windowTitle) && string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(textGone) && !waitEnabled)
            {
                var matches = Win32Native.ListWindows(processFilter, windowTitle, GetInt(args, "pid"));
                if (matches.Count > 0)
                {
                    return JsonSerializer.SerializeToElement(new
                    {
                        ok = true,
                        op = "wait",
                        matched = true,
                        elapsed_ms = sw.ElapsedMilliseconds,
                        window = FormatWindow(matches[0])
                    });
                }
            }
            else
            {
                WindowSummary? win = null;
                try { win = ResolveWindow(args); }
                catch (ComputerUseException ex) when (ex.Code == "window_not_found") { }

                if (win is not null)
                {
                    var uia = EnsureUIA();
                    var snap = await uia.CaptureSnapshotAsync(new IntPtr(win.Hwnd), null, 300, 14, token).ConfigureAwait(false);
                    var formatted = AccessibilityTreeFormatter.Format(snap.Nodes, win.Bounds, fullTree: true, truncatedBySnapshot: snap.Truncated);
                    var matched = true;

                    if (!string.IsNullOrWhiteSpace(text))
                        matched &= formatted.TreeText.Contains(text, StringComparison.OrdinalIgnoreCase);
                    if (!string.IsNullOrWhiteSpace(textGone))
                        matched &= !formatted.TreeText.Contains(textGone, StringComparison.OrdinalIgnoreCase);
                    if (waitEnabled)
                    {
                        if (!elementIndex.HasValue)
                            throw new ComputerUseException("invalid_argument", "enabled=true requires element_index.");
                        var target = snap.Nodes.FirstOrDefault(n => n.Index == elementIndex.Value);
                        matched &= target is not null && target.IsEnabled;
                    }

                    if (matched)
                    {
                        var session = GetSession(win.Hwnd);
                        lock (_gate)
                        {
                            session.LiveSnapshot = snap;
                            session.PreviousNodes = snap.Nodes;
                        }
                        return JsonSerializer.SerializeToElement(new
                        {
                            ok = true,
                            op = "wait",
                            matched = true,
                            elapsed_ms = sw.ElapsedMilliseconds,
                            window = FormatWindow(win),
                            tree = FormatTree(formatted)
                        });
                    }
                }
            }

            if (sw.ElapsedMilliseconds >= timeoutMs)
                throw new ComputerUseException("wait_timeout", $"Timed out waiting for the condition ({timeoutMs} ms).");

            await Task.Delay(pollMs, token).ConfigureAwait(false);
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task<JsonElement> HandleClickAsync(JsonElement args, CancellationToken token)
    {
        if (!await _clickGate.WaitAsync(0, token).ConfigureAwait(false))
            throw new ComputerUseException("click_busy", "Another click is still in progress. Wait for its screenshot.");
        try { return await ExecuteClickAsync(args, token).ConfigureAwait(false); }
        finally { _clickGate.Release(); }
    }

    [SupportedOSPlatform("windows")]
    private async Task<JsonElement> ExecuteClickAsync(JsonElement args, CancellationToken token)
    {
        var win = ResolveWindow(args);
        var batch = args.TryGetProperty("points", out var points);
        var visual = batch || (win.IsGame && !args.TryGetProperty("element_index", out _));
        var capture = args.TryGetProperty("screenshot", out _) ? GetBool(args, "screenshot") : visual;
        var result = visual || (capture && !args.TryGetProperty("element_index", out _))
            ? await ClickCoordinatesAsync(win, args, batch ? points : default, token).ConfigureAwait(false)
            : await ClickWithTreeAsync(win, args, token).ConfigureAwait(false);
        if (!capture || !result.GetProperty("ok").GetBoolean()) return result;
        return await CaptureResultAsync(win, args, result, token).ConfigureAwait(false);
    }

    [SupportedOSPlatform("windows")]
    private async Task<JsonElement> ClickWithTreeAsync(WindowSummary win, JsonElement args, CancellationToken token)
    {
        var hwnd = new IntPtr(win.Hwnd);
        var allowForeground = GetBool(args, "allow_foreground");
        var elementIndex = GetInt(args, "element_index");
        var x = GetDouble(args, "x");
        var y = GetDouble(args, "y");
        var mouseButton = GetString(args, "mouse_button") ?? "left";
        var clicks = GetInt(args, "clicks") ?? 1;
        var modifiers = GetString(args, "modifiers");

        var session = GetSession(win.Hwnd);
        var beforeSig = GetCurrentSignature(session);

        // Background semantic click first when element_index is provided and no special mouse chord is requested.
        var wantsSyntheticMouse = !mouseButton.Equals("left", StringComparison.OrdinalIgnoreCase) || clicks > 1 || !string.IsNullOrWhiteSpace(modifiers);
        if (elementIndex.HasValue && !wantsSyntheticMouse)
        {
            var el = RequireCachedElement(session, elementIndex.Value);
            var uia = EnsureUIA();
            try
            {
                var pattern = await uia.ClickElementAsync(el, token).ConfigureAwait(false);
                var (tree, afterSig) = await RefreshAfterActionAsync(win, session, token).ConfigureAwait(false);
                var (status, detail) = ActionVerifier.VerifyTreeChange(beforeSig, afterSig, isSyntheticInput: false);
                return BuildActionResult("click", "background", status, detail, win, tree, new { element_index = elementIndex.Value, pattern });
            }
            catch (ComputerUseException ex) when (ex.Code == "background_unavailable" && allowForeground)
            {
                win = await EnsureForegroundAsync(win, token).ConfigureAwait(false);
                var bounds = await uia.GetElementBoundsAsync(el, token).ConfigureAwait(false);
                if (bounds.IsEmpty)
                    throw new ComputerUseException("window_stale", "Target element coordinates are missing. Cannot fall back to a foreground click.");
                var (cx, cy) = bounds.Center;
                await Win32Native.MouseClickAsync(cx, cy, mouseButton, clicks, modifiers, win.IsGame ? hwnd : IntPtr.Zero, token).ConfigureAwait(false);
                var (tree, _) = await RefreshAfterActionAsync(win, session, token).ConfigureAwait(false);
                var (status, detail) = ActionVerifier.VerifyTreeChange(beforeSig, tree.Signature, isSyntheticInput: true);
                return BuildActionResult("click", "foreground", status, detail, win, tree, new { element_index = elementIndex.Value, screen_x = cx, screen_y = cy });
            }
        }

        // Foreground coordinate / multi-click / right-click path.
        ActionVerifier.RequireForeground(allowForeground, elementIndex.HasValue ? "Nonstandard mouse click (right-click/double-click/modifier keys)" : "Coordinate-based click");

        if (!elementIndex.HasValue && (!x.HasValue || !y.HasValue))
            throw new ComputerUseException("invalid_argument", "click requires element_index or (x, y) coordinates.");

        win = await EnsureForegroundAsync(win, token).ConfigureAwait(false);
        int sx, sy;
        if (elementIndex.HasValue)
        {
            var el = RequireCachedElement(session, elementIndex.Value);
            var bounds = await EnsureUIA().GetElementBoundsAsync(el, token).ConfigureAwait(false);
            if (bounds.IsEmpty)
                throw new ComputerUseException("window_stale", "Target element coordinates are missing.");
            (sx, sy) = bounds.Center;
        }
        else
        {
            var point = PointMapper(args, win);
            (sx, sy) = point(x!.Value, y!.Value);
        }

        await Win32Native.MouseClickAsync(sx, sy, mouseButton, clicks, modifiers, win.IsGame ? hwnd : IntPtr.Zero, token).ConfigureAwait(false);
        var (afterTree, _) = await RefreshAfterActionAsync(win, session, token).ConfigureAwait(false);
        var (vStatus, vDetail) = ActionVerifier.VerifyTreeChange(beforeSig, afterTree.Signature, isSyntheticInput: true);
        return BuildActionResult("click", "foreground", vStatus, vDetail, win, afterTree, new { screen_x = sx, screen_y = sy, mouse_button = mouseButton, clicks });
    }

    [SupportedOSPlatform("windows")]
    private async Task<JsonElement> HandleSecondaryActionAsync(JsonElement args, CancellationToken token)
    {
        var win = ResolveWindow(args);
        var elementIndex = GetInt(args, "element_index")
            ?? throw new ComputerUseException("invalid_argument", "secondary_action requires element_index.");
        var action = GetString(args, "action")
            ?? throw new ComputerUseException("invalid_argument", "secondary_action requires action (invoke/toggle/select/expand/collapse/scroll_to_visible).");

        var session = GetSession(win.Hwnd);
        var beforeSig = GetCurrentSignature(session);
        var el = RequireCachedElement(session, elementIndex);
        var pattern = await EnsureUIA().SecondaryActionAsync(el, action, token).ConfigureAwait(false);
        var (tree, afterSig) = await RefreshAfterActionAsync(win, session, token).ConfigureAwait(false);
        var (status, detail) = ActionVerifier.VerifyTreeChange(beforeSig, afterSig, isSyntheticInput: false);
        return BuildActionResult("secondary_action", "background", status, detail, win, tree, new { element_index = elementIndex, action, pattern });
    }

    [SupportedOSPlatform("windows")]
    private async Task<JsonElement> HandleSetValueAsync(JsonElement args, CancellationToken token)
    {
        var win = ResolveWindow(args);
        var elementIndex = GetInt(args, "element_index")
            ?? throw new ComputerUseException("invalid_argument", "set_value requires element_index.");
        if (!args.TryGetProperty("value", out var valProp))
            throw new ComputerUseException("invalid_argument", "set_value requires value.");
        var value = valProp.ValueKind == JsonValueKind.String ? valProp.GetString() ?? "" : valProp.GetRawText();

        var session = GetSession(win.Hwnd);
        var el = RequireCachedElement(session, elementIndex);
        var result = await EnsureUIA().SetValueAsync(el, value, token).ConfigureAwait(false);
        var (status, detail) = ActionVerifier.VerifyTextWrite(value, result.After);
        var (tree, _) = await RefreshAfterActionAsync(win, session, token).ConfigureAwait(false);
        return BuildActionResult("set_value", "background", status, detail, win, tree, new
        {
            element_index = elementIndex,
            pattern = result.PatternUsed,
            readback = result.After
        });
    }

    [SupportedOSPlatform("windows")]
    private async Task<JsonElement> HandleTypeTextAsync(JsonElement args, CancellationToken token)
    {
        var win = ResolveWindow(args);
        var hwnd = new IntPtr(win.Hwnd);
        var text = GetString(args, "text");
        if (text is null)
            throw new ComputerUseException("invalid_argument", "type_text requires text.");

        var elementIndex = GetInt(args, "element_index");
        var allowForeground = GetBool(args, "allow_foreground");
        var session = GetSession(win.Hwnd);

        if (elementIndex.HasValue)
        {
            var el = RequireCachedElement(session, elementIndex.Value);
            var uia = EnsureUIA();
            try
            {
                var res = await uia.TypeTextElementAsync(el, text, token).ConfigureAwait(false);
                var (status, detail) = ActionVerifier.VerifyTextInsertion(text, res.Before, res.After);
                var (tree, _) = await RefreshAfterActionAsync(win, session, token).ConfigureAwait(false);
                return BuildActionResult("type_text", "background", status, detail, win, tree, new
                {
                    element_index = elementIndex.Value,
                    pattern = res.PatternUsed,
                    readback = res.After
                });
            }
            catch (ComputerUseException ex) when (ex.Code == "background_unavailable" && allowForeground)
            {
                var before = await uia.ReadElementValueAsync(el, token).ConfigureAwait(false);
                var bounds = await uia.GetElementBoundsAsync(el, token).ConfigureAwait(false);
                await EnsureForegroundAsync(hwnd, token).ConfigureAwait(false);
                if (!bounds.IsEmpty)
                {
                    var (cx, cy) = bounds.Center;
                    Win32Native.MouseClick(cx, cy);
                    await Task.Delay(50, token).ConfigureAwait(false);
                }
                Win32Native.TypeUnicodeText(text);
                await Task.Delay(60, token).ConfigureAwait(false);
                var after = await uia.ReadElementValueAsync(el, token).ConfigureAwait(false);
                var (status, detail) = after is not null
                    ? ActionVerifier.VerifyTextInsertion(text, before, after)
                    : ("unverified", "synthetic input");
                var (tree, _) = await RefreshAfterActionAsync(win, session, token).ConfigureAwait(false);
                return BuildActionResult("type_text", "foreground", status, detail, win, tree, new { element_index = elementIndex.Value, readback = after });
            }
        }

        ActionVerifier.RequireForeground(allowForeground, "Text input without element_index");
        await EnsureForegroundAsync(hwnd, token).ConfigureAwait(false);
        Win32Native.TypeUnicodeText(text);
        var (afterTree, _) = await RefreshAfterActionAsync(win, session, token).ConfigureAwait(false);
        return BuildActionResult("type_text", "foreground", "unverified", "synthetic input", win, afterTree, null);
    }

    [SupportedOSPlatform("windows")]
    private async Task<JsonElement> HandleKeyChordAsync(string op, JsonElement args, CancellationToken token)
    {
        var rawKey = GetString(args, "key");
        if (string.IsNullOrWhiteSpace(rawKey))
            throw new ComputerUseException("invalid_argument", $"{op} requires key (e.g., Return or CmdOrCtrl+S).");

        var explicitMods = GetString(args, "modifiers");
        string? modifiers;
        string keyName;
        if (!string.IsNullOrWhiteSpace(explicitMods))
        {
            modifiers = explicitMods;
            keyName = rawKey;
        }
        else
        {
            (modifiers, keyName) = ShortcutGuard.SplitChord(rawKey);
        }

        var allowSystemShortcut = GetBool(args, "allow_system_shortcut");
        ShortcutGuard.Validate(modifiers, keyName, allowSystemShortcut);

        var allowForeground = GetBool(args, "allow_foreground");
        ActionVerifier.RequireForeground(allowForeground, $"Keyboard action {op}({rawKey})");

        var win = ResolveWindow(args);
        var session = GetSession(win.Hwnd);
        await EnsureForegroundAsync(new IntPtr(win.Hwnd), token).ConfigureAwait(false);
        Win32Native.SendKeyChord(modifiers, keyName);
        var (tree, _) = await RefreshAfterActionAsync(win, session, token).ConfigureAwait(false);
        return BuildActionResult(op, "foreground", "unverified", "synthetic input", win, tree, new { modifiers, key = keyName });
    }

    [SupportedOSPlatform("windows")]
    private async Task<JsonElement> HandleScrollAsync(JsonElement args, CancellationToken token)
    {
        var win = ResolveWindow(args);
        var hwnd = new IntPtr(win.Hwnd);
        var direction = GetString(args, "direction") ?? "down";
        var pages = GetDouble(args, "pages") ?? 1.0;
        var elementIndex = GetInt(args, "element_index");
        var x = GetDouble(args, "x");
        var y = GetDouble(args, "y");
        var point = PointMapper(args, win);
        var allowForeground = GetBool(args, "allow_foreground");
        var session = GetSession(win.Hwnd);

        if (elementIndex.HasValue)
        {
            var el = RequireCachedElement(session, elementIndex.Value);
            var uia = EnsureUIA();
            try
            {
                var scrollRes = await uia.ScrollElementAsync(el, direction, pages, token).ConfigureAwait(false);
                var (tree, _) = await RefreshAfterActionAsync(win, session, token).ConfigureAwait(false);
                var status = scrollRes.Changed ? "verified" : "unverified";
                var detail = scrollRes.Changed ? null : "suspected noop";
                return BuildActionResult("scroll", "background", status, detail, win, tree, new
                {
                    element_index = elementIndex.Value,
                    direction,
                    pages,
                    before_v = scrollRes.BeforeV,
                    after_v = scrollRes.AfterV,
                    before_h = scrollRes.BeforeH,
                    after_h = scrollRes.AfterH
                });
            }
            catch (ComputerUseException ex) when (ex.Code == "background_unavailable" && allowForeground)
            {
                var bounds = await uia.GetElementBoundsAsync(el, token).ConfigureAwait(false);
                var (cx, cy) = bounds.IsEmpty ? win.Bounds.Center : bounds.Center;
                await EnsureForegroundAsync(hwnd, token).ConfigureAwait(false);
                Win32Native.MouseWheel(cx, cy, direction, pages);
                var (tree, _) = await RefreshAfterActionAsync(win, session, token).ConfigureAwait(false);
                return BuildActionResult("scroll", "foreground", "unverified", "synthetic input", win, tree, new { element_index = elementIndex.Value, direction, pages });
            }
        }

        ActionVerifier.RequireForeground(allowForeground, "Coordinate-based mouse wheel scrolling");
        var (sx, sy) = x.HasValue && y.HasValue
            ? point(x.Value, y.Value)
            : win.Bounds.Center;

        await EnsureForegroundAsync(hwnd, token).ConfigureAwait(false);
        Win32Native.MouseWheel(sx, sy, direction, pages);
        var (afterTree, _) = await RefreshAfterActionAsync(win, session, token).ConfigureAwait(false);
        return BuildActionResult("scroll", "foreground", "unverified", "synthetic input", win, afterTree, new { screen_x = sx, screen_y = sy, direction, pages });
    }

    [SupportedOSPlatform("windows")]
    private async Task<JsonElement> HandleDragAsync(JsonElement args, CancellationToken token)
    {
        var allowForeground = GetBool(args, "allow_foreground");
        ActionVerifier.RequireForeground(allowForeground, "Mouse drag");

        var win = ResolveWindow(args);
        var session = GetSession(win.Hwnd);
        var point = PointMapper(args, win);

        int fx, fy, tx, ty;
        var fromIdx = GetInt(args, "from_element_index");
        var toIdx = GetInt(args, "to_element_index");
        if (fromIdx.HasValue && toIdx.HasValue)
        {
            var uia = EnsureUIA();
            var fb = await uia.GetElementBoundsAsync(RequireCachedElement(session, fromIdx.Value), token).ConfigureAwait(false);
            var tb = await uia.GetElementBoundsAsync(RequireCachedElement(session, toIdx.Value), token).ConfigureAwait(false);
            if (fb.IsEmpty || tb.IsEmpty)
                throw new ComputerUseException("window_stale", "Missing coordinates for the drag source or destination element.");
            (fx, fy) = fb.Center;
            (tx, ty) = tb.Center;
        }
        else
        {
            var fromX = GetDouble(args, "from_x");
            var fromY = GetDouble(args, "from_y");
            var toX = GetDouble(args, "to_x");
            var toY = GetDouble(args, "to_y");
            if (!fromX.HasValue || !fromY.HasValue || !toX.HasValue || !toY.HasValue)
                throw new ComputerUseException("invalid_argument", "drag requires (from_element_index, to_element_index) or (from_x, from_y, to_x, to_y).");
            (fx, fy) = point(fromX.Value, fromY.Value);
            (tx, ty) = point(toX.Value, toY.Value);
        }

        await EnsureForegroundAsync(new IntPtr(win.Hwnd), token).ConfigureAwait(false);
        Win32Native.MouseDrag(fx, fy, tx, ty);
        var (tree, _) = await RefreshAfterActionAsync(win, session, token).ConfigureAwait(false);
        return BuildActionResult("drag", "foreground", "unverified", "synthetic input", win, tree, new { from_x = fx, from_y = fy, to_x = tx, to_y = ty });
    }

    [SupportedOSPlatform("windows")]
    private async Task<(UiTreeResult Tree, string Signature)> RefreshAfterActionAsync(WindowSummary win, WindowSessionState session, CancellationToken token)
    {
        await Task.Delay(80, token).ConfigureAwait(false);
        var hwnd = new IntPtr(win.Hwnd);
        if (!Win32Native.IsValidWindow(hwnd))
        {
            var closed = new UiTreeResult("Window closed", IsDiff: true, ElementCount: 0, Truncated: false, FocusedIndex: null, Signature: "CLOSED");
            return (closed, closed.Signature);
        }

        var bounds = Win32Native.GetBounds(hwnd);
        var snap = await EnsureUIA().CaptureSnapshotAsync(hwnd, null, 200, 14, token).ConfigureAwait(false);
        IReadOnlyList<UiNode>? previous;
        lock (_gate)
        {
            previous = session.PreviousNodes;
            session.LiveSnapshot = snap;
            session.PreviousNodes = snap.Nodes;
        }

        var tree = AccessibilityTreeFormatter.Format(snap.Nodes, bounds, previousNodes: previous, truncatedBySnapshot: snap.Truncated);
        return (tree, tree.Signature);
    }

    [SupportedOSPlatform("windows")]
    private static async Task EnsureForegroundAsync(IntPtr hwnd, CancellationToken token)
    {
        var ok = await Win32Native.FocusWindowAsync(hwnd, token).ConfigureAwait(false);
        if (!ok)
            throw new ComputerUseException("focus_failed", $"Failed to bring target window 0x{hwnd.ToInt64():X} to the foreground. Foreground keyboard and mouse input aborted.");
    }

    [SupportedOSPlatform("windows")]
    private static async Task<WindowSummary> EnsureForegroundAsync(WindowSummary win, CancellationToken token)
    {
        var hwnd = (IntPtr)win.Hwnd;
        await EnsureForegroundAsync(hwnd, token).ConfigureAwait(false);
        if (!Win32Native.Matches(win))
            throw new ComputerUseException("window_stale", "Foreground input aborted because the target window has closed or its owning process has changed.");
        var bounds = Win32Native.GetBounds(hwnd);
        return bounds.IsEmpty ? win : win with { Bounds = bounds };
    }

    [SupportedOSPlatform("windows")]
    private static WindowSummary ResolveWindow(JsonElement args, bool defaultGame = false)
    {
        var hwndVal = GetLong(args, "hwnd");
        var pidVal = GetInt(args, "pid");
        var process = GetString(args, "process");
        var title = GetString(args, "title");
        var game = defaultGame || GetBool(args, "game");

        var targeted = hwndVal.HasValue || pidVal.HasValue || !string.IsNullOrWhiteSpace(process) || !string.IsNullOrWhiteSpace(title);
        if (!targeted && (!game || HasWindowSelector(args)))
            throw new ComputerUseException("invalid_argument", "Specify a target window selector (hwnd, pid, process, title, or game=true). Call list_windows first to find one.");

        IEnumerable<WindowSummary> candidates = Win32Native.ListWindows(process, title, pidVal, includeUntitled: game && targeted);
        if (hwndVal.HasValue)
            candidates = candidates.Where(w => w.Hwnd == hwndVal.Value);
        if (!targeted)
            candidates = candidates.Where(w => w.IsGame);

        var list = candidates.ToList();
        if (list.Count == 0)
            throw new ComputerUseException("window_not_found", "No matching target window found.");
        if (list.Count > 1)
            throw new ComputerUseException("window_ambiguous",
                $"Matched {list.Count} windows. Specify hwnd or a more precise title/pid to disambiguate.",
                list.Take(10).Select(FormatWindow).ToArray());

        return game ? list[0] with { IsGame = true } : list[0];
    }

    private WindowSessionState GetSession(long hwnd)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(hwnd, out var state))
            {
                state = new WindowSessionState();
                _sessions[hwnd] = state;
            }
            return state;
        }
    }

    private string? GetCurrentSignature(WindowSessionState session)
    {
        lock (_gate)
        {
            return session.PreviousNodes is { Count: > 0 } prev
                ? AccessibilityTreeFormatter.ComputeSignature(prev)
                : null;
        }
    }

    private IUIAutomationElement RequireCachedElement(WindowSessionState session, int elementIndex)
    {
        lock (_gate)
        {
            if (session.LiveSnapshot is null)
                throw new ComputerUseException("snapshot_missing", "Call get_state first to retrieve the window's accessibility tree, then use element_index.");
            if (!session.LiveSnapshot.Elements.TryGetValue(elementIndex, out var el))
                throw new ComputerUseException("element_not_found", $"element_index={elementIndex} does not exist in the current snapshot. Call get_state again.");
            return el;
        }
    }

    [SupportedOSPlatform("windows")]
    private UIAWorker EnsureUIA()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _uia ??= new UIAWorker();
        }
    }

    private static JsonElement BuildActionResult(
        string op,
        string delivery,
        string verification,
        string? verificationDetail,
        WindowSummary win,
        UiTreeResult tree,
        object? meta) =>
        JsonSerializer.SerializeToElement(new
        {
            ok = true,
            op,
            delivery,
            verification,
            verification_detail = verificationDetail,
            meta,
            window = FormatWindow(win),
            tree = FormatTree(tree)
        });

    private static object FormatWindow(WindowSummary w) => new
    {
        hwnd = w.Hwnd,
        pid = w.Pid,
        process = w.ProcessName,
        title = w.Title,
        class_name = w.ClassName,
        bounds = new { left = w.Bounds.Left, top = w.Bounds.Top, width = w.Bounds.Width, height = w.Bounds.Height },
        dpi = w.Dpi,
        is_minimized = w.IsMinimized,
        is_foreground = w.IsForeground,
        is_game = w.IsGame
    };

    private static object FormatTree(UiTreeResult t) => new
    {
        is_diff = t.IsDiff,
        element_count = t.ElementCount,
        truncated = t.Truncated,
        focused_index = t.FocusedIndex,
        text = t.TreeText
    };

    private Func<double, double, (int X, int Y)> PointMapper(JsonElement args, WindowSummary win)
    {
        var bounds = win.Bounds;
        var image = GetSession(win.Hwnd).Screenshot;
        var space = GetString(args, "coordinate_space");
        if (space == "normalized")
            return (x, y) => CoordinateMapper.FromImage(bounds, x, y, 1, 1);
        if (space == "window")
            return (x, y) => CoordinateMapper.ToScreenPoint(bounds, x, y);
        if (space is not (null or "screenshot"))
            throw new ComputerUseException("invalid_argument", "coordinate_space must be screenshot, window, or normalized.");
        if (space == null && GetDouble(args, "screenshot_scale") is { } scale)
            return (x, y) => CoordinateMapper.ToScreenPoint(bounds, x, y, scale);
        if (image != null && image.Pid == win.Pid)
            return (x, y) => CoordinateMapper.FromImage(bounds, x, y, image.Width, image.Height);
        if (space == "screenshot")
            throw new ComputerUseException("screenshot_required", "Take a screenshot of the target window first.");
        return (x, y) => CoordinateMapper.ToScreenPoint(bounds, x, y);
    }

    private object FormatScreenshot(WindowSummary win, ScreenshotCapture s)
    {
        GetSession(win.Hwnd).Screenshot = new(win.Pid, s.Width, s.Height);
        return new
        {
            coordinate_space = "screenshot",
            coordinates = "Use these image pixels directly for click, drag and scroll. Do not rescale.",
            path = s.Path,
            imageBase64 = s.Png.Length <= 8 * 1024 * 1024 ? s.Png : null,
            width = s.Width,
            height = s.Height,
            scale = s.Scale,
            method = s.Method
        };
    }

    private static bool HasWindowSelector(JsonElement args) =>
        args.TryGetProperty("hwnd", out _) ||
        args.TryGetProperty("pid", out _) ||
        args.TryGetProperty("process", out _) ||
        args.TryGetProperty("title", out _);

    private static string? GetString(JsonElement args, string name) =>
        args.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static bool GetBool(JsonElement args, string name) =>
        args.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

    private static int? GetInt(JsonElement args, string name) =>
        args.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var v) ? v : null;

    private static long? GetLong(JsonElement args, string name)
    {
        if (!args.TryGetProperty(name, out var p)) return null;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out var v)) return v;
        if (p.ValueKind == JsonValueKind.String && long.TryParse(p.GetString(), out var parsed)) return parsed;
        return null;
    }

    private static double? GetDouble(JsonElement args, string name) =>
        args.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out var v) ? v : null;

    public void Dispose()
    {
        UIAWorker? uia;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _sessions.Clear();
            uia = _uia;
            _uia = null;
        }
        if (OperatingSystem.IsWindows())
            uia?.Dispose();
    }
}
