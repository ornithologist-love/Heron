using Avalonia.Controls;

namespace Heron.ClientFramework.Infrastructure;

/// <summary>
/// The application's current user-visible state.
/// </summary>
public enum AppPresence
{
    /// <summary>The application has not started.</summary>
    NotStarted,

    /// <summary>Only the workbench is visible.</summary>
    WorkBenchOnly,

    /// <summary>The workbench and AI chat are visible side by side.</summary>
    AIChatAlongside,

    /// <summary>The application has yielded the foreground.</summary>
    Minimized = 4,

    /// <summary>The application is running in the background with only its tray icon visible.</summary>
    InBackground,

    /// <summary>The application is shutting down.</summary>
    Exiting
}

/// <summary>Intent from a user action or lifecycle event, independent of individual windows.</summary>
public enum AppSignal
{
    /// <summary>Startup is complete; the registered AI chat can open alongside the workbench.</summary>
    AppReady,

    /// <summary>Toggle AI chat.</summary>
    ToggleAIChat,

    /// <summary>Close the AI chat panel.</summary>
    CloseAIChat,

    /// <summary>Send the application to the background.</summary>
    CollapseToBackground = 4,

    /// <summary>Restore the application from the background.</summary>
    ActivateApp,

    /// <summary>The application lost foreground activation.</summary>
    AppDeactivated,

    /// <summary>The application regained foreground activation.</summary>
    AppActivated,

    /// <summary>Exit the application.</summary>
    ExitApp
}

/// <summary>A lifecycle or user signal with its associated context.</summary>
public readonly record struct AppSignalArgs(AppSignal Signal, bool AIChatPreferredAtBoot = false);

/// <summary>The requested presentation changes, independent of how windows implement them.</summary>
[Flags]
public enum AppPresentation
{
    None = 0,

    /// <summary>Show AI chat.</summary>
    PresentAIChat = 1 << 0,

    /// <summary>Hide AI chat.</summary>
    ConcealAIChat = 1 << 1,

    /// <summary>Keep the application running in the background.</summary>
    SendToBackground = 1 << 5,

    /// <summary>Bring the application back to the foreground.</summary>
    BringToForeground = 1 << 6,

    /// <summary>Tear down all application surfaces.</summary>
    TearDown = 1 << 7
}

/// <summary>
/// The host's application-presence service treats the workbench and AI chat as peer surfaces of one application.
/// Plugins post signals and register their surfaces; the host decides cross-window behavior.
/// </summary>
public interface IClientAppPresence
{
    /// <summary>The current application presence.</summary>
    AppPresence Presence { get; }

    /// <summary>Whether AI chat is open, derived from application presence rather than a separate visibility flag.</summary>
    bool IsAIChatOpen { get; }

    /// <summary>Post a signal from any thread. The implementation dispatches it to the UI thread.</summary>
    void Signal(AppSignal signal);

    /// <summary>
    /// Register the AI chat surface. The factory runs once on the UI thread when the surface is first needed.
    /// Dispose the returned registration when the plugin stops to remove the surface.
    /// </summary>
    IDisposable RegisterAIChatFace(Func<Control> factory);
}
