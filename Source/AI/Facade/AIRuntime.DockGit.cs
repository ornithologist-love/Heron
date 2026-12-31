using System.Text.Json.Nodes;

namespace HeronAI.Facade;

public sealed partial class AIRuntime
{
    public Task<JsonNode> DockGitAsync(string method, object args, CancellationToken token = default)
    {
        if (method is not ("git.repositories" or "git.status" or "git.diff" or
            "git.graph" or "git.commit-files" or "git.commit-diff" or "git.show"))
            throw new ArgumentOutOfRangeException(nameof(method));
        return SettingsAsync("sidebar/" + method, token, HttpMethod.Post, args);
    }
}
