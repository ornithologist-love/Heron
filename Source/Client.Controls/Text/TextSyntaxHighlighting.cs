using System.Xml;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using AvaloniaEdit;
using AvaloniaEdit.Highlighting;
using AvaloniaEdit.Highlighting.Xshd;
using AvaloniaEdit.Rendering;

namespace Heron.ClientControls.Text;

internal static class TextSyntaxHighlighting
{
    private const string QuotedStrings = """
        <Rule color="String">"(?:[^"\\]|\\.)*"|'(?:[^'\\]|\\.)*'</Rule>
        """;

    private static readonly Lazy<IHighlightingDefinition> Ini = Definition("INI", QuotedStrings + """
        <Rule color="Comment">(?:^|(?&lt;=\s))[;#].*$</Rule>
        <Rule color="Keyword">^\s*\[[^\]]+\]</Rule>
        <Rule color="FieldName">^\s*[^=:#;\[\]\s][^=:#;\[\]]*(?=[=:])</Rule>
        <Rule color="Number">(?&lt;![\w.])[+-]?\d+(?:\.\d+)?(?![\w.])</Rule>
        """);

    private static readonly Lazy<IHighlightingDefinition> Yaml = Definition("YAML", QuotedStrings + """
        <Rule color="Comment">(?:^|(?&lt;=\s))[#].*$</Rule>
        <Rule color="Keyword">^\s*(?:---|\.\.\.)(?=\s|$)|[!*&amp;][\w.-]+</Rule>
        <Rule color="FieldName">(?&lt;!\S)[\w.-]+(?:[ \t]+[\w.-]+)*(?=:[ \t]|:$)</Rule>
        <Rule color="Number">(?&lt;![\w.])[+-]?\d+(?:\.\d+)?(?![\w.])</Rule>
        <Rule color="Keyword">\b(?i:true|false|null)\b</Rule>
        """);

    private static readonly Lazy<IHighlightingDefinition> Shell = Definition("Shell", QuotedStrings + """
        <Rule color="Comment">(?:^|(?&lt;=\s))[#].*$</Rule>
        <Rule color="Variable">[$](?:\{[^}\r\n]*\}|[A-Za-z_]\w*|[0-9#?@*!\-$])</Rule>
        <Keywords color="Keyword">
            <Word>case</Word><Word>do</Word><Word>done</Word><Word>elif</Word><Word>else</Word>
            <Word>esac</Word><Word>export</Word><Word>fi</Word><Word>for</Word><Word>function</Word>
            <Word>if</Word><Word>in</Word><Word>local</Word><Word>return</Word><Word>set</Word>
            <Word>source</Word><Word>then</Word><Word>until</Word><Word>while</Word>
        </Keywords>
        """);

    private static readonly Lazy<IHighlightingDefinition> TypeScript = Definition("TypeScript", """
        <Rule color="String">\x60(?:[^\x60\\]|\\.)*\x60</Rule>
        <Keywords color="Keyword">
            <Word>any</Word><Word>as</Word><Word>asserts</Word><Word>async</Word><Word>await</Word>
            <Word>declare</Word><Word>infer</Word><Word>keyof</Word><Word>let</Word><Word>never</Word>
            <Word>number</Word><Word>override</Word><Word>readonly</Word><Word>satisfies</Word>
            <Word>string</Word><Word>type</Word><Word>undefined</Word><Word>unknown</Word>
        </Keywords>
        <Import ruleSet="JavaScript/" />
        """);

    internal static IHighlightingDefinition? GetDefinition(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return null;

        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        return extension switch
        {
            ".ini" or ".cfg" or ".editorconfig" or ".gitconfig" => Ini.Value,
            ".yaml" or ".yml" => Yaml.Value,
            ".sh" or ".bash" or ".zsh" or ".bashrc" or ".zshrc" => Shell.Value,
            ".ts" or ".tsx" or ".mts" or ".cts" => TypeScript.Value,
            ".md" or ".markdown" => HighlightingManager.Instance.GetDefinition("MarkDown"),
            _ => HighlightingManager.Instance.GetDefinitionByExtension(extension switch
            {
                ".hh" or ".hxx" or ".cxx" or ".inl" or ".ipp" or ".tpp" or
                    ".hlsl" or ".hlsli" or ".usf" or ".ush" => ".cpp",
                ".csx" => ".cs",
                ".jsonc" or ".jsonl" or ".ndjson" or ".uproject" or ".uplugin" => ".json",
                ".jsx" or ".mjs" or ".cjs" => ".js",
                ".axaml" or ".csproj" or ".props" or ".targets" => ".xml",
                _ => extension,
            }),
        };
    }

    internal static IVisualLineTransformer CreateColorizer(TextEditor editor, IHighlightingDefinition definition) =>
        new ThemedColorizer(editor, definition);

    private static Lazy<IHighlightingDefinition> Definition(string name, string rules) => new(() =>
    {
        using var text = new StringReader($"""
            <SyntaxDefinition name="{name}" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
              <Color name="Comment" foreground="#64748B" />
              <Color name="String" foreground="#465466" />
              <Color name="Keyword" foreground="#454B7E" />
              <Color name="FieldName" foreground="#334155" />
              <Color name="Variable" foreground="#454B7E" />
              <Color name="Number" foreground="#B45309" />
              <RuleSet>{rules}</RuleSet>
            </SyntaxDefinition>
            """);
        using var reader = XmlReader.Create(text);
        return HighlightingLoader.Load(reader, HighlightingManager.Instance);
    });

    private sealed class ThemedColorizer(TextEditor editor, IHighlightingDefinition definition)
        : HighlightingColorizer(definition)
    {
        private ThemeVariant? currentVariant;
        private SyntaxPalette? palette;

        protected override void ApplyColorToElement(VisualLineElement element, HighlightingColor color)
        {
            var name = color.Name ?? "";
            var variant = editor.ActualThemeVariant;
            if (palette == null || currentVariant != variant)
            {
                currentVariant = variant;
                palette = new SyntaxPalette(
                    FindBrush("TextDefaultBrush", variant) ?? editor.Foreground,
                    FindBrush("SyntaxCommentBrush", variant),
                    FindBrush("SyntaxStringBrush", variant),
                    FindBrush("SyntaxNumberBrush", variant),
                    FindBrush("SyntaxKeywordBrush", variant),
                    FindBrush("SyntaxDirectiveBrush", variant),
                    FindBrush("SyntaxFieldBrush", variant),
                    FindBrush("SyntaxFlowBrush", variant),
                    FindBrush("SyntaxTypeBrush", variant),
                    FindBrush("SyntaxCallableBrush", variant));
            }

            // Resolve only known grammar roles. Unrecognized runs retain the editor foreground.
            var foreground = name switch
            {
                _ when name.Contains("Comment", StringComparison.OrdinalIgnoreCase) => palette.Comment,
                "String" or "Character" or "Char" or "AttributeValue" or "CData" or "Regex" => palette.String,
                "Number" or "NumberLiteral" or "Digits" => palette.Number,
                "Preprocessor" or "DocType" or "XmlDeclaration" => palette.Directive,
                "FieldName" or "AttributeName" or "XmlTag" => palette.Field,
                "ControlFlow" or "LoopKeywords" or "JumpKeywords" or "ExceptionHandling" => palette.Flow,
                "Type" or "TypeKeywords" => palette.Type,
                "MethodName" => palette.Callable,
                "Bool" or "Null" or "BooleanConstants" or "TrueFalse" or "JavaScriptLiterals" or
                    "Modifiers" or "Visibility" or "Namespace" or "Friend" or "This" or "Operators" or "Variable" => palette.Keyword,
                _ when name.Contains("Keyword", StringComparison.OrdinalIgnoreCase) => palette.Keyword,
                _ => palette.Neutral,
            } ?? palette.Neutral;
            if (foreground != null) element.TextRunProperties.SetForegroundBrush(foreground);
        }

        private IBrush? FindBrush(string key, ThemeVariant variant) =>
            (editor.TryFindResource(key, variant, out var resource)
             || Application.Current?.TryGetResource(key, variant, out resource) == true)
            && resource is IBrush brush ? brush : null;

        private sealed record SyntaxPalette(IBrush? Neutral, IBrush? Comment, IBrush? String, IBrush? Number,
            IBrush? Keyword, IBrush? Directive, IBrush? Field, IBrush? Flow, IBrush? Type, IBrush? Callable);
    }
}
