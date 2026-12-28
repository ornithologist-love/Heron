using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Heron.ClientControls.Icons;

/// <summary>
/// Known AI tools and agents packed in the shared <c>Assets/Icons/AITools.png</c> monochrome alpha-mask atlas.
/// Row order matches the vertical strip in <c>AITools.png</c> (64×64 per tile).
/// </summary>
public enum AIToolIconKind
{
    Heron = 0,
    HeronFilled = 1,
    AGY = 2,
    ClaudeCode = 3,
    Codex = 4,
    Cursor = 5,
    CodeBuddy = 6,
    OpenAI = 7,
    DeepSeek = 8,
    Agents = 9
}

/// <summary>
/// A single icon entry from the shared Heron AI Tools atlas.
/// Apply <see cref="Mask"/> to <see cref="Visual.OpacityMask"/> or pass this glyph to
/// <see cref="AIToolIcons.Create(AIToolGlyph, double, IBrush?, bool)"/> / <see cref="AIToolIcon"/>.
/// </summary>
public sealed class AIToolGlyph
{
    internal AIToolGlyph(AIToolIconKind kind, ImageBrush mask, Color? brandColor)
    {
        Kind = kind;
        Mask = mask;
        BrandColor = brandColor;
    }

    public AIToolIconKind Kind { get; }
    public ImageBrush Mask { get; }
    public Color? BrandColor { get; }

    public static implicit operator ImageBrush(AIToolGlyph glyph) => glyph.Mask;
}

/// <summary>
/// Shared monochrome alpha-mask atlas for AI tool icons across Heron, Ksf, and plugins.
/// Use <c>AIToolIcons.AGY</c>, <c>AIToolIcons.ClaudeCode</c>, <c>AIToolIcons.Codex</c>,
/// <c>AIToolIcons.Heron</c>, <c>AIToolIcons.HeronFilled</c>, etc. to guarantee consistent iconography.
/// </summary>
public static class AIToolIcons
{
    private const int TileCount = 10;

    private static readonly Lazy<AIToolGlyph[]> Glyphs = new(Load);

    public static AIToolGlyph Heron => Get(AIToolIconKind.Heron);
    public static AIToolGlyph HeronFilled => Get(AIToolIconKind.HeronFilled);
    public static AIToolGlyph AGY => Get(AIToolIconKind.AGY);
    public static AIToolGlyph ClaudeCode => Get(AIToolIconKind.ClaudeCode);
    public static AIToolGlyph Codex => Get(AIToolIconKind.Codex);
    public static AIToolGlyph Cursor => Get(AIToolIconKind.Cursor);
    public static AIToolGlyph CodeBuddy => Get(AIToolIconKind.CodeBuddy);
    public static AIToolGlyph OpenAI => Get(AIToolIconKind.OpenAI);
    public static AIToolGlyph DeepSeek => Get(AIToolIconKind.DeepSeek);
    public static AIToolGlyph Agents => Get(AIToolIconKind.Agents);

    public static AIToolGlyph Get(AIToolIconKind kind) => Glyphs.Value[(int)kind];

    /// <summary>
    /// Resolves a human-facing tool or agent label (e.g. "Codex", "Claude Code", "Antigravity (AGY)",
    /// "Cursor · ksf-team", "Heron", "KsfAI", "CodeBuddy Code", "通用 .agents") to its atlas glyph.
    /// </summary>
    public static AIToolGlyph? TryResolve(string? nameOrId, bool filledHeron = false)
    {
        if (string.IsNullOrWhiteSpace(nameOrId)) return null;
        var key = nameOrId.Trim().ToLowerInvariant();
        if (key.Contains("antigravity") || key.Contains("agy")) return AGY;
        if (key.Contains("claude")) return ClaudeCode;
        if (key.Contains("codex")) return Codex;
        if (key.Contains("cursor")) return Cursor;
        if (key.Contains("codebuddy")) return CodeBuddy;
        if (key.Contains("heron") || key.Contains("ksfai")) return filledHeron ? HeronFilled : Heron;
        if (key.Contains("openai")) return OpenAI;
        if (key.Contains("deepseek")) return DeepSeek;
        if (key.Contains("agents") || key.Contains(".agents")) return Agents;
        return null;
    }

    /// <summary>
    /// Creates a theme-aware <see cref="Border"/> tinted via <see cref="Visual.OpacityMask"/>.
    /// When <paramref name="foreground"/> is null, binds to <c>FgPrimaryBrush</c> (or uses the tool's
    /// brand color if <paramref name="useBrandColor"/> is true and available).
    /// </summary>
    public static Border Create(AIToolGlyph glyph, double size = 16, IBrush? foreground = null, bool useBrandColor = false)
    {
        var border = new Border
        {
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            OpacityMask = glyph.Mask
        };
        if (foreground is not null)
            border.Background = foreground;
        else if (useBrandColor && glyph.BrandColor is { } brand)
            border.Background = new SolidColorBrush(brand);
        else
            border.Bind(Border.BackgroundProperty, new DynamicResourceExtension("FgPrimaryBrush"));
        return border;
    }

    public static Border Create(AIToolIconKind kind, double size = 16, IBrush? foreground = null, bool useBrandColor = false) =>
        Create(Get(kind), size, foreground, useBrandColor);

    private static AIToolGlyph[] Load()
    {
        var assemblyName = typeof(AIToolIcons).Assembly.GetName().Name;
        using var stream = AssetLoader.Open(new Uri($"avares://{assemblyName}/Assets/Icons/AITools.png"));
        var atlas = new Bitmap(stream);
        // Relative coordinates keep each 64×64 tile crisp across monitor DPI changes.
        var rows = (double)atlas.PixelSize.Height / atlas.PixelSize.Width;
        if (rows < TileCount) rows = TileCount;

        ImageBrush Mask(int row) => new(atlas)
        {
            SourceRect = new RelativeRect(0, row / rows, 1, 1 / rows, RelativeUnit.Relative),
            Stretch = Stretch.Uniform
        };

        return
        [
            new(AIToolIconKind.Heron, Mask(0), null),
            new(AIToolIconKind.HeronFilled, Mask(1), null),
            new(AIToolIconKind.AGY, Mask(2), Color.Parse("#3186FF")),
            new(AIToolIconKind.ClaudeCode, Mask(3), Color.Parse("#D97757")),
            new(AIToolIconKind.Codex, Mask(4), null),
            new(AIToolIconKind.Cursor, Mask(5), null),
            new(AIToolIconKind.CodeBuddy, Mask(6), Color.Parse("#6B5BFF")),
            new(AIToolIconKind.OpenAI, Mask(7), null),
            new(AIToolIconKind.DeepSeek, Mask(8), Color.Parse("#4D6BFE")),
            new(AIToolIconKind.Agents, Mask(9), null),
        ];
    }
}

/// <summary>
/// Theme-aware Avalonia control rendering an icon from <see cref="AIToolIcons"/>.
/// Supports both XAML (<c>&lt;icons:AIToolIcon Tool="Codex" Width="16" Height="16" /&gt;</c>) and C#.
/// </summary>
public sealed class AIToolIcon : Border
{
    public static readonly StyledProperty<AIToolIconKind> ToolProperty =
        AvaloniaProperty.Register<AIToolIcon, AIToolIconKind>(nameof(Tool), AIToolIconKind.Heron);

    public static readonly StyledProperty<bool> UseBrandColorProperty =
        AvaloniaProperty.Register<AIToolIcon, bool>(nameof(UseBrandColor));

    public static readonly StyledProperty<IBrush?> TintProperty =
        AvaloniaProperty.Register<AIToolIcon, IBrush?>(nameof(Tint));

    public AIToolIcon()
    {
        Width = 16;
        Height = 16;
        VerticalAlignment = VerticalAlignment.Center;
        HorizontalAlignment = HorizontalAlignment.Center;
        ApplyGlyph();
    }

    public AIToolIcon(AIToolGlyph glyph, double size = 16, IBrush? tint = null, bool useBrandColor = false) : this()
    {
        Width = size;
        Height = size;
        Tool = glyph.Kind;
        Tint = tint;
        UseBrandColor = useBrandColor;
    }

    public AIToolIconKind Tool
    {
        get => GetValue(ToolProperty);
        set => SetValue(ToolProperty, value);
    }

    public bool UseBrandColor
    {
        get => GetValue(UseBrandColorProperty);
        set => SetValue(UseBrandColorProperty, value);
    }

    public IBrush? Tint
    {
        get => GetValue(TintProperty);
        set => SetValue(TintProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ToolProperty || change.Property == UseBrandColorProperty || change.Property == TintProperty)
            ApplyGlyph();
    }

    private void ApplyGlyph()
    {
        var glyph = AIToolIcons.Get(Tool);
        OpacityMask = glyph.Mask;
        if (Tint is not null)
            Background = Tint;
        else if (UseBrandColor && glyph.BrandColor is { } brand)
            Background = new SolidColorBrush(brand);
        else
            this.Bind(BackgroundProperty, new DynamicResourceExtension("FgPrimaryBrush"));
    }
}
