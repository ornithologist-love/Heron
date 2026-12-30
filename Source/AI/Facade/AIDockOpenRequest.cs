namespace HeronAI.Facade;

/// <summary>A conversation-side request to open a tab in the native desktop dock.</summary>
public sealed record AIDockOpenRequest(
    string Type,
    string? Title,
    string? Path,
    string? Url,
    string? Id,
    string? SessionId,
    int? Line);
