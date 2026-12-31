using System.Text.Json;
using Heron.ClientFramework.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Heron.AI.ComputerUse;

public sealed class ComputerUseModule : IClientPluginModule
{
    private ComputerUseEngine? _engine;
    private IDisposable? _registration;

    public void ConfigureServices(IServiceCollection services) { }

    public Task StartAsync(IClientPluginContext context, CancellationToken cancellationToken)
    {
        _engine = new ComputerUseEngine();
        _registration = context.RegisterTool(new ClientAgentTool(
            "computer_use",
            "Native Windows desktop control. Prefer list_windows, get_state, set_value, click(element_index), secondary_action, and wait for background UIA actions. Coordinate clicks, keyboard input, and dragging require explicit allow_foreground=true. For games of any engine, pass hwnd and game=true on each action. Game clicks use separate input frames, wait for a stable image, and attach a screenshot by default. Submit multiple known positions in one call using points. View attached screenshots directly without copying files.",
            BuildSchema(),
            _engine.InvokeAsync) { AllowRemote = true, AlwaysVisible = true });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _registration?.Dispose();
        _registration = null;
        _engine?.Dispose();
        _engine = null;
        return Task.CompletedTask;
    }

    internal static JsonElement BuildSchema() => JsonSerializer.SerializeToElement(new
    {
        type = "object",
        properties = new Dictionary<string, object>
        {
            ["op"] = new
            {
                type = "string",
                @enum = new[]
                {
                    "capabilities", "list_windows", "focus", "get_state", "screenshot", "wait",
                    "click", "secondary_action", "set_value", "type_text", "press_key", "hotkey", "scroll", "drag"
                },
                description = "Type of operation to perform."
            },
            ["hwnd"] = new { type = "integer", description = "Target window handle (preferably from list_windows)." },
            ["pid"] = new { type = "integer", description = "Target process PID." },
            ["process"] = new { type = "string", description = "Match windows by process name substring." },
            ["title"] = new { type = "string", description = "Match windows by title substring." },
            ["game"] = new { type = "boolean", description = "Use game input and capture behavior for the selected window regardless of engine. Without a selector, require exactly one automatically recognized game window. Prefer hwnd." },
            ["element_index"] = new { type = "integer", description = "Accessibility tree node index from the latest get_state." },
            ["query"] = new { type = "string", description = "Substring filter for get_state. Keeps matching nodes and their ancestors." },
            ["max_elements"] = new { type = "integer", description = "Maximum nodes returned by get_state (default 200, max 1000)." },
            ["max_depth"] = new { type = "integer", description = "Maximum UIA traversal depth (default 14, max 24)." },
            ["full_tree"] = new { type = "boolean", description = "Force a full accessibility tree instead of an incremental treeDiff." },
            ["screenshot"] = new { type = "boolean", description = "Attach a screenshot to get_state or click. Enabled by default for game coordinate clicks and points. Can be explicitly disabled." },
            ["scale"] = new { type = "number", description = "Screenshot scale factor (e.g., 0.5)." },
            ["max_edge"] = new { type = "integer", description = "Maximum screenshot dimension in pixels (default 1280)." },
            ["screenshot_scale"] = new { type = "number", description = "For compatibility with manually specified scale factors only. Usually omit this parameter." },
            ["allow_foreground"] = new { type = "boolean", description = "Allow bringing the window to the foreground and taking keyboard and mouse focus (must be true for foreground actions)." },
            ["allow_system_shortcut"] = new { type = "boolean", description = "Allow high-risk system shortcuts (blocked by default)." },
            ["coordinate_space"] = new { type = "string", @enum = new[] { "screenshot", "normalized", "window" },
                description = "Clicks, scrolls, and drags use pixels from the latest screenshot by default. The tool converts coordinates automatically. Do not scale them manually. normalized uses fractions in [0, 1), and window uses original window pixels." },
            ["x"] = new { type = "number", description = "X coordinate in the latest screenshot." },
            ["y"] = new { type = "number", description = "Y coordinate in the latest screenshot." },
            ["mouse_button"] = new { type = "string", @enum = new[] { "left", "right", "middle" } },
            ["points"] = new { type = "array", minItems = 1, maxItems = 12, description = "click left-clicks each specified position in sequence and returns a screenshot at the end. Mutually exclusive with x/y, element_index, clicks, modifiers, and mouse_button.",
                items = new { type = "object", properties = new { x = new { type = "number" }, y = new { type = "number" } }, required = new[] { "x", "y" }, additionalProperties = false } },
            ["stable_ms"] = new { type = "integer", minimum = 0, maximum = 3000, description = "Required continuous screen stability before capture for click or screenshot. Defaults to 400ms for click and 0 for screenshot. Set to 0 for immediate capture. Returns the last frame on timeout." },
            ["clicks"] = new { type = "integer", description = "Number of clicks (1-3)." },
            ["modifiers"] = new { type = "string", description = "Modifier key combination, e.g., Ctrl+Shift." },
            ["action"] = new { type = "string", @enum = new[] { "invoke", "toggle", "select", "expand", "collapse", "scroll_to_visible" } },
            ["value"] = new { type = "string", description = "Value to write with set_value." },
            ["text"] = new { type = "string", description = "Text to enter with type_text or to wait for with wait." },
            ["text_gone"] = new { type = "string", description = "Text that wait expects to disappear." },
            ["enabled"] = new { type = "boolean", description = "wait waits for element_index to become enabled." },
            ["window_title"] = new { type = "string", description = "wait waits for a window with a matching title to appear." },
            ["timeout_ms"] = new { type = "integer", description = "Screen stabilization timeout (default 2500 ms, maximum 20000 ms) or wait timeout (default 10000 ms, maximum 120000 ms)." },
            ["poll_ms"] = new { type = "integer", description = "Polling interval for wait in milliseconds (default 150)." },
            ["key"] = new { type = "string", description = "Key or shortcut combination (e.g., Return, CmdOrCtrl+S)." },
            ["direction"] = new { type = "string", @enum = new[] { "up", "down", "left", "right" } },
            ["pages"] = new { type = "number", description = "Number of pages to scroll (default 1.0)." },
            ["from_element_index"] = new { type = "integer" },
            ["to_element_index"] = new { type = "integer" },
            ["from_x"] = new { type = "number" },
            ["from_y"] = new { type = "number" },
            ["to_x"] = new { type = "number" },
            ["to_y"] = new { type = "number" }
        },
        required = new[] { "op" },
        additionalProperties = false
    });
}
