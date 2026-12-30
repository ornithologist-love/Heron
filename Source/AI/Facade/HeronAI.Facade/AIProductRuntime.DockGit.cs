using System.Text.Json.Nodes;

namespace HeronAI.Facade;

public sealed partial class AIProductRuntime
{
    public Task<JsonNode> DockGitAsync(string method, object args, CancellationToken token = default)
    {
        if (method is not ("git.graph" or "git.commit-files" or "git.commit-diff" or "git.show"))
            throw new ArgumentOutOfRangeException(nameof(method));
        return SettingsAsync("sidebar/" + method, token, HttpMethod.Post, args);
    }
}
