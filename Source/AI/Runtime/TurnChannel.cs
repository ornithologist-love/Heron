using Microsoft.Extensions.AI;

internal sealed record TargetAgent(string ID, string Name);

internal interface ITurnChannel
{
    string Instructions { get; }
    IChatClient CreateClient(string? model);
    ChatMessage[] Input(string text, bool first);
    void Text(string delta);
    void AssistantMessage(WebItem item)
    {
        if (item.Status == "completed" && item.Phase != "commentary") Text(item.Text);
    }
    void Reasoning(string delta) { }
    void ToolCall(string agentId, string role, FunctionCallContent call) { }
    void Account(UsageDetails usage) { }
    void Activity(string id, string title, string status, string? parent = null, string? detail = null);
    void Register(string id, string name, LiveInput input) { }
    void Unregister(string id) { }
    Task<bool> ApproveAsync(FunctionCallContent call, TargetAgent? child, CancellationToken token);
}
