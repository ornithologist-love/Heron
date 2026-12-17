namespace Heron.ClientFramework.Abstractions;

/// <summary>Minimal host capability for transferring an automation conversation into an AI frontend.</summary>
public interface IAIAutomationChat
{
    bool IsActive { get; }
    IDisposable RegisterChat(Func<AIAutomationChatSession, string, CancellationToken, Task> open);
}

/// <summary>Stable session metadata passed from the host automation service to an AI plugin.</summary>
public sealed record AIAutomationChatSession(string Provider, string SessionId, string Workspace, string Model, string Title);
