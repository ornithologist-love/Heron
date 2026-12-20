using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Heron.ClientFramework.Plugins;

internal sealed record BuildReceipt(string Input, string Output)
{
    internal static bool Matches(string path, string input, Func<string> output)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var receipt = JsonSerializer.Deserialize<BuildReceipt>(File.ReadAllText(path));
            return receipt?.Input == input && receipt.Output == output();
        }
        catch (Exception e) when (e is JsonException or FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    internal void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal static string Digest(IEnumerable<(string Label, string File)> files, string context)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendText(hash, context);
        foreach (var (label, file) in files.OrderBy(pair => pair.Label, StringComparer.Ordinal))
            AppendFile(hash, label.Replace('\\', '/'), file);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static void AppendOptionalFile(IncrementalHash hash, string label, string file)
    {
        AppendText(hash, File.Exists(file) ? "present" : "absent");
        if (File.Exists(file)) AppendFile(hash, label, file);
        else AppendText(hash, label);
    }

    internal static void AppendFile(IncrementalHash hash, string label, string file)
    {
        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Build input/output links are not supported: " + file);
        AppendText(hash, label);
        using var stream = File.OpenRead(file);
        hash.AppendData(BitConverter.GetBytes(stream.Length));
        hash.AppendData(SHA256.HashData(stream));
    }

    internal static void AppendText(IncrementalHash hash, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        hash.AppendData(BitConverter.GetBytes(bytes.Length));
        hash.AppendData(bytes);
    }
}
