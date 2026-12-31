global using static HeronAI.Sidebar.L10n;

using Heron.ClientControls.Localization;

namespace HeronAI.Sidebar;

internal static class L10n
{
    private static readonly Lazy<TextCatalog> Chinese = new(() => TextCatalog.Load(typeof(L10n).Assembly, TextCatalog.ChineseSimplified));
    private static readonly Lazy<TextCatalog> English = new(() => TextCatalog.Load(typeof(L10n).Assembly, TextCatalog.English));

    private static TextCatalog Catalog => ControlText.Catalog.Language == TextCatalog.ChineseSimplified ? Chinese.Value : English.Value;
    internal static string Tr(string key) => Catalog[key];
    internal static string Tr(string key, params object?[] args) => Catalog.Format(key, args);
}
