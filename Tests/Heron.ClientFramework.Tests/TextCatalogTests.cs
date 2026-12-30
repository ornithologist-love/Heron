using System.Globalization;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Heron.ClientControls.Localization;
using Xunit;

namespace Heron.ClientFramework.Tests;

public sealed partial class LocalizedView : TextBlock
{
    public static TextCatalog Texts { get; } = TextCatalog.Load(typeof(LocalizedView).Assembly, "zh-Hans");
    public LocalizedView() => AvaloniaXamlLoader.Load(this);
}

[Anchor("Docs/client-controls.md#localization")]
public sealed class TextCatalogTests
{
    [Fact]
    public void MarkupUsesTheProvidedCatalog() => Assert.Equal("Sample", new LocalizedView().Text);

    [Theory]
    [InlineData("system", "zh-CN", "zh-Hans")]
    [InlineData("system", "de-DE", "en")]
    [InlineData("en", "zh-CN", "en")]
    [InlineData("zh-Hans", "en-US", "zh-Hans")]
    public void LanguageChoiceIsExplicitOrFollowsSystem(string setting, string system, string expected) =>
        Assert.Equal(expected, TextCatalog.ResolveLanguage(setting, CultureInfo.GetCultureInfo(system)));

    [Fact]
    public void BuiltInControlTextDefaultsToChineseAndCoversBothLanguages()
    {
        Assert.Equal(TextCatalog.ChineseSimplified, ControlText.Catalog.Language);
        var assembly = typeof(ControlText).Assembly;
        Assert.DoesNotContain("I18n.controls.json", assembly.GetManifestResourceNames());
        var en = TextCatalog.Load(assembly, "en");
        var zh = TextCatalog.Load(assembly, "zh-Hans");
        using var stream = typeof(TextCatalogTests).Assembly.GetManifestResourceStream("Expected.controls.json")!;
        using var document = System.Text.Json.JsonDocument.Parse(stream);
        foreach (var entry in document.RootElement.EnumerateObject())
        {
            Assert.Equal(entry.Value.GetProperty("en").GetString(), en[entry.Name]);
            Assert.Equal(entry.Value.GetProperty("zh-Hans").GetString(), zh[entry.Name]);
            Assert.False(string.IsNullOrEmpty(entry.Value.GetProperty("en").GetString()), entry.Name);
            Assert.False(string.IsNullOrEmpty(entry.Value.GetProperty("zh-Hans").GetString()), entry.Name);
        }
        Assert.Equal("Copy", TextCatalog.Load(assembly, "en")["edit.copy"]);
    }

    [Fact]
    public void EmbeddedCatalogsAreIndependentAndDoNotChangeHostCulture()
    {
        var culture = CultureInfo.CurrentCulture;
        var ui = CultureInfo.CurrentUICulture;
        var assembly = typeof(TextCatalogTests).Assembly;
        var zh = TextCatalog.Load(assembly, "zh-Hans");
        var en = TextCatalog.Load(assembly, "en", "I18n.Sample.json");
        Assert.Equal("大小 " + 12.ToString("N1", zh.FormatCulture), zh.Format("sample.size", 12));
        Assert.Equal("Size {0:N1}", en["sample.size"]);
        Assert.Equal("Sample", zh["sample.partial"]);
        Assert.Equal("missing", zh["missing"]);
        Assert.Same(culture, CultureInfo.CurrentCulture);
        Assert.Same(ui, CultureInfo.CurrentUICulture);
        Assert.Throws<InvalidDataException>(() =>
            TextCatalog.Load(assembly, "en", "I18n.Sample.json", "I18n.Sample.json"));
    }
}
