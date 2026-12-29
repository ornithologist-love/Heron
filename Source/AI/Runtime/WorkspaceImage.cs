using Microsoft.Extensions.AI;

// Tool results are journalled and shown to the user. Supply the image separately to
// model requests so the journal and transcript only carry file metadata.
internal sealed class WorkspaceImage(string workspace, string[] members, Action<string, string, string, byte[]>? preview = null, BrowserRun? desktop = null, bool fullAccess = false)
{
    private const int MaxBytes = 8 * 1024 * 1024;
    private readonly List<AIContent> _pending = [];
    private int _bytes;
    private DataContent? _last = desktop?.PreviousFrame();

    public AIFunction Tool() => AIFunctionFactory.Create(View, name: "view_image",
        description: (fullAccess
            ? "Read image pixels directly from a local file on the target computer, including absolute paths outside the workspace. Do not copy the file."
            : "Read image pixels from a file in the workspace.") +
            " Supports PNG, JPEG, GIF or WebP. Up to 8 images and 8 MiB total per step.");

    private string Resolve(string path)
    {
        var input = path.Replace('\\', '/');
        if (input.StartsWith("./", StringComparison.Ordinal)) input = input[2..];
        if (fullAccess && Path.IsPathFullyQualified(input))
        {
            if (input.StartsWith("//", StringComparison.Ordinal) ||
                (OperatingSystem.IsWindows() && input.AsSpan(2).Contains(':')))
                throw new UnauthorizedAccessException();
            return Path.GetFullPath(input);
        }
        if (input.Split('/').Any(p => p.ToLowerInvariant() is ".git" or ".codex" or ".agents"))
            throw new UnauthorizedAccessException();
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var member in members)
        {
            var prefix = WorkspaceFileStore.Prefix(member) + "/";
            if (input.StartsWith(prefix, comparison)) return WorkspaceFiles.Resolve(member, input[prefix.Length..]);
            if (input.StartsWith(Path.TrimEndingDirectorySeparator(member).Replace('\\', '/') + "/", comparison))
                return WorkspaceFiles.Resolve(member, input);
        }
        if (fullAccess && !Path.IsPathRooted(input) && !input.Contains(':'))
            return Path.GetFullPath(input, workspace);
        return WorkspaceFiles.Resolve(workspace, input);
    }

    private static string? MediaType(ReadOnlySpan<byte> data)
    {
        if (data is [0x89, 0x50, 0x4e, 0x47, 13, 10, 26, 10, ..]) return "image/png";
        if (data is [0xff, 0xd8, 0xff, ..]) return "image/jpeg";
        if (data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8)) return "image/gif";
        if (data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8)) return "image/webp";
        return null;
    }

    private async Task<string> View(string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path)) return "Specify a workspace image path.";
        try
        {
            using var handle = WorkspaceFiles.OpenRegularFile(Resolve(path));
            var length = RandomAccess.GetLength(handle);
            if (length is <= 0 or > MaxBytes) return "Image is empty or larger than 8 MiB.";
            var data = new byte[(int)length];
            using var stream = new FileStream(handle, FileAccess.Read);
            await stream.ReadExactlyAsync(data, cancellationToken);
            return Attach(path, data, out _);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return fullAccess ? "Cannot open this local image. Check the target path and file permissions."
                : "Cannot read image. Use a regular file inside the workspace.";
        }
    }

    internal string Attach(string path, byte[] data, out bool attached)
    {
        attached = false;
        if (MediaType(data) is not { } type) return "Expected PNG, JPEG, GIF or WebP image data.";
        lock (_pending)
        {
            if (_pending.Count >= 16 || _bytes + data.Length > MaxBytes) return "Image limit reached. Try again next step.";
            var label = $"Image {_pending.Count / 2 + 1}";
            var image = new DataContent(data, type);
            _pending.Add(new TextContent($"{label}: actual pixels from the tool. Read the image below, not just the metadata."));
            _pending.Add(image);
            if (desktop != null)
            {
                _last = image;
                desktop.RememberFrame(image);
            }
            _bytes += data.Length;
            attached = true;
            if (preview != null && FunctionInvokingChatClient.CurrentContext?.CallContent.CallId is { } id)
            {
                try { preview(id, path, type, data); } catch (IOException) { /* Model input does not depend on preview storage. */ }
            }
            return $"{label} attached to model input ({type}, {data.Length} bytes)";
        }
    }

    internal ChatMessage? Take()
    {
        lock (_pending)
        {
            if (_pending.Count == 0)
                return _last == null ? null : new ChatMessage(ChatRole.User,
                    [new TextContent("Last observed image, not a live feed. If the UI may have changed, take a new screenshot before acting."), _last]);
            var message = new ChatMessage(ChatRole.User, [.. _pending]);
            _pending.Clear();
            _bytes = 0;
            return message;
        }
    }
}
