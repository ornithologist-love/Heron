using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Heron.AI.ComputerUse;

internal sealed class UIASnapshot
{
    public long Hwnd { get; }
    public IReadOnlyList<UiNode> Nodes { get; }
    public bool Truncated { get; }
    public Dictionary<int, IUIAutomationElement> Elements { get; }

    public UIASnapshot(long hwnd, IReadOnlyList<UiNode> nodes, bool truncated, Dictionary<int, IUIAutomationElement> elements)
    {
        Hwnd = hwnd;
        Nodes = nodes;
        Truncated = truncated;
        Elements = elements;
    }
}

internal sealed record UIATextWriteResult(string? Before, string? After, string PatternUsed);

internal sealed record UIAScrollResult(bool Changed, double? BeforeH, double? AfterH, double? BeforeV, double? AfterV);

[SupportedOSPlatform("windows")]
internal sealed class UIAWorker : IDisposable
{
    private const int UIA_InvokePatternId = 10000;
    private const int UIA_ValuePatternId = 10002;
    private const int UIA_RangeValuePatternId = 10003;
    private const int UIA_ScrollPatternId = 10004;
    private const int UIA_ExpandCollapsePatternId = 10005;
    private const int UIA_SelectionItemPatternId = 10010;
    private const int UIA_TogglePatternId = 10015;
    private const int UIA_ScrollItemPatternId = 10017;

    private const int ScrollAmount_LargeDecrement = 0;
    private const int ScrollAmount_SmallDecrement = 1;
    private const int ScrollAmount_NoAmount = 2;
    private const int ScrollAmount_LargeIncrement = 3;
    private const int ScrollAmount_SmallIncrement = 4;

    private const int ExpandCollapseState_Collapsed = 0;
    private const int ExpandCollapseState_Expanded = 1;

    private const uint EM_REPLACESEL = 0x00C2;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, string lParam);

    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private IUIAutomation? _automation;
    private IUIAutomationTreeWalker? _walker;
    private volatile bool _disposed;

    public UIAWorker()
    {
        _thread = new Thread(RunLoop)
        {
            Name = "Heron.AI.ComputerUse.UIA",
            IsBackground = true
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    private void RunLoop()
    {
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e"))
                ?? throw new InvalidOperationException("Failed to load the Windows UI Automation COM class (CUIAutomation).");
            _automation = (IUIAutomation)Activator.CreateInstance(type)!;
            var hr = _automation.get_ControlViewWalker(out _walker);
            if (hr != 0 || _walker is null)
                throw new InvalidOperationException($"Failed to retrieve UIA ControlViewWalker (0x{hr:X8}).");

            foreach (var work in _queue.GetConsumingEnumerable())
            {
                try { work(); }
                catch { /* individual TCS captures its own exception */ }
            }
        }
        finally
        {
            _walker = null;
            _automation = null;
        }
    }

    private Task<T> RunAsync<T>(Func<T> action, CancellationToken token)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(UIAWorker));

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _queue.Add(() =>
            {
                if (token.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(token);
                    return;
                }
                try
                {
                    tcs.TrySetResult(action());
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
        }
        catch (InvalidOperationException)
        {
            throw new ObjectDisposedException(nameof(UIAWorker));
        }

        return token.CanBeCanceled ? tcs.Task.WaitAsync(token) : tcs.Task;
    }

    public Task<UIASnapshot> CaptureSnapshotAsync(
        IntPtr hwnd,
        IUIAutomationElement? subtreeRoot,
        int maxNodes,
        int maxDepth,
        CancellationToken token) =>
        RunAsync(() => CaptureSnapshotCore(hwnd, subtreeRoot, maxNodes, maxDepth), token);

    public Task<string> ClickElementAsync(IUIAutomationElement element, CancellationToken token) =>
        RunAsync(() => ClickElementCore(element), token);

    public Task<string> SecondaryActionAsync(IUIAutomationElement element, string action, CancellationToken token) =>
        RunAsync(() => SecondaryActionCore(element, action), token);

    public Task<UIATextWriteResult> SetValueAsync(IUIAutomationElement element, string value, CancellationToken token) =>
        RunAsync(() => SetValueCore(element, value), token);

    public Task<UIATextWriteResult> TypeTextElementAsync(IUIAutomationElement element, string text, CancellationToken token) =>
        RunAsync(() => TypeTextElementCore(element, text), token);

    public Task<UIAScrollResult> ScrollElementAsync(IUIAutomationElement element, string direction, double pages, CancellationToken token) =>
        RunAsync(() => ScrollElementCore(element, direction, pages), token);

    public Task<UiRect> GetElementBoundsAsync(IUIAutomationElement element, CancellationToken token) =>
        RunAsync(() => ReadBounds(element), token);

    public Task<string?> ReadElementValueAsync(IUIAutomationElement element, CancellationToken token) =>
        RunAsync(() => TryReadValue(element), token);

    private UIASnapshot CaptureSnapshotCore(IntPtr hwnd, IUIAutomationElement? subtreeRoot, int maxNodes, int maxDepth)
    {
        EnsureReady();
        IUIAutomationElement root;
        if (subtreeRoot is not null)
        {
            root = subtreeRoot;
        }
        else
        {
            var hr = _automation!.ElementFromHandle(hwnd, out var rootEl);
            if (hr != 0 || rootEl is null)
                throw new ComputerUseException("window_stale", $"Failed to create the UIA root node for window 0x{hwnd.ToInt64():X} (0x{hr:X8}).");
            root = rootEl;
        }

        var nodes = new List<UiNode>(Math.Min(maxNodes, 256));
        var elements = new Dictionary<int, IUIAutomationElement>();
        var truncated = false;
        var nextIndex = 0;

        void Walk(IUIAutomationElement el, int depth, int parentIndex)
        {
            if (nodes.Count >= maxNodes)
            {
                truncated = true;
                return;
            }

            var myIndex = nextIndex++;
            var controlType = ReadControlType(el);
            var name = ReadString(() => el.get_CurrentName(out var s) == 0 ? s : null);
            var isEnabled = el.get_CurrentIsEnabled(out var en) == 0 && en;
            var isFocused = el.get_CurrentHasKeyboardFocus(out var foc) == 0 && foc;
            var isOffscreen = el.get_CurrentIsOffscreen(out var off) == 0 && off;
            var bounds = ReadBounds(el);
            var (patterns, value) = InspectPatternsAndValue(el);

            var nodePos = nodes.Count;
            nodes.Add(new UiNode(
                myIndex,
                depth,
                controlType,
                name,
                value,
                isEnabled,
                isFocused,
                isOffscreen,
                bounds,
                patterns,
                parentIndex,
                TruncatedChildren: 0));
            elements[myIndex] = el;

            if (depth >= maxDepth)
            {
                if (_walker!.GetFirstChildElement(el, out var probe) == 0 && probe is not null)
                {
                    truncated = true;
                    nodes[nodePos] = nodes[nodePos] with { TruncatedChildren = 1 };
                }
                return;
            }

            if (_walker!.GetFirstChildElement(el, out var child) != 0 || child is null)
                return;

            var skipped = 0;
            var current = child;
            while (current is not null)
            {
                if (nodes.Count >= maxNodes)
                {
                    truncated = true;
                    skipped++;
                }
                else
                {
                    Walk(current, depth + 1, myIndex);
                }

                if (_walker.GetNextSiblingElement(current, out var next) != 0)
                    break;
                current = next;
            }

            if (skipped > 0)
                nodes[nodePos] = nodes[nodePos] with { TruncatedChildren = skipped };
        }

        Walk(root, 0, -1);
        return new UIASnapshot(hwnd.ToInt64(), nodes, truncated, elements);
    }

    private string ClickElementCore(IUIAutomationElement element)
    {
        EnsureEnabled(element);

        if (TryGetPattern<IUIAutomationInvokePattern>(element, UIA_InvokePatternId, out var invoke))
        {
            var hr = invoke!.Invoke();
            if (hr == 0) return "Invoke";
        }
        if (TryGetPattern<IUIAutomationTogglePattern>(element, UIA_TogglePatternId, out var toggle))
        {
            var hr = toggle!.Toggle();
            if (hr == 0) return "Toggle";
        }
        if (TryGetPattern<IUIAutomationSelectionItemPattern>(element, UIA_SelectionItemPatternId, out var sel))
        {
            var hr = sel!.Select();
            if (hr == 0) return "Select";
        }
        if (TryGetPattern<IUIAutomationExpandCollapsePattern>(element, UIA_ExpandCollapsePatternId, out var exp))
        {
            var state = exp!.get_CurrentExpandCollapseState(out var st) == 0 ? st : ExpandCollapseState_Collapsed;
            var hr = state == ExpandCollapseState_Expanded ? exp.Collapse() : exp.Expand();
            if (hr == 0) return state == ExpandCollapseState_Expanded ? "Collapse" : "Expand";
        }

        throw new ComputerUseException("background_unavailable",
            "This element does not support UIA background click actions (Invoke/Toggle/Select/ExpandCollapse).");
    }

    private string SecondaryActionCore(IUIAutomationElement element, string action)
    {
        EnsureEnabled(element);
        switch (action.Trim().ToLowerInvariant())
        {
            case "invoke":
                if (TryGetPattern<IUIAutomationInvokePattern>(element, UIA_InvokePatternId, out var inv) && inv!.Invoke() == 0)
                    return "Invoke";
                break;
            case "toggle":
                if (TryGetPattern<IUIAutomationTogglePattern>(element, UIA_TogglePatternId, out var tog) && tog!.Toggle() == 0)
                    return "Toggle";
                break;
            case "select":
                if (TryGetPattern<IUIAutomationSelectionItemPattern>(element, UIA_SelectionItemPatternId, out var sel) && sel!.Select() == 0)
                    return "Select";
                break;
            case "expand":
                if (TryGetPattern<IUIAutomationExpandCollapsePattern>(element, UIA_ExpandCollapsePatternId, out var exp) && exp!.Expand() == 0)
                    return "Expand";
                break;
            case "collapse":
                if (TryGetPattern<IUIAutomationExpandCollapsePattern>(element, UIA_ExpandCollapsePatternId, out var col) && col!.Collapse() == 0)
                    return "Collapse";
                break;
            case "scroll_to_visible":
            case "scrollintoview":
                if (TryGetPattern<IUIAutomationScrollItemPattern>(element, UIA_ScrollItemPatternId, out var sc) && sc!.ScrollIntoView() == 0)
                    return "ScrollIntoView";
                break;
            default:
                throw new ComputerUseException("invalid_argument",
                    $"Unsupported secondary_action: {action}. Valid values: invoke, toggle, select, expand, collapse, scroll_to_visible.");
        }

        throw new ComputerUseException("background_unavailable", $"This element does not support UIA action {action}.");
    }

    private UIATextWriteResult SetValueCore(IUIAutomationElement element, string value)
    {
        EnsureEnabled(element);

        if (TryGetPattern<IUIAutomationValuePattern>(element, UIA_ValuePatternId, out var valPat))
        {
            if (valPat!.get_CurrentIsReadOnly(out var ro) == 0 && ro)
                throw new ComputerUseException("element_not_enabled", "This element is read-only. Cannot set its value.");
            var before = valPat.get_CurrentValue(out var b) == 0 ? b : null;
            var hr = valPat.SetValue(value);
            if (hr != 0)
                throw new ComputerUseException("background_unavailable", $"ValuePattern.SetValue failed (0x{hr:X8}).");
            var after = valPat.get_CurrentValue(out var a) == 0 ? a : null;
            return new UIATextWriteResult(before, after, "Value");
        }

        if (TryGetPattern<IUIAutomationRangeValuePattern>(element, UIA_RangeValuePatternId, out var rangePat))
        {
            if (rangePat!.get_CurrentIsReadOnly(out var ro) == 0 && ro)
                throw new ComputerUseException("element_not_enabled", "This range control is read-only.");
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var numeric))
                throw new ComputerUseException("invalid_argument", $"Range controls accept only numeric values. Received: {value}");
            var before = rangePat.get_CurrentValue(out var b) == 0 ? b.ToString(CultureInfo.InvariantCulture) : null;
            var hr = rangePat.SetValue(numeric);
            if (hr != 0)
                throw new ComputerUseException("background_unavailable", $"RangeValuePattern.SetValue failed (0x{hr:X8}).");
            var after = rangePat.get_CurrentValue(out var a) == 0 ? a.ToString(CultureInfo.InvariantCulture) : null;
            return new UIATextWriteResult(before, after, "RangeValue");
        }

        throw new ComputerUseException("background_unavailable",
            "This element supports neither UIA ValuePattern nor RangeValuePattern, so its value cannot be set directly in the background.");
    }

    private UIATextWriteResult TypeTextElementCore(IUIAutomationElement element, string text)
    {
        EnsureEnabled(element);

        if (TryGetPattern<IUIAutomationValuePattern>(element, UIA_ValuePatternId, out var valPat))
        {
            if (valPat!.get_CurrentIsReadOnly(out var ro) == 0 && ro)
                throw new ComputerUseException("element_not_enabled", "This input field is read-only. Cannot enter text.");
            var before = valPat.get_CurrentValue(out var b) == 0 ? b ?? "" : "";
            var hr = valPat.SetValue(before + text);
            if (hr == 0)
            {
                var after = valPat.get_CurrentValue(out var a) == 0 ? a : null;
                return new UIATextWriteResult(before, after, "Value");
            }
        }

        // Classic Win32 Edit/RichEdit fallback via EM_REPLACESEL (still 100% background, no focus steal).
        if (element.get_CurrentNativeWindowHandle(out var childHwnd) == 0 && childHwnd != IntPtr.Zero)
        {
            var before = TryReadValue(element);
            SendMessage(childHwnd, EM_REPLACESEL, new IntPtr(1), text);
            var after = TryReadValue(element);
            return new UIATextWriteResult(before, after, "Win32Edit");
        }

        throw new ComputerUseException("background_unavailable",
            "This element does not support background text input (no ValuePattern or native Edit handle).");
    }

    private UIAScrollResult ScrollElementCore(IUIAutomationElement element, string direction, double pages)
    {
        if (!TryGetPattern<IUIAutomationScrollPattern>(element, UIA_ScrollPatternId, out var scroll))
            throw new ComputerUseException("background_unavailable", "This element does not support background scrolling via UIA ScrollPattern.");

        var beforeH = scroll!.get_CurrentHorizontalScrollPercent(out var bh) == 0 ? bh : (double?)null;
        var beforeV = scroll.get_CurrentVerticalScrollPercent(out var bv) == 0 ? bv : (double?)null;

        var steps = Math.Clamp((int)Math.Ceiling(Math.Abs(pages)), 1, 10);
        var useSmall = pages < 0.75;
        var (hAmt, vAmt) = direction.Trim().ToLowerInvariant() switch
        {
            "up" => (ScrollAmount_NoAmount, useSmall ? ScrollAmount_SmallDecrement : ScrollAmount_LargeDecrement),
            "down" => (ScrollAmount_NoAmount, useSmall ? ScrollAmount_SmallIncrement : ScrollAmount_LargeIncrement),
            "left" => (useSmall ? ScrollAmount_SmallDecrement : ScrollAmount_LargeDecrement, ScrollAmount_NoAmount),
            "right" => (useSmall ? ScrollAmount_SmallIncrement : ScrollAmount_LargeIncrement, ScrollAmount_NoAmount),
            _ => throw new ComputerUseException("invalid_argument", $"Unsupported scroll direction: {direction}")
        };

        for (var i = 0; i < steps; i++)
        {
            var hr = scroll.Scroll(hAmt, vAmt);
            if (hr != 0)
                throw new ComputerUseException("background_unavailable", $"ScrollPattern.Scroll failed (0x{hr:X8}).");
        }

        var afterH = scroll.get_CurrentHorizontalScrollPercent(out var ah) == 0 ? ah : (double?)null;
        var afterV = scroll.get_CurrentVerticalScrollPercent(out var av) == 0 ? av : (double?)null;
        var changed = (beforeH.HasValue && afterH.HasValue && Math.Abs(beforeH.Value - afterH.Value) > 0.01) ||
                      (beforeV.HasValue && afterV.HasValue && Math.Abs(beforeV.Value - afterV.Value) > 0.01);
        return new UIAScrollResult(changed, beforeH, afterH, beforeV, afterV);
    }

    private static void EnsureEnabled(IUIAutomationElement element)
    {
        if (element.get_CurrentIsEnabled(out var enabled) == 0 && !enabled)
            throw new ComputerUseException("element_not_enabled", "Action rejected because the target control is disabled.");
    }

    private static (IReadOnlyList<string> Patterns, string? Value) InspectPatternsAndValue(IUIAutomationElement el)
    {
        var list = new List<string>(4);
        string? value = null;

        if (TryGetPattern<IUIAutomationInvokePattern>(el, UIA_InvokePatternId, out _)) list.Add("Invoke");
        if (TryGetPattern<IUIAutomationValuePattern>(el, UIA_ValuePatternId, out var valPat))
        {
            list.Add("Value");
            if (valPat!.get_CurrentValue(out var v) == 0 && !string.IsNullOrEmpty(v))
                value = v;
        }
        else if (TryGetPattern<IUIAutomationRangeValuePattern>(el, UIA_RangeValuePatternId, out var rvPat))
        {
            list.Add("RangeValue");
            if (rvPat!.get_CurrentValue(out var rv) == 0)
                value = rv.ToString("0.##", CultureInfo.InvariantCulture);
        }
        if (TryGetPattern<IUIAutomationTogglePattern>(el, UIA_TogglePatternId, out var tog))
        {
            list.Add("Toggle");
            if (value is null && tog!.get_CurrentToggleState(out var st) == 0)
                value = st switch { 1 => "on", 2 => "indeterminate", _ => "off" };
        }
        if (TryGetPattern<IUIAutomationSelectionItemPattern>(el, UIA_SelectionItemPatternId, out var sel))
        {
            list.Add("Select");
            if (value is null && sel!.get_CurrentIsSelected(out var isSel) == 0 && isSel)
                value = "selected";
        }
        if (TryGetPattern<IUIAutomationExpandCollapsePattern>(el, UIA_ExpandCollapsePatternId, out var exp))
        {
            list.Add("Expand");
            if (value is null && exp!.get_CurrentExpandCollapseState(out var st) == 0)
                value = st switch { 1 => "expanded", 2 => "partial", 3 => "leaf", _ => "collapsed" };
        }
        if (TryGetPattern<IUIAutomationScrollPattern>(el, UIA_ScrollPatternId, out _)) list.Add("Scroll");

        return (list, value);
    }

    private static string? TryReadValue(IUIAutomationElement el)
    {
        if (TryGetPattern<IUIAutomationValuePattern>(el, UIA_ValuePatternId, out var valPat) &&
            valPat!.get_CurrentValue(out var v) == 0)
            return v;
        if (TryGetPattern<IUIAutomationRangeValuePattern>(el, UIA_RangeValuePatternId, out var rvPat) &&
            rvPat!.get_CurrentValue(out var rv) == 0)
            return rv.ToString(CultureInfo.InvariantCulture);
        return null;
    }

    private static UiRect ReadBounds(IUIAutomationElement el) =>
        el.get_CurrentBoundingRectangle(out var r) == 0
            ? new UiRect(r.Left, r.Top, r.Right, r.Bottom)
            : new UiRect(0, 0, 0, 0);

    private static string ReadString(Func<string?> getter)
    {
        try { return getter() ?? ""; }
        catch { return ""; }
    }

    private static string ReadControlType(IUIAutomationElement el)
    {
        if (el.get_CurrentControlType(out var id) != 0) return "Control";
        return id switch
        {
            50000 => "Button",
            50001 => "Calendar",
            50002 => "CheckBox",
            50003 => "ComboBox",
            50004 => "Edit",
            50005 => "Hyperlink",
            50006 => "Image",
            50007 => "ListItem",
            50008 => "List",
            50009 => "Menu",
            50010 => "MenuBar",
            50011 => "MenuItem",
            50012 => "ProgressBar",
            50013 => "RadioButton",
            50014 => "ScrollBar",
            50015 => "Slider",
            50016 => "Spinner",
            50017 => "StatusBar",
            50018 => "Tab",
            50019 => "TabItem",
            50020 => "Text",
            50021 => "ToolBar",
            50022 => "ToolTip",
            50023 => "Tree",
            50024 => "TreeItem",
            50025 => "Custom",
            50026 => "Group",
            50027 => "Thumb",
            50028 => "DataGrid",
            50029 => "DataItem",
            50030 => "Document",
            50031 => "SplitButton",
            50032 => "Window",
            50033 => "Pane",
            50034 => "Header",
            50035 => "HeaderItem",
            50036 => "Table",
            50037 => "TitleBar",
            50038 => "Separator",
            _ => $"Control({id})"
        };
    }

    private static bool TryGetPattern<T>(IUIAutomationElement element, int patternId, out T? pattern) where T : class
    {
        pattern = null;
        try
        {
            if (element.GetCurrentPattern(patternId, out var obj) != 0 || obj is null)
                return false;
            pattern = obj as T;
            return pattern is not null;
        }
        catch
        {
            return false;
        }
    }

    private void EnsureReady()
    {
        if (_automation is null || _walker is null)
            throw new ComputerUseException("uia_unavailable", "The Windows UI Automation engine is not ready or failed to initialize.");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.CompleteAdding();
        try { _thread.Join(TimeSpan.FromSeconds(2)); } catch { }
        _queue.Dispose();
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct UIAWinRect
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;
}

// COM vtable definitions strictly matching Windows SDK 10.0.26100.0 UIAutomationClient.h.
[ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomation
{
    void _CompareElements();
    void _CompareRuntimeIds();
    void _GetRootElement();
    [PreserveSig] int ElementFromHandle(IntPtr hwnd, out IUIAutomationElement? element);
    void _ElementFromPoint();
    void _GetFocusedElement();
    void _GetRootElementBuildCache();
    void _ElementFromHandleBuildCache();
    void _ElementFromPointBuildCache();
    void _GetFocusedElementBuildCache();
    void _CreateTreeWalker();
    [PreserveSig] int get_ControlViewWalker(out IUIAutomationTreeWalker? walker);
}

[ComImport, Guid("4042c624-389c-4afc-a630-9df854a541fc"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationTreeWalker
{
    [PreserveSig] int GetParentElement(IUIAutomationElement element, out IUIAutomationElement? parent);
    [PreserveSig] int GetFirstChildElement(IUIAutomationElement element, out IUIAutomationElement? first);
    void _GetLastChildElement();
    [PreserveSig] int GetNextSiblingElement(IUIAutomationElement element, out IUIAutomationElement? next);
}

[ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationElement
{
    [PreserveSig] int SetFocus();
    void _GetRuntimeId();
    void _FindFirst();
    void _FindAll();
    void _FindFirstBuildCache();
    void _FindAllBuildCache();
    void _BuildUpdatedCache();
    void _GetCurrentPropertyValue();
    void _GetCurrentPropertyValueEx();
    void _GetCachedPropertyValue();
    void _GetCachedPropertyValueEx();
    void _GetCurrentPatternAs();
    void _GetCachedPatternAs();
    [PreserveSig] int GetCurrentPattern(int patternId, [MarshalAs(UnmanagedType.IUnknown)] out object? patternObject);
    void _GetCachedPattern();
    void _GetCachedParent();
    void _GetCachedChildren();
    [PreserveSig] int get_CurrentProcessId(out int retVal);
    [PreserveSig] int get_CurrentControlType(out int retVal);
    [PreserveSig] int get_CurrentLocalizedControlType([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CurrentName([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    void _get_CurrentAcceleratorKey();
    void _get_CurrentAccessKey();
    [PreserveSig] int get_CurrentHasKeyboardFocus([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    void _get_CurrentIsKeyboardFocusable();
    [PreserveSig] int get_CurrentIsEnabled([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    void _get_CurrentAutomationId();
    void _get_CurrentClassName();
    void _get_CurrentHelpText();
    void _get_CurrentCulture();
    void _get_CurrentIsControlElement();
    void _get_CurrentIsContentElement();
    void _get_CurrentIsPassword();
    [PreserveSig] int get_CurrentNativeWindowHandle(out IntPtr retVal);
    void _get_CurrentItemType();
    [PreserveSig] int get_CurrentIsOffscreen([MarshalAs(UnmanagedType.Bool)] out bool retVal);
    void _get_CurrentOrientation();
    void _get_CurrentFrameworkId();
    void _get_CurrentIsRequiredForForm();
    void _get_CurrentItemStatus();
    [PreserveSig] int get_CurrentBoundingRectangle(out UIAWinRect retVal);
}

[ComImport, Guid("fb377fbe-8ea6-46d5-9c73-6499642d3059"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationInvokePattern
{
    [PreserveSig] int Invoke();
}

[ComImport, Guid("a94cd8b1-0844-4cd6-9d2d-640537ab39e9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationValuePattern
{
    [PreserveSig] int SetValue([MarshalAs(UnmanagedType.BStr)] string val);
    [PreserveSig] int get_CurrentValue([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    [PreserveSig] int get_CurrentIsReadOnly([MarshalAs(UnmanagedType.Bool)] out bool retVal);
}

[ComImport, Guid("59213f4f-7346-49e5-b120-80555987a148"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationRangeValuePattern
{
    [PreserveSig] int SetValue(double val);
    [PreserveSig] int get_CurrentValue(out double retVal);
    [PreserveSig] int get_CurrentIsReadOnly([MarshalAs(UnmanagedType.Bool)] out bool retVal);
}

[ComImport, Guid("88f4d42a-e881-459d-a77c-73bbbb7e02dc"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationScrollPattern
{
    [PreserveSig] int Scroll(int horizontalAmount, int verticalAmount);
    [PreserveSig] int SetScrollPercent(double horizontalPercent, double verticalPercent);
    [PreserveSig] int get_CurrentHorizontalScrollPercent(out double retVal);
    [PreserveSig] int get_CurrentVerticalScrollPercent(out double retVal);
}

[ComImport, Guid("619be086-1f4e-4ee4-bafa-210128738730"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationExpandCollapsePattern
{
    [PreserveSig] int Expand();
    [PreserveSig] int Collapse();
    [PreserveSig] int get_CurrentExpandCollapseState(out int retVal);
}

[ComImport, Guid("a8efa66a-0fda-421a-9194-38021f3578ea"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationSelectionItemPattern
{
    [PreserveSig] int Select();
    [PreserveSig] int AddToSelection();
    [PreserveSig] int RemoveFromSelection();
    [PreserveSig] int get_CurrentIsSelected([MarshalAs(UnmanagedType.Bool)] out bool retVal);
}

[ComImport, Guid("94cf8058-9b8d-4ab9-8bfd-4cd0a33c8c70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationTogglePattern
{
    [PreserveSig] int Toggle();
    [PreserveSig] int get_CurrentToggleState(out int retVal);
}

[ComImport, Guid("b488300f-d015-4f19-9c29-bb595e3645ef"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationScrollItemPattern
{
    [PreserveSig] int ScrollIntoView();
}
