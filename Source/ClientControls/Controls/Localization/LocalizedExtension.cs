using Avalonia.Markup.Xaml;

namespace Heron.ClientControls.Localization;

/// <summary>Explicit catalog source keeps keys local even when multiple plugins share a window.</summary>
public sealed class LocalizedExtension(string key) : MarkupExtension
{
    public TextCatalog Catalog { get; set; } = null!;

    public override object ProvideValue(IServiceProvider serviceProvider) =>
        (Catalog ?? throw new InvalidOperationException("Localized requires a Catalog."))[key];
}
