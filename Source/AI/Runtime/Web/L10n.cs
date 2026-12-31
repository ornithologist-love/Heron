global using static L10n;
using Heron.ClientControls.Localization;

internal static class L10n
{
    private static readonly Lazy<TextCatalog> Chinese = new(() => TextCatalog.Load(typeof(L10n).Assembly, TextCatalog.ChineseSimplified));
    private static readonly Lazy<TextCatalog> English = new(() => TextCatalog.Load(typeof(L10n).Assembly, TextCatalog.English));

    // Keep the host preference live for long-running socket requests. Never change process culture.
    internal static readonly AsyncLocal<Func<bool>?> UsesEnglish = new();
    private static TextCatalog Catalog => UsesEnglish.Value?.Invoke() == true ? English.Value : Chinese.Value;
    internal static string Tr(string key) => Catalog[key];
    internal static string Tr(string key, params object?[] args) => Catalog.Format(key, args);
}
