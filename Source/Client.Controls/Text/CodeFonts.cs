using System;
using Avalonia.Media;

namespace Heron.ClientControls.Text;

public static class CodeFonts
{
    public static string DefaultName { get; } = OperatingSystem.IsMacOS() ? "IBM Plex Mono"
        : OperatingSystem.IsWindows() ? "Consolas" : "Cascadia Mono";
    public static FontFamily Mono { get; } = new(DefaultName + (OperatingSystem.IsMacOS()
        ? ",Menlo,monospace" : OperatingSystem.IsWindows() ? ",Cascadia Mono,monospace" : ",Consolas,monospace"));
}
