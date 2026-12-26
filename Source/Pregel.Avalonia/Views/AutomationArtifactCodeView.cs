using Avalonia;
using Heron.ClientControls.Text;

namespace Heron.Pregel.Avalonia.Views;

/// <summary>Native read-only artifact source preview using the shared text and syntax surface.</summary>
public sealed class AutomationArtifactCodeView : TextCanvas
{
    public static readonly StyledProperty<string?> SourceTextProperty =
        AvaloniaProperty.Register<AutomationArtifactCodeView, string?>(nameof(SourceText));
    public static readonly StyledProperty<string?> FileExtensionProperty =
        AvaloniaProperty.Register<AutomationArtifactCodeView, string?>(nameof(FileExtension));
    private bool _initialized;

    public string? SourceText { get => GetValue(SourceTextProperty); set => SetValue(SourceTextProperty, value); }
    public string? FileExtension { get => GetValue(FileExtensionProperty); set => SetValue(FileExtensionProperty, value); }

    public AutomationArtifactCodeView()
    {
        WordWrap = true;
        _initialized = true;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (!_initialized) return;
        if (change.Property == SourceTextProperty)
        {
            Text = SourceText ?? "";
            ScrollToHome();
        }
        else if (change.Property == FileExtensionProperty)
        {
            SyntaxFileName = FileExtension;
        }
    }
}
