namespace HeronAI.Facade;

public sealed record AIChatTransferSession(string Provider, string SessionId, string Workspace, string Model, string Title);
public sealed record AIWorkspaceRoot(string Label, string Path);
/// <summary>One host workspace candidate pushed to the product (see HOST-INTEGRATION host control interface).</summary>
public sealed record AIWorkspaceCandidate(string Id, string Name, string Kind, string ProjectFile,
    IReadOnlyList<AIWorkspaceRoot> Roots, bool Ready, string Detail, bool AdoptSessions = false);
