using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// The offline installer handles declarations only. It never evaluates plugin code,
// reads merged MCP settings, or looks up tokens in the host's credential store.
internal static class PluginCommand
{
    private const int MaxZip = 16 * 1024 * 1024, MaxBytes = 64 * 1024 * 1024, MaxPaths = 2048;
    private const string Schema = "https://agent-plugins.org/schemas/1.0.0/";
    private const string Help = """
        --agent-plugin list [--state-dir <path>]
        --agent-plugin install <folder|file.zip> [--state-dir <path>]
        --agent-plugin enable|disable|remove <id> [--state-dir <path>]
        --agent-plugin export <id>|--directory <folder> --output <file.zip> [--state-dir <path>] [--format standard]
        """;
    private static readonly string BuiltIns = Path.Combine(AppContext.BaseDirectory, "plugins");
    private static readonly Regex InvalidPart = new(
        @"[<>:""\\|?*\x00-\x1f\x7f\ufffd]|[. ]\z|\A(?:con|prn|aux|nul|conin\$|conout\$|com[1-9¹²³]|lpt[1-9¹²³])(?:\.|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex PrivateFile = new(
        @"\A(?:\.env|\.npmrc|\.netrc|\.git|node_modules|credentials?|secrets?|tokens?|id_rsa|id_ed25519)(?:\.|\z)|\.(?:pem|key|pfx|p12|keystore)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args.Length == 0 || args.Contains("--help")) Console.WriteLine(Help);
            else Run(args);
            return Task.FromResult(0);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error switch
            {
                InvalidDataException => error.Message,
                JsonException => "Invalid plugin JSON.",
                IOException => "Cannot access plugin files. Check the path and close any running host before modifying plugins.",
                _ => "Agent Plugin operation failed."
            });
            return Task.FromResult(1);
        }
    }

    private static void Run(string[] args)
    {
        var action = args[0];
        string? target = null;
        var options = new Dictionary<string, string>();
        for (int i = 1; i < args.Length; i++)
        {
            string key = args[i];
            if (!key.StartsWith("--") && target == null) { target = key; continue; }
            if (!(key == "--state-dir" || action == "export" && key is "--output" or "--directory" or "--format")
                || ++i == args.Length || string.IsNullOrWhiteSpace(args[i]) || !options.TryAdd(key, args[i])) throw new InvalidDataException(Help);
        }

        var stateDir = Path.GetFullPath(options.GetValueOrDefault("--state-dir") ?? new WebSettings().StateDir);
        var state = Path.Combine(stateDir, "maf");
        var users = Path.Combine(state, "agent-plugins");
        var settings = Path.Combine(state, "plugins.json");
        var catalog = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "plugins.json")));
        var names = catalog.GetProperty("plugins").EnumerateArray().ToDictionary(
            entry => entry.GetProperty("name").GetString()!, entry => entry.GetProperty("kind").GetString() == "agent",
            StringComparer.OrdinalIgnoreCase);
        string Source(string id)
        {
            ValidID(id);
            if (!names.TryGetValue(id, out var agent))
            {
                var path = Plain(Path.Combine(users, id));
                return Directory.Exists(path) ? path : Plain(Path.Combine(stateDir, "dsh", "agent-plugins", id));
            }
            if (!agent) throw new InvalidDataException("Host content is not an Agent Plugin.");
            return Plain(Path.Combine(BuiltIns, id));
        }

        if (action == "list" && target == null)
        {
            Console.WriteLine(JsonSerializer.Serialize(new PluginCatalog(stateDir).Describe(), Bridge.Json));
            return;
        }
        if (action == "export")
        {
            var directory = options.GetValueOrDefault("--directory");
            if ((directory == null) == (target == null) || !options.TryGetValue("--output", out var output)
                || !output.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                || options.GetValueOrDefault("--format", "standard") != "standard") throw new InvalidDataException(Help);
            var package = Package.Load(directory == null ? Source(target!) : Plain(directory),
                directory == null && names.ContainsKey(target!), allowZip: false);
            if (target != null && package.Name != target) throw new InvalidDataException("Plugin name mismatch.");
            package.Export(Plain(output));
            Console.WriteLine(Path.GetFullPath(output));
            return;
        }
        if (target == null || action is not ("install" or "remove" or "enable" or "disable")) throw new InvalidDataException(Help);

        var owner = Plain(Path.Combine(state, "web", "owner"));
        Directory.CreateDirectory(Path.GetDirectoryName(owner)!);
        using var lease = new FileStream(owner, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        if (action is "enable" or "disable")
        {
            ValidID(target);
            var plugins = new PluginCatalog(stateDir);
            plugins.Enable(target, action == "enable");
            Console.WriteLine(JsonSerializer.Serialize(new { name = target, action, enabled = action == "enable" }));
            return;
        }
        var install = action == "install" ? Package.Load(Plain(target), false, allowZip: true) : null;
        var name = install?.Name ?? target;
        ValidID(name);
        if (names.ContainsKey(name) || Directory.Exists(Path.Combine(BuiltIns, name)))
            throw new InvalidDataException("Built-in plugins are read-only.");
        var destination = Plain(Path.Combine(users, name));
        if (install != null)
        {
            var present = new PluginCatalog(stateDir).Describe();
            if (Directory.Exists(destination) || present.Any(p => p.Name == name))
                throw new InvalidDataException("Plugin already installed.");
        }
        else
        {
            if (Manifest(ReadManifest(Plain(Path.Combine(destination, "plugin.json")))).Name != name)
                throw new InvalidDataException("Plugin name mismatch.");
            // Validate the removal tree before any recursive operation.
            foreach (var _ in Walk(destination)) { }
        }
        var flags = TurnStore.Read<Dictionary<string, bool>>(Plain(settings)) ?? [];
        flags[name] = false; // A reinstall must never inherit an earlier grant.
        Plain(settings + ".tmp");
        TurnStore.Write(settings, flags);
        if (install == null) Directory.Delete(destination, recursive: true);
        else install.Publish(stateDir, users, destination);
        Console.WriteLine(JsonSerializer.Serialize(new { name, action, enabled = false }));
    }

    private static string Plain(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        for (string? part = full; part != null; part = Path.GetDirectoryName(part))
        {
            var attrs = new FileInfo(part).Attributes;
            if (attrs != (FileAttributes)(-1) && attrs.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Plugin paths must not use links.");
        }
        return full;
    }

    private static IEnumerable<FileSystemInfo> Walk(string root)
    {
        foreach (var file in new DirectoryInfo(root).EnumerateFileSystemInfos())
        {
            if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException("Plugins must not contain links or devices.");
            yield return file;
            if (file is DirectoryInfo) foreach (var child in Walk(file.FullName)) yield return child;
        }
    }

    private static void ValidID(string name)
    {
        if (!Regex.IsMatch(name, @"\A(?!.*(?:--|\.\.))[a-z0-9](?:[a-z0-9.-]{0,62}[a-z0-9])?\z") || InvalidPart.IsMatch(name))
            throw new InvalidDataException("Invalid Agent Plugin name.");
    }

    private static byte[] ReadManifest(string path)
    {
        if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException("Plugin manifest too large.");
        return File.ReadAllBytes(path);
    }

    private static JsonElement Parse(byte[] data, string type)
    {
        if (data.Length > 1024 * 1024) throw new InvalidDataException("Plugin manifest too large.");
        var item = JsonSerializer.Deserialize<JsonElement>(Encoding.UTF8.GetString(data).TrimStart('\uFEFF'));
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("$schema", out var schema)
            || schema.GetString() != Schema + type + ".schema.json") throw new InvalidDataException("Expected Agent Plugins 1.0.0.");
        CheckFields(item);
        return item;
    }

    private static void CheckFields(JsonElement item)
    {
        if (item.ValueKind == JsonValueKind.Array)
            foreach (var entry in item.EnumerateArray()) CheckFields(entry);
        if (item.ValueKind != JsonValueKind.Object) return;
        var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in item.EnumerateObject())
        {
            if (!fields.Add(entry.Name) || Regex.IsMatch(entry.Name,
                @"(?:password|secret|token|api[-_]?key|authorization|cookie|credentials?)\z", RegexOptions.IgnoreCase))
                throw new InvalidDataException("Duplicate key or embedded credential in plugin metadata.");
            CheckFields(entry.Value);
        }
    }

    private static (string Name, string? Version) Manifest(byte[] data)
    {
        var item = Parse(data, "plugin");
        if (item.EnumerateObject().Any(p => p.Name is not ("$schema" or "name" or "version" or "description" or "author"
            or "homepage" or "repository" or "license" or "keywords" or "extensions")))
            throw new InvalidDataException("Unsupported plugin.json field.");
        var name = item.GetProperty("name").GetString()!;
        ValidID(name);
        return (name, item.TryGetProperty("version", out var version) ? version.GetString() : null);
    }

    private static void ValidateMCP(byte[] data)
    {
        var item = Parse(data, "mcp");
        if (item.EnumerateObject().Any(p => p.Name is not ("$schema" or "mcpServers")))
            throw new InvalidDataException("Unsupported mcp.json field.");
        foreach (var server in item.GetProperty("mcpServers").EnumerateObject())
        {
            var spec = server.Value;
            if (spec.EnumerateObject().Any(p => p.Name is not ("type" or "url"))
                || spec.GetProperty("type").GetString() is not ("streamable-http" or "sse")
                || !Uri.TryCreate(spec.GetProperty("url").GetString(), UriKind.Absolute, out var url)
                || url.UserInfo != "" || url.Fragment != "" || url.Query != ""
                || !(url.Scheme == "https" || url.Scheme == "http" && url.IsLoopback))
                throw new InvalidDataException("Only credential-free remote MCP declarations are supported. Configure trusted local commands separately.");
        }
    }

    private sealed class Package
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string Original, bool Directory, bool Explicit)> _paths = new(StringComparer.OrdinalIgnoreCase);
        private long _total;
        public string Name { get; private set; } = "";

        public static Package Load(string path, bool bundled, bool allowZip)
        {
            var result = new Package();
            if (Directory.Exists(path))
            {
                foreach (var file in Walk(path))
                {
                    var key = Path.GetRelativePath(path, file.FullName).Replace(Path.DirectorySeparatorChar, '/');
                    if (bundled && key == "agent-plugin.json") key = "plugin.json";
                    var regular = file as FileInfo;
                    result.Add(key, regular == null, regular?.Length ?? 0, () => regular!.OpenRead());
                }
            }
            else
            {
                if (!allowZip || !path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Expected a plugin folder or ZIP.");
                using var stream = File.OpenRead(path);
                if (stream.Length > MaxZip) throw new InvalidDataException("ZIP exceeds 16 MiB.");
                using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
                foreach (var entry in zip.Entries)
                {
                    var directory = entry.FullName.EndsWith('/');
                    var mode = (entry.ExternalAttributes >> 16) & 0xf000;
                    if ((entry.ExternalAttributes & 0x400) != 0 || entry.IsEncrypted
                        || mode != 0 && mode != (directory ? 0x4000 : 0x8000) || directory && entry.Length != 0)
                        throw new InvalidDataException("Unsupported or linked ZIP entry.");
                    result.Add(directory ? entry.FullName[..^1] : entry.FullName, directory, entry.Length, entry.Open, entry.Crc32);
                }
            }
            result.Validate();
            return result;
        }

        private void Add(string key, bool directory, long size, Func<Stream> open, uint? crc = null)
        {
            if (key.Length > 512 || size < 0 || size > MaxBytes - _total)
                throw new InvalidDataException("Plugin exceeds path or size limits.");
            _total += size;
            var parts = key.Split('/');
            for (int i = 0; i < parts.Length; i++)
            {
                var part = parts[i];
                if (part.Length == 0 || InvalidPart.IsMatch(part) || PrivateFile.IsMatch(part))
                    throw new InvalidDataException("Unsafe or private plugin path.");
                var path = string.Join('/', parts, 0, i + 1);
                var leaf = i == parts.Length - 1;
                var folder = !leaf || directory;
                var normalized = path.Normalize();
                if (_paths.TryGetValue(normalized, out var existing))
                {
                    if (path != existing.Original || !folder || !existing.Directory || leaf && existing.Explicit)
                        throw new InvalidDataException("Conflicting plugin paths.");
                    if (!leaf) continue;
                }
                _paths[normalized] = (path, folder, leaf);
                if (_paths.Count > MaxPaths) throw new InvalidDataException("Plugin exceeds 2,048 paths.");
            }
            if (directory) return;
            using var input = open();
            var bytes = new byte[(int)size];
            input.ReadExactly(bytes);
            if (input.ReadByte() != -1 || crc != null && Checksum(bytes) != crc)
                throw new InvalidDataException("Corrupt or oversized plugin entry.");
            _files.Add(key, bytes);
        }

        // ZipArchive on .NET 8 exposes the recorded CRC but does not verify it while reading.
        private static uint Checksum(byte[] bytes)
        {
            var crc = uint.MaxValue;
            foreach (byte b in bytes)
            {
                crc ^= b;
                for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
            }
            return ~crc;
        }

        private void Validate()
        {
            // Standard archives can contain a single enclosing folder.
            if (!_files.ContainsKey("plugin.json") && _files.Count != 0)
            {
                var prefix = _files.Keys.First().Split('/')[0] + "/";
                if (_files.Keys.All(path => path.StartsWith(prefix, StringComparison.Ordinal)))
                    foreach (var key in _files.Keys.ToArray())
                    {
                        _files.Add(key[prefix.Length..], _files[key]);
                        _files.Remove(key);
                    }
            }
            if (!_files.TryGetValue("plugin.json", out var manifest)) throw new InvalidDataException("Missing plugin.json.");
            Name = Manifest(manifest).Name;
            if (_files.TryGetValue("mcp.json", out var mcp)) ValidateMCP(mcp);
            if (_files.TryGetValue("agent-roles.json", out var roles)) AgentCatalog.ValidatePlugin(roles);
            foreach (var key in _files.Keys)
            {
                if (key is "plugin.json" or "agent-roles.json" or "mcp.json" or "README.md" or "skills/README.md" or "LICENSE" or "LICENSE.md"
                    || key.StartsWith("assets/", StringComparison.Ordinal)) continue;
                var parts = key.Split('/');
                if (parts.Length < 3 || parts[0] != "skills" || !Regex.IsMatch(parts[1], @"\A(?!.*--)[a-z0-9](?:[a-z0-9-]{0,62}[a-z0-9])?\z")
                    || !_files.ContainsKey("skills/" + parts[1] + "/SKILL.md"))
                    throw new InvalidDataException("Only standard Agent Plugin files and skills are supported.");
            }
        }

        public void Publish(string stateDir, string users, string destination)
        {
            Directory.CreateDirectory(users);
            var stage = Directory.CreateDirectory(Path.Combine(stateDir, "maf", ".install-" + Guid.NewGuid().ToString("N"))).FullName;
            try
            {
                foreach (var (key, bytes) in _files)
                {
                    var path = Path.Combine(stage, key);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    file.Write(bytes);
                }
                Directory.Move(stage, destination);
                // The host lock prevents Web activation while checking collisions and extension metadata.
                try { _ = new PluginCatalog(stateDir); }
                catch { Directory.Move(destination, stage); throw; }
            }
            finally { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
        }

        public void Export(string output)
        {
            var pending = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var archive = ZipFile.Open(pending, ZipArchiveMode.Create))
                    foreach (var (key, bytes) in _files)
                    {
                        using var stream = archive.CreateEntry(key).Open();
                        stream.Write(bytes);
                    }
                if (new FileInfo(pending).Length > MaxZip) throw new InvalidDataException("ZIP exceeds 16 MiB.");
                File.Move(pending, output);
            }
            finally { if (File.Exists(pending)) File.Delete(pending); }
        }
    }
}
