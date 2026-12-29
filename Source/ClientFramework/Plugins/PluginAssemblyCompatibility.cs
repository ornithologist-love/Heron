using System.Reflection;

namespace Heron.ClientFramework.Plugins;

/// <summary>One identity policy for shared managed files during assembly and for live resolution.</summary>
internal static class PluginAssemblyCompatibility
{
    internal static bool CanShare(AssemblyName requested, AssemblyName host,
        IEnumerable<string>? patchPrefixes = null, IReadOnlyDictionary<string, string>? reviewedPairs = null)
    {
        if (string.Equals(requested.FullName, host.FullName, StringComparison.OrdinalIgnoreCase)) return true;
        if (requested.Name is not { } name || !string.Equals(name, host.Name, StringComparison.OrdinalIgnoreCase)
            || requested.Version is not { } from || host.Version is not { } to || to < from
            || !string.Equals(requested.CultureName ?? "", host.CultureName ?? "", StringComparison.OrdinalIgnoreCase)
            || !requested.GetPublicKeyToken().AsSpan().SequenceEqual(host.GetPublicKeyToken())) return false;

        // Some runtime-pack assets are replaced by a NuGet dependency in self-contained builds.
        // Only these signed SDK dependencies can roll forward across the supported .NET versions.
        if (from.Major >= 8 && to.Major <= 11 && string.IsNullOrEmpty(requested.CultureName)
            && IsFrameworkDependency(name, requested.GetPublicKeyToken())) return true;

        if (from.Major != to.Major) return false;
        if (from.Minor == to.Minor &&
            patchPrefixes?.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) == true)
            return true;
        return reviewedPairs != null && reviewedPairs.TryGetValue(requested.FullName, out var approved)
            && string.Equals(approved, host.FullName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFrameworkDependency(string name, byte[]? token)
    {
        if (token is not { Length: 8 }) return false;
        var expected = name switch
        {
            "System.Collections.Immutable" or "System.Reflection.Metadata" => "B03F5F7F11D50A3A",
            "System.Text.Json" or "System.Text.Encodings.Web" or "System.Diagnostics.DiagnosticSource"
                or "System.IO.Pipelines" => "CC7B13FFCD2DDD51",
            "Microsoft.Extensions.DependencyInjection" or "Microsoft.Extensions.DependencyInjection.Abstractions"
                or "Microsoft.Extensions.Logging" or "Microsoft.Extensions.Logging.Abstractions"
                or "Microsoft.Extensions.Options" or "Microsoft.Extensions.Primitives" => "ADB9793829DDAE60",
            _ => null
        };
        return expected != null && Convert.ToHexString(token) == expected;
    }
}
