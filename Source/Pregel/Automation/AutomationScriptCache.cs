using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Heron.Pregel.Scripting;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;

namespace Heron.Pregel.Automation;

// A restore can reuse emitted code or diagnostics. The host always admits the source first.
internal sealed class AutomationScriptCache
{
    // One sequential restoration batch. Never keep metadata or provider assemblies past that batch.
    private readonly Dictionary<string, (DateTime Written, Library Library)> _libraries = new(StringComparer.Ordinal);
    private Assembly[]? _references;
    private ScriptOptions? _options;

    internal sealed record Library(string Name, string Path, Guid ModuleId);
    internal sealed record Image(string Key, Dictionary<string, string> Sources, Library[] Libraries,
        string TypeName, string Factory, byte[] Code, string? Failure = null, string[]? MissingFiles = null);

    internal Image GetImage(string stateRoot, string id, string path, string source, Assembly[] providers,
        bool restoring, CancellationToken token)
    {
        Assembly[] references = [typeof(IAutomationTemplate).Assembly, typeof(System.ComponentModel.DisplayNameAttribute).Assembly,
            typeof(Pregel).Assembly, typeof(ProcessStartInfo).Assembly, typeof(JsonElement).Assembly,
            .. AutomationRuntime.ScriptReferences, .. providers];
        var imports = AutomationRuntime.ScriptImports.ToArray();
        var key = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            path, source = Hash(source), imports, runtime = typeof(object).Module.ModuleVersionId,
            references = references.Select(a => new { a.Location, a.ManifestModule.ModuleVersionId })
        })));
        var file = Path.Combine(stateRoot, "compiled-scripts", id + ".bin");
        if (restoring && Read(file, key, token) is { } cached)
        {
            if (cached.Failure != null) throw new InvalidOperationException(cached.Failure);
            return cached;
        }

        var start = Stopwatch.GetTimestamp();
        var image = Compile(path, source, key, references, imports, token, out var failure);
        Serilog.Log.Information("[Automation] Compiled {ScriptId} in {ElapsedMs:F0} ms, success={Success}",
            id, Stopwatch.GetElapsedTime(start).TotalMilliseconds, failure == null);
        if (image != null) Write(file, image);
        if (failure != null) throw failure;
        return image!;
    }

    private static void Write(string file, Image image)
    {
        try
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(image);
            AutomationStore.WriteAtomic(file, stream =>
            {
                stream.Write(SHA256.HashData(payload));
                stream.Write(payload);
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Serilog.Log.Debug(error, "[Automation] Unable to cache script {ScriptId}", Path.GetFileNameWithoutExtension(file));
        }
    }

    private Image? Read(string file, string key, CancellationToken token)
    {
        if (!File.Exists(file)) return null;
        try
        {
            var bytes = File.ReadAllBytes(file);
            if (bytes.Length <= SHA256.HashSizeInBytes) return null;
            var payload = bytes.AsSpan(SHA256.HashSizeInBytes);
            if (!SHA256.HashData(payload).AsSpan().SequenceEqual(bytes.AsSpan(0, SHA256.HashSizeInBytes))) return null;
            var image = JsonSerializer.Deserialize<Image>(payload);
            if (image?.Key != key) return null;
            if (image.MissingFiles?.Any(File.Exists) == true) return null;
            foreach (var (path, hash) in image.Sources)
            {
                token.ThrowIfCancellationRequested();
                if (Hash(PregelScript.TransformSource(File.ReadAllText(path))) != hash) return null;
            }
            foreach (var library in image.Libraries)
            {
                token.ThrowIfCancellationRequested();
                if (ReadLibrary(library.Path) != library) return null;
            }
            return image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException or JsonException)
        {
            return null;
        }
    }

    private Library ReadLibrary(string path)
    {
        var written = File.GetLastWriteTimeUtc(path);
        if (_libraries.TryGetValue(path, out var previous) && previous.Written == written) return previous.Library;
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        var library = new Library(metadata.GetString(metadata.GetAssemblyDefinition().Name), path,
            metadata.GetGuid(metadata.GetModuleDefinition().Mvid));
        _libraries[path] = (written, library);
        return library;
    }

    private static string Hash(string source) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));

    // Keep Roslyn out of the restore path. GetCompilation resolves nested #load and #r directives for us.
    private Image? Compile(string path, string source, string key, Assembly[] references, string[] imports,
        CancellationToken token, out CompilationErrorException? failure)
    {
        var directory = Path.GetDirectoryName(path)!;
        if (_options == null || !_references!.SequenceEqual(references))
        {
            _references = references;
            _options = ScriptOptions.Default.AddReferences(references);
        }
        var options = _options.WithFilePath(path)
            .AddImports("System", "System.IO", "System.Linq", "System.Collections.Generic", "System.Threading",
                "System.Threading.Tasks", "System.Diagnostics", "Heron.Pregel", "Heron.Pregel.Tooling",
                "Heron.Pregel.Automation", "System.ComponentModel")
            .AddImports(imports)
            .WithMetadataResolver(ScriptMetadataResolver.Default.WithBaseDirectory(directory))
            .WithSourceResolver(PregelScript.SourceResolver(directory));
        var compilation = CSharpScript.Create<object>(source, options, typeof(PregelScriptGlobals)).GetCompilation();
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image, cancellationToken: token);
        failure = null;
        var sources = compilation.SyntaxTrees.Where(tree => tree.FilePath != path)
            .ToDictionary(tree => tree.FilePath, tree => Hash(tree.GetText(token).ToString()));
        if (!emitted.Success)
        {
            var errors = emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
            failure = new CompilationErrorException(string.Join(Environment.NewLine, errors.AsEnumerable()), emitted.Diagnostics);
            var missing = new HashSet<string>(StringComparer.Ordinal);
            foreach (var error in errors.Where(d => d.Id is "CS1504" or "CS0006"))
            {
                var tree = error.Location.SourceTree;
                if (tree == null) return null;
                var directive = tree.GetRoot(token).FindTrivia(error.Location.SourceSpan.Start).GetStructure();
                var name = directive switch
                {
                    LoadDirectiveTriviaSyntax load => load.File.ValueText,
                    ReferenceDirectiveTriviaSyntax reference => reference.File.ValueText,
                    _ => null
                };
                if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
                foreach (var folder in new[] { Path.GetDirectoryName(tree.FilePath)!, directory, AppContext.BaseDirectory })
                {
                    var candidate = Path.GetFullPath(name, folder);
                    missing.Add(candidate);
                    if (error.Id == "CS0006") missing.Add(candidate + ".dll");
                }
            }
            // An existing but temporarily unreadable input must be retried.
            if (missing.Any(File.Exists)) return null;
            var dependencies = compilation.References.OfType<PortableExecutableReference>()
                .Select(r => r.FilePath).OfType<string>().Distinct().ToArray();
            if (dependencies.Any(p => !File.Exists(p))) return null;
            return new(key, sources, dependencies.Select(ReadLibrary).ToArray(), "", "", [], failure.Message, [.. missing]);
        }
        var entry = compilation.GetEntryPoint(token) ?? throw new InvalidOperationException("脚本缺少入口。");
        var type = entry.ContainingNamespace.IsGlobalNamespace ? entry.ContainingType.MetadataName
            : entry.ContainingNamespace.ToDisplayString() + "." + entry.ContainingType.MetadataName;
        var libraries = compilation.References.OfType<PortableExecutableReference>()
            .Select(reference => reference.FilePath).OfType<string>().Distinct().Select(ReadLibrary).ToArray();
        return new(key, sources, libraries, type, entry.MetadataName, image.ToArray());
    }
}
