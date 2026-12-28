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

    private static readonly Lazy<IHighlightingDefinition> Python = Definition("Heron Python", """
        <Import ruleSet="Python/" />
        <Rule color="Number">(?&lt;![\w.])(?:0[xX][0-9a-fA-F](?:_?[0-9a-fA-F])*|0[oO][0-7](?:_?[0-7])*|0[bB][01](?:_?[01])*|(?:\d(?:_?\d)*(?:\.(?:\d(?:_?\d)*)?)?|\.\d(?:_?\d)*)(?:[eE][+-]?\d(?:_?\d)*)?[jJ]?)(?!\w)</Rule>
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
            ".py" or ".pyw" => Python.Value,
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

    internal static IHighlightingDefinition? GetDefinitionForFence(string? language)
    {
        var normalized = language?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(normalized)) return null;
        var extension = normalized switch
        {
            "csharp" or "cs" or "csx" or "c#" => "cs",
            "c++" or "cpp" or "cxx" or "hlsl" or "usf" or "ush" => "cpp",
            "javascript" or "js" or "jsx" or "mjs" or "cjs" or "node" => "js",
            "typescript" or "ts" or "tsx" or "mts" or "cts" => "ts",
            "shell" or "sh" or "bash" or "zsh" or "shellscript" => "sh",
            "powershell" or "ps" or "ps1" or "pwsh" => "ps1",
            "python" or "py" or "pyi" => "py",
            "yml" or "yaml" => "yaml",
            "json" or "jsonc" or "json5" or "jsonl" => "json",
            "html" or "htm" => "html",
            "rust" or "rs" => "rs",
            "c" or "css" or "xml" or "ini" or "java" or "sql" or "go" => normalized,
            _ => null
        };
        return extension is null ? null : GetDefinition("snippet." + extension);
    }

    internal static IVisualLineTransformer CreateColorizer(TextEditor editor, IHighlightingDefinition definition) =>
        new ThemedColorizer(editor, definition);

    // XSHD grammars use different names for the same token class. Keep one translation for both
    // whole-file editors and fenced snippets; never use a grammar's hard-coded light-theme colors.
    internal static string? BrushKey(string? name) => (name ?? "") switch
    {
        var n when n.Contains("Comment", StringComparison.OrdinalIgnoreCase) => "SyntaxCommentBrush",
        "String" or "Character" or "Char" or "AttributeValue" or "CData" or "Regex" or "StringLiteral" or
            "StringInterpolation" or "RawString" => "SyntaxStringBrush",
        "Number" or "NumberLiteral" or "Digits" => "SyntaxNumberBrush",
        "Preprocessor" or "PreprocessorDirective" or "DocType" or "XmlDeclaration" => "SyntaxDirectiveBrush",
        "FieldName" or "PropertyName" or "AttributeName" or "XmlTag" or "Tag" or "Attribute" => "SyntaxFieldBrush",
        "ControlFlow" or "LoopKeywords" or "JumpKeywords" or "GotoKeywords" or "ExceptionHandling" or "ExceptionKeywords" => "SyntaxFlowBrush",
        "Type" or "TypeKeywords" or "ValueTypeKeywords" or "ReferenceTypeKeywords" or "TypeName" => "SyntaxTypeBrush",
        "MethodName" or "MethodCall" or "FunctionName" or "JavaScriptGlobalFunctions" => "SyntaxCallableBrush",
        "Bool" or "Null" or "BooleanConstants" or "TrueFalse" or "JavaScriptLiterals" or "Modifiers" or "Visibility" or
            "Namespace" or "Friend" or "This" or "ThisOrBaseReference" or "GetSetAddRemove" or "ParameterModifiers" or
            "Operators" or "Variable" or "JavaScriptIntrinsics" => "SyntaxKeywordBrush",
        var n when n.Contains("Keyword", StringComparison.OrdinalIgnoreCase) => "SyntaxKeywordBrush",
        _ => null
    };

    internal static IBrush? FindBrush(StyledElement element, string key, ThemeVariant variant) =>
        (element.TryFindResource(key, variant, out var resource) || Application.Current?.TryGetResource(key, variant, out resource) == true)
        && resource is IBrush brush ? brush : null;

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
        private readonly Dictionary<string, IBrush?> palette = new(StringComparer.Ordinal);

        protected override void ApplyColorToElement(VisualLineElement element, HighlightingColor color)
        {
            var variant = editor.ActualThemeVariant;
            if (currentVariant != variant)
            {
                currentVariant = variant;
                palette.Clear();
            }
            var key = BrushKey(color.Name) ?? "FgDefaultBrush";
            if (!palette.TryGetValue(key, out var foreground))
                palette[key] = foreground = FindBrush(editor, key, variant);
            if ((foreground ?? editor.Foreground) is { } brush) element.TextRunProperties.SetForegroundBrush(brush);
        }
    }
}
