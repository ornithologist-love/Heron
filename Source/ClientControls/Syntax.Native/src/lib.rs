//! UI-independent Tree-sitter highlighting. Ranges are half-open UTF-16 offsets.

#[cfg(feature = "ffi")]
mod ffi;

use std::collections::HashMap;
use std::sync::{Arc, LazyLock, Mutex};

use tree_sitter_highlight::{HighlightConfiguration, HighlightEvent, Highlighter};

/// Semantic categories, not colors. Discriminants are part of ABI v1.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
#[repr(u32)]
pub enum TokenKind {
    Keyword = 1,
    String = 2,
    /// Special strings such as regular expressions, symbols, and links.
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
    Heading = 18,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(C)]
pub struct HighlightSpan {
    /// Inclusive UTF-16 offset.
    pub start: u32,
    /// Exclusive UTF-16 offset.
    pub end: u32,
    pub kind: TokenKind,
}

/// Skip highlighting above this size, as IDEA does for large files.
pub const MAX_HIGHLIGHT_BYTES: usize = 2 * 1024 * 1024;

/// Map tree-sitter captures to token categories. Leave unlisted captures such as `variable` unstyled.
/// The longest prefix wins: `function.method.call` matches `function.method`.
const CAPTURES: &[(&str, TokenKind)] = &[
    ("attribute", TokenKind::Attribute),
    ("boolean", TokenKind::Constant),
    ("character", TokenKind::String),
    ("comment", TokenKind::Comment),
    ("constant", TokenKind::Constant),
    // Numeric literals share this capture with true and null. See `refine_builtin`.
    ("constant.builtin", TokenKind::Constant),
    ("constructor", TokenKind::Type),
    ("escape", TokenKind::Escape),
    ("float", TokenKind::Number),
    ("function", TokenKind::Function),
    ("function.builtin", TokenKind::Function),
    ("function.macro", TokenKind::Function),
    ("function.method", TokenKind::Function),
    ("keyword", TokenKind::Keyword),
    ("label", TokenKind::Label),
    ("markup.heading", TokenKind::Heading),
    ("markup.link", TokenKind::StringSpecial),
    ("markup.raw", TokenKind::String),
    ("module", TokenKind::Namespace),
    ("namespace", TokenKind::Namespace),
    ("number", TokenKind::Number),
    ("operator", TokenKind::Operator),
    ("property", TokenKind::Property),
    ("punctuation", TokenKind::Punctuation),
    ("string", TokenKind::String),
    ("string.escape", TokenKind::Escape),
    ("string.special", TokenKind::StringSpecial),
    ("tag", TokenKind::Tag),
    ("text.literal", TokenKind::String),
    ("text.title", TokenKind::Heading),
    ("text.uri", TokenKind::StringSpecial),
    ("type", TokenKind::Type),
    ("type.builtin", TokenKind::Type),
    // Highlight self and this as keywords.
    ("variable.builtin", TokenKind::Keyword),
    ("variable.parameter", TokenKind::Parameter),
];

/// Infer a language ID from the path, or return `None` for unsupported files.
pub fn language_for_path(path: &str) -> Option<&'static str> {
    let name = path
        .rsplit(['/', '\\'])
        .next()
        .unwrap_or(&path)
        .to_ascii_lowercase();
    let by_name = match name.as_str() {
        "cargo.lock" | "pipfile" => Some("toml"),
        ".bashrc" | ".zshrc" | ".bash_profile" | ".profile" => Some("bash"),
        _ => None,
    };
    let ext = name.rsplit_once('.').map(|(_, e)| e).unwrap_or("");
    by_name.or(match ext {
        "rs" => Some("rust"),
        "js" | "mjs" | "cjs" => Some("javascript"),
        "jsx" => Some("jsx"),
        "ts" | "mts" | "cts" => Some("typescript"),
        "tsx" => Some("tsx"),
        "py" | "pyi" => Some("python"),
        "go" => Some("go"),
        "java" => Some("java"),
        "c" | "h" => Some("c"),
        "cc" | "cpp" | "cxx" | "hpp" | "hh" | "hxx" | "inl" | "ipp" | "tpp" | "hlsl" | "hlsli" | "usf" | "ush" => Some("cpp"),
        "cs" | "csx" => Some("csharp"),
        "json" | "jsonc" | "jsonl" | "ndjson" | "uproject" | "uplugin" => Some("json"),
        "html" | "htm" => Some("html"),
        "css" => Some("css"),
        "sh" | "bash" | "zsh" => Some("bash"),
        "md" | "markdown" => Some("markdown"),
        "yml" | "yaml" => Some("yaml"),
        "toml" => Some("toml"),
        "swift" => Some("swift"),
        _ => None,
    })
}

pub fn canonical_language(language: &str) -> Option<&'static str> {
    Some(match language {
        "rs" | "rust" => "rust",
        "js" | "javascript" | "mjs" | "cjs" | "node" => "javascript",
        "jsx" => "jsx",
        "ts" | "typescript" | "mts" | "cts" => "typescript",
        "tsx" => "tsx",
        "py" | "python" | "pyi" => "python",
        "go" => "go",
        "java" => "java",
        "c" => "c",
        "c++" | "cpp" | "cxx" | "hlsl" | "usf" | "ush" => "cpp",
        "c#" | "cs" | "csx" | "csharp" => "csharp",
        "json" | "jsonc" | "json5" | "jsonl" => "json",
        "html" | "htm" => "html",
        "css" => "css",
        "bash" | "shell" | "sh" | "zsh" | "shellscript" => "bash",
        "md" | "markdown" => "markdown",
        "yaml" | "yml" => "yaml",
        "toml" => "toml",
        "swift" => "swift",
        _ => return None,
    })
}

/// Returns None for unsupported input or a failed parse; Some(empty) is a valid result.
pub fn highlight(language: &str, text: &str) -> Option<Vec<HighlightSpan>> {
    if text.len() > MAX_HIGHLIGHT_BYTES {
        return None;
    }
    let Some(config) = canonical_language(language).and_then(configuration) else {
        return None;
    };
    let mut highlighter = Highlighter::new();
    let Ok(events) = highlighter.highlight(&config, text.as_bytes(), None, None, |_| None) else {
        return None;
    };

    let mut spans: Vec<HighlightSpan> = Vec::new();
    let mut stack: Vec<usize> = Vec::new();
    let mut offsets = Utf16Offsets::new(text);
    for event in events {
        match event {
            Ok(HighlightEvent::HighlightStart(h)) => stack.push(h.0),
            Ok(HighlightEvent::HighlightEnd) => {
                stack.pop();
            }
            Ok(HighlightEvent::Source { start, end }) => {
                let Some(&capture) = stack.last() else {
                    continue;
                };
                let (name, kind) = CAPTURES[capture];
                let kind = if name == "constant.builtin" {
                    refine_builtin(&text[start..end])
                } else {
                    kind
                };
                let start = offsets.at(start);
                let end = offsets.at(end);
                // Merge adjacent spans of the same kind to reduce UI styling operations.
                match spans.last_mut() {
                    Some(last) if last.kind == kind && last.end == start => last.end = end,
                    _ => spans.push(HighlightSpan { start, end, kind }),
                }
            }
            Err(_) => return None,
        }
    }
    Some(spans)
}

/// Split `constant.builtin` into numeric literals and keywords such as `true`, `null`, and `None`.
fn refine_builtin(token: &str) -> TokenKind {
    let mut chars = token.chars();
    match (chars.next(), chars.next()) {
        (Some(c), _) if c.is_ascii_digit() => TokenKind::Number,
        (Some('-' | '.'), Some(c)) if c.is_ascii_digit() => TokenKind::Number,
        _ => TokenKind::Keyword,
    }
}

/// Cache each language's highlighting configuration to compile expensive queries only once.
static CONFIGS: LazyLock<Mutex<HashMap<&'static str, Option<Arc<HighlightConfiguration>>>>> =
    LazyLock::new(|| Mutex::new(HashMap::new()));

fn configuration(language: &'static str) -> Option<Arc<HighlightConfiguration>> {
    let mut cache = CONFIGS.lock().unwrap_or_else(|e| e.into_inner());
    cache
        .entry(language)
        .or_insert_with(|| build_configuration(language).map(Arc::new))
        .clone()
}

fn build_configuration(language: &str) -> Option<HighlightConfiguration> {
    use tree_sitter_javascript as js;
    // Put more specific extension queries before the base grammar's queries.
    let (lang, highlights): (tree_sitter::Language, String) = match language {
        "rust" => (
            tree_sitter_rust::LANGUAGE.into(),
            tree_sitter_rust::HIGHLIGHTS_QUERY.into(),
        ),
        "javascript" => (js::LANGUAGE.into(), js::HIGHLIGHT_QUERY.into()),
        "jsx" => (
            js::LANGUAGE.into(),
            [js::JSX_HIGHLIGHT_QUERY, js::HIGHLIGHT_QUERY].concat(),
        ),
        "typescript" => (
            tree_sitter_typescript::LANGUAGE_TYPESCRIPT.into(),
            [
                tree_sitter_typescript::HIGHLIGHTS_QUERY,
                js::HIGHLIGHT_QUERY,
            ]
            .concat(),
        ),
        "tsx" => (
            tree_sitter_typescript::LANGUAGE_TSX.into(),
            [
                tree_sitter_typescript::HIGHLIGHTS_QUERY,
                js::JSX_HIGHLIGHT_QUERY,
                js::HIGHLIGHT_QUERY,
            ]
            .concat(),
        ),
        "python" => (
            tree_sitter_python::LANGUAGE.into(),
            tree_sitter_python::HIGHLIGHTS_QUERY.into(),
        ),
        "go" => (
            tree_sitter_go::LANGUAGE.into(),
            tree_sitter_go::HIGHLIGHTS_QUERY.into(),
        ),
        "java" => (
            tree_sitter_java::LANGUAGE.into(),
            tree_sitter_java::HIGHLIGHTS_QUERY.into(),
        ),
        "c" => (
            tree_sitter_c::LANGUAGE.into(),
            tree_sitter_c::HIGHLIGHT_QUERY.into(),
        ),
        "cpp" => (
            tree_sitter_cpp::LANGUAGE.into(),
            [
                tree_sitter_cpp::HIGHLIGHT_QUERY,
                tree_sitter_c::HIGHLIGHT_QUERY,
            ]
            .concat(),
        ),
        "csharp" => (
            tree_sitter_c_sharp::LANGUAGE.into(),
            tree_sitter_c_sharp::HIGHLIGHTS_QUERY.into(),
        ),
        "json" => (
            tree_sitter_json::LANGUAGE.into(),
            tree_sitter_json::HIGHLIGHTS_QUERY.into(),
        ),
        "html" => (
            tree_sitter_html::LANGUAGE.into(),
            tree_sitter_html::HIGHLIGHTS_QUERY.into(),
        ),
        "css" => (
            tree_sitter_css::LANGUAGE.into(),
            tree_sitter_css::HIGHLIGHTS_QUERY.into(),
        ),
        "bash" => (
            tree_sitter_bash::LANGUAGE.into(),
            tree_sitter_bash::HIGHLIGHT_QUERY.into(),
        ),
        "markdown" => (
            tree_sitter_md::LANGUAGE.into(),
            tree_sitter_md::HIGHLIGHT_QUERY_BLOCK.into(),
        ),
        "yaml" => (
            tree_sitter_yaml::LANGUAGE.into(),
            tree_sitter_yaml::HIGHLIGHTS_QUERY.into(),
        ),
        "toml" => (
            tree_sitter_toml_ng::LANGUAGE.into(),
            tree_sitter_toml_ng::HIGHLIGHTS_QUERY.into(),
        ),
        "swift" => (
            tree_sitter_swift::LANGUAGE.into(),
            tree_sitter_swift::HIGHLIGHTS_QUERY.into(),
        ),
        _ => return None,
    };
    let mut config = HighlightConfiguration::new(lang, language, &highlights, "", "").ok()?;
    let names: Vec<&str> = CAPTURES.iter().map(|(name, _)| *name).collect();
    config.configure(&names);
    Some(config)
}

/// Convert monotonically increasing UTF-8 byte offsets to UTF-16 offsets.
struct Utf16Offsets<'a> {
    text: &'a str,
    byte: usize,
    utf16: u32,
}

impl<'a> Utf16Offsets<'a> {
    fn new(text: &'a str) -> Self {
        Utf16Offsets {
            text,
            byte: 0,
            utf16: 0,
        }
    }

    fn at(&mut self, byte: usize) -> u32 {
        if byte < self.byte {
            // Events normally advance. Restart the conversion if an offset moves backwards.
            self.byte = 0;
            self.utf16 = 0;
        }
        let byte = byte.min(self.text.len());
        for c in self.text[self.byte..byte].chars() {
            self.utf16 += c.len_utf16() as u32;
        }
        self.byte = byte;
        self.utf16
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Supported language IDs.
    const LANGUAGES: &[&str] = &[
        "bash",
        "c",
        "cpp",
        "csharp",
        "css",
        "go",
        "html",
        "java",
        "javascript",
        "json",
        "jsx",
        "markdown",
        "python",
        "rust",
        "swift",
        "toml",
        "tsx",
        "typescript",
        "yaml",
    ];

    fn kinds_of(language: &str, text: &str) -> Vec<(String, TokenKind)> {
        let utf16: Vec<u16> = text.encode_utf16().collect();
        highlight(language, text)
            .expect("supported language")
            .into_iter()
            .map(|s| {
                (
                    String::from_utf16_lossy(&utf16[s.start as usize..s.end as usize]),
                    s.kind,
                )
            })
            .collect()
    }

    #[test]
    fn every_language_configuration_compiles() {
        for language in LANGUAGES {
            assert!(
                configuration(language).is_some(),
                "{language} query failed to compile"
            );
        }
    }

    #[test]
    fn highlights_rust_tokens() {
        let spans = kinds_of(
            "rust",
            "// note\nfn main() { let s = \"hi\"; let n = 42; }\n",
        );
        assert!(
            spans.contains(&("// note".into(), TokenKind::Comment)),
            "{spans:?}"
        );
        assert!(
            spans.contains(&("fn".into(), TokenKind::Keyword)),
            "{spans:?}"
        );
        assert!(
            spans.contains(&("main".into(), TokenKind::Function)),
            "{spans:?}"
        );
        assert!(
            spans.contains(&("\"hi\"".into(), TokenKind::String)),
            "{spans:?}"
        );
        assert!(
            spans.contains(&("42".into(), TokenKind::Number)),
            "{spans:?}"
        );
    }

    #[test]
    fn builtin_constants_split_into_numbers_and_keywords() {
        let spans = kinds_of("python", "x = None\ny = 3.5\nz = True\n");
        assert!(
            spans.contains(&("None".into(), TokenKind::Keyword)),
            "{spans:?}"
        );
        assert!(
            spans.contains(&("True".into(), TokenKind::Keyword)),
            "{spans:?}"
        );
        assert!(
            spans.contains(&("3.5".into(), TokenKind::Number)),
            "{spans:?}"
        );
    }

    #[test]
    fn offsets_are_utf16_with_cjk_and_emoji() {
        // Each Han character uses one UTF-16 unit and the emoji uses two. Check the string's start index.
        let text = "// 中文😀\nlet s = \"x\";";
        let spans = kinds_of("typescript", text);
        assert!(
            spans.contains(&("// 中文😀".into(), TokenKind::Comment)),
            "{spans:?}"
        );
        assert!(
            spans.contains(&("\"x\"".into(), TokenKind::String)),
            "{spans:?}"
        );
    }

    #[test]
    fn unsupported_or_huge_input_yields_nothing() {
        assert!(highlight("cobol", "IDENTIFICATION DIVISION.").is_none());
        let huge = "a".repeat(MAX_HIGHLIGHT_BYTES + 1);
        assert!(highlight("rust", &huge).is_none());
    }

    #[test]
    fn detects_language_from_path() {
        let cases = [
            ("src/main.rs", Some("rust")),
            ("C:\\work\\App.TSX", Some("tsx")),
            ("include/foo.hpp", Some("cpp")),
            ("Shaders/Private/Lighting.usf", Some("cpp")),
            ("Engine/Core/Math.inl", Some("cpp")),
            ("Example.uproject", Some("json")),
            ("Cargo.lock", Some("toml")),
            ("docs/README.md", Some("markdown")),
            ("Makefile", None),
            ("archive.tar.gz", None),
        ];
        for (path, expected) in cases {
            assert_eq!(language_for_path(path), expected, "{path}");
        }
        assert_eq!(canonical_language("csx"), Some("csharp"));
        assert_eq!(canonical_language("hlsl"), Some("cpp"));
        assert_eq!(canonical_language("jsonc"), Some("json"));
    }
}
