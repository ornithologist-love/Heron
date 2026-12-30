using Avalonia.Controls;
using Avalonia.Layout;
using FluentIcons.Common;
using Heron.ClientFramework.Abstractions;

namespace Heron.ClientFramework.AI;

/// <summary>Keep only the Dock slot across registration changes, never a stopped plugin's control.</summary>
internal sealed class PluginDockTab(string owner, Action close) : Decorator, IDisposable
{
    private ClientPluginTab? _factory;
    private ClientPluginTabView? _content;
    private bool _confirming;

    public string Owner => owner;
    public string? Title => _factory?.Title;
    public Icon Symbol => ParseIcon(_factory?.Icon);

    public static Icon ParseIcon(string? name) => Enum.TryParse<Icon>(name, out var icon) ? icon : Icon.Apps;

    public void Refresh(ClientPluginTab? factory, bool throwOnError = false)
    {
        if (ReferenceEquals(_factory, factory) && Child != null) return;
        Dispose();
        _factory = factory;
        if (factory != null)
        {
            try
            {
                _content = factory.Create(() => { if (ReferenceEquals(_factory, factory)) close(); });
                Child = _content.View;
            }
            catch (Exception error)
            {
                _factory = null;
                Child = new TextBlock { Text = $"无法打开{factory.Title}。{error.Message}", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
                if (throwOnError) throw;
            }
        }
        else
        {
            Child = new TextBlock { Text = "插件未启用", Classes = { "textSecondary" },
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        }
    }

    public async Task<bool> ConfirmCloseAsync()
    {
        if (_confirming) return false;
        var content = _content;
        if (content?.ConfirmCloseAsync == null) return true;
        _confirming = true;
        try { return await content.ConfirmCloseAsync() && ReferenceEquals(content, _content); }
        finally { _confirming = false; }
    }

    public void Dispose()
    {
        Child = null;
        _factory = null;
        if (_content?.View is IDisposable view) view.Dispose();
        _content = null;
    }
}
