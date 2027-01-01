using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Heron.ClientFramework;

/// <summary>Request a plugin rebuild for compiled markup and one-time registrations.</summary>
[Generator]
public sealed class PluginMarkupGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var markup = context.AdditionalTextsProvider
            .Where(file => file.Path.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase) ||
                           file.Path.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase) ||
                           file.Path.EndsWith(".hmr", StringComparison.OrdinalIgnoreCase) ||
                           file.Path.EndsWith("Module.cs", StringComparison.OrdinalIgnoreCase))
            .Select((file, token) => (file.Path, Checksum: file.GetText(token)?.GetChecksum() ?? []))
            .Collect();
        var modules = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { BaseList: { } bases } &&
                    bases.Types.Any(t => t.Type.ToString().EndsWith("IClientPluginModule", StringComparison.Ordinal)),
                static (syntax, _) => syntax.Node.WithoutTrivia().ToFullString())
            .Collect();
        context.RegisterSourceOutput(markup.Combine(modules), static (output, input) =>
        {
            var (files, registrations) = input;
            if (files.IsEmpty && registrations.IsEmpty) return;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var file in files.OrderBy(f => f.Path, StringComparer.Ordinal))
            {
                hash.AppendData(Encoding.UTF8.GetBytes(file.Path));
                hash.AppendData(file.Checksum.AsSpan());
            }
            foreach (var registration in registrations)
                hash.AppendData(Encoding.UTF8.GetBytes(registration));
            // A method delta cannot update embedded XAML or replay StartAsync. A changed interface requests an SDK
            // rebuild, keeping the next managed edit synchronized with the newly loaded MVID.
            var revision = "Markup_" + Convert.ToHexString(hash.GetHashAndReset());
            output.AddSource("PluginMarkup.g.cs", $$"""
                namespace Heron.Development;
                internal interface {{revision}} { }
                internal sealed class PluginMarkup : {{revision}} { }
                """);
        });
    }
}
