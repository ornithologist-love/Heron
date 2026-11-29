using Avalonia;
using Avalonia.Automation;
using Avalonia.Data;
using Avalonia.Data.Converters;

namespace Heron.ClientControls;

internal static class AutomationNameFallback
{
    private static readonly FuncMultiValueConverter<object?, string?> FirstLabel =
        new((IEnumerable<object?> values) => values.OfType<string>()
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)));

    // Bind below style and local values so caller names, including bindings, always win.
    public static void Bind(AvaloniaObject control, params AvaloniaProperty[] sources)
    {
        var fallback = new MultiBinding
        {
            Priority = BindingPriority.Inherited,
            Converter = FirstLabel,
        };
        foreach (var source in sources)
            fallback.Bindings.Add(control.GetObservable(source).ToBinding());

        control.Bind(AutomationProperties.NameProperty, fallback);
    }
}
