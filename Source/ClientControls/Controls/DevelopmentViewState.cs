#if DEBUG
using Avalonia.Controls;

namespace Heron.ClientControls;

/// <summary>Only scalar state crosses plugin generations; never retain a view or a plugin type.</summary>
public interface IDevelopmentViewState
{
    void Capture(Dictionary<string, string> state);
    void Restore(IReadOnlyDictionary<string, string> state);
}

public sealed record EditorState(string? Text, int Start, int End, int Caret)
{
    public static EditorState Read(TextBox input) => new(input.Text, input.SelectionStart, input.SelectionEnd, input.CaretIndex);

    public void Apply(TextBox input)
    {
        input.Text = Text;
        input.CaretIndex = Caret;
        input.SelectionStart = Start;
        input.SelectionEnd = End;
    }
}
#endif
