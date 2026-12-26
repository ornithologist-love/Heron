using System.Runtime.InteropServices;

namespace Heron.ClientControls.Text;

/// <summary>Semantic token categories returned by the shared native Tree-sitter syntax engine (ABI v1).</summary>
public enum SyntaxTokenKind : uint
{
    Keyword = 1,
    String = 2,
    StringSpecial = 3,
    Escape = 4,
    Comment = 5,
    Number = 6,
    Constant = 7,
    Function = 8,
    Type = 9,
    Parameter = 10,
    Property = 11,
    Operator = 12,
    Punctuation = 13,
    Tag = 14,
    Attribute = 15,
    Namespace = 16,
    Label = 17,
    Heading = 18
}

/// <summary>Half-open UTF-16 token range in a .NET string produced by <see cref="TextSyntax"/>.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct SyntaxSpan(int Start, int End, SyntaxTokenKind Kind);

/// <summary>Public entry point for the shared optional native Tree-sitter syntax engine.</summary>
public static class TextSyntax
{
    public static bool IsNativeAvailable => NativeSyntax.IsAvailable;
    public static string? LanguageForPath(string? path) => NativeSyntax.ForPath(path);
    public static string? LanguageForFence(string? language) => NativeSyntax.ForFence(language);
    public static SyntaxSpan[]? Highlight(string language, string source) => NativeSyntax.Parse(language, source);
    public static string? BrushKey(SyntaxTokenKind kind) => NativeSyntax.BrushKey(kind);
}
