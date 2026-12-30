namespace Heron.ClientControls.Localization;

/// <summary>
/// Built-in labels of the shared controls. They stay in Simplified Chinese until the host that owns
/// the process opts in. Plugins running inside another host must not call <see cref="Use"/>.
/// </summary>
public static class ControlText
{
    private static TextCatalog? _catalog;

    public static TextCatalog Catalog => _catalog ??= TextCatalog.Load(typeof(ControlText).Assembly, TextCatalog.ChineseSimplified);

    /// <summary>Selects <c>system</c>, <c>zh-Hans</c> or <c>en</c> before themes and controls are created.</summary>
    public static void Use(string? setting) => _catalog = TextCatalog.Load(typeof(ControlText).Assembly, setting);

    internal static string Get(string key) => Catalog[key];
    internal static string Format(string key, params object?[] arguments) => Catalog.Format(key, arguments);
}
