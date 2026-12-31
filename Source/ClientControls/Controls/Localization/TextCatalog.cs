using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;

#if HERON_INTERNAL_TEXT_CATALOG
namespace Heron.ClientControls.Localization.Embedded;
#else
namespace Heron.ClientControls.Localization;
#endif

#if HERON_INTERNAL_TEXT_CATALOG
internal
#else
public
#endif
readonly record struct TextEntry(string Key, string? English, string? ChineseSimplified);

/// <summary>Immutable, scoped to one application or feature. Never changes thread culture.</summary>
#if HERON_INTERNAL_TEXT_CATALOG
internal
#else
public
#endif
sealed class TextCatalog
{
    public const string SystemLanguage = "system";
    public const string English = "en";
    public const string ChineseSimplified = "zh-Hans";

    private readonly FrozenDictionary<string, string> _texts;
    public string Language { get; }
    public CultureInfo FormatCulture { get; }

    public TextCatalog(string? setting, IEnumerable<TextEntry> entries)
    {
        Language = ResolveLanguage(setting, CultureInfo.CurrentUICulture);
        var chinese = Language == ChineseSimplified;
        var current = CultureInfo.CurrentCulture;
        FormatCulture = current.TwoLetterISOLanguageName == (chinese ? "zh" : "en")
            ? CultureInfo.ReadOnly(current)
            : CultureInfo.GetCultureInfo(chinese ? "zh-CN" : "en-US");

        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(entry.Key);
            var text = chinese ? entry.ChineseSimplified ?? entry.English : entry.English ?? entry.ChineseSimplified;
            if (text is null) throw new InvalidDataException($"Missing translations for '{entry.Key}'.");
            if (!texts.TryAdd(entry.Key, text)) throw new InvalidDataException($"Duplicate text key '{entry.Key}'.");
        }
        _texts = texts.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public static string ResolveLanguage(string? setting, CultureInfo systemLanguage) => setting switch
    {
        English or ChineseSimplified => setting,
        _ => systemLanguage.TwoLetterISOLanguageName == "zh" ? ChineseSimplified : English
    };

    public string? Find(string key) => _texts.GetValueOrDefault(key);
    public string this[string key] => Find(key) ?? key;
    public string Format(string key, params object?[] arguments) =>
        Find(key) is { } text ? string.Format(FormatCulture, text, arguments) : key;

    /// <summary>Load only the selected language. Explicit names refer to the source catalogs.</summary>
    public static TextCatalog Load(Assembly assembly, string? setting, params string[] resources)
    {
        var language = ResolveLanguage(setting, CultureInfo.CurrentUICulture);
        var suffix = "." + language + ".htbl";
        var names = resources.Length == 0
            ? assembly.GetManifestResourceNames().Where(name => name.StartsWith("I18n.", StringComparison.Ordinal)
                && name.EndsWith(suffix, StringComparison.Ordinal)).ToArray()
            : resources.Select(name => Path.ChangeExtension(name, suffix)).ToArray();
        if (names.Length == 0)
            throw new InvalidOperationException($"No {language} language tables in {assembly.GetName().Name}.");
        return new TextCatalog(language, names.SelectMany(name => Read(assembly, name)));
    }

    private static IEnumerable<TextEntry> Read(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name) ?? throw new FileNotFoundException(name);
        using var reader = new BinaryReader(stream);
        if (reader.ReadString() != "HT1") throw new InvalidDataException($"Unknown language table: {name}");
        int count = reader.ReadInt32();
        for (int i = 0; i < count; i++)
        {
            var key = reader.ReadString();
            var text = reader.ReadString();
            yield return new TextEntry(key, text, text);
        }
        if (count < 0 || stream.Position != stream.Length) throw new InvalidDataException($"Invalid language table: {name}");
    }
}
