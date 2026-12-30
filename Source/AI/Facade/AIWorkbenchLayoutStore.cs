using System.Text;
using System.Text.Json;

namespace HeronAI.Facade;

/// <summary>
/// Persists the desktop client's workbench layout document under the host's
/// local data directory so layouts survive Sidecar dynamic-port restarts and
/// stay decoupled from Sidecar state (ready for future native HWND windows).
/// </summary>
internal sealed class AIWorkbenchLayoutStore
{
    private const int MaxPayloadBytes = 1024 * 1024;
    private readonly object _gate = new();
    private readonly string _filePath;

    internal AIWorkbenchLayoutStore(string localRootDirectory, string fileName = "workbench-layout.v1.json")
    {
        _filePath = Path.Combine(Path.GetFullPath(localRootDirectory), fileName);
    }

    internal string? Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_filePath)) return null;
                var info = new FileInfo(_filePath);
                if (info.Length is <= 0 or > MaxPayloadBytes) return null;
                var text = File.ReadAllText(_filePath, Encoding.UTF8);
                using var doc = JsonDocument.Parse(text);
                return doc.RootElement.ValueKind == JsonValueKind.Object ? text : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }
    }

    internal bool Save(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return false;
        var text = payload.GetRawText();
        if (Encoding.UTF8.GetByteCount(text) > MaxPayloadBytes) return false;
        lock (_gate)
        {
            try
            {
                var directory = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                var tempPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tempPath, text, new UTF8Encoding(false));
                File.Move(tempPath, _filePath, overwrite: true);
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
