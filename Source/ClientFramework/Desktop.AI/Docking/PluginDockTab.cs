using Avalonia.Controls;
using Avalonia.Layout;
using FluentIcons.Common;
using Heron.ClientFramework.Abstractions;

namespace Heron.ClientFramework.AI;

/// <summary>Keep only the Dock slot across registration changes, never a stopped plugin's control.</summary>
internal sealed class PluginDockTab(string owner, Action close) : Decorator, IDisposable
{
    private object? _factory;
    private string? _icon;
    private int _generation;
    private ClientPluginTabView? _content;
    private bool _confirming;

    public string Owner => owner;
    public string? Title { get; private set; }
    public bool IsDocument { get; private set; }
#if DEBUG
    // Only explicit closes may ask the user to discard a plugin document.
    internal bool CanReloadForDevelopment => !_confirming && _content?.ConfirmCloseAsync == null;
#endif
    public Icon Symbol => ParseIcon(_icon);

    public static Icon ParseIcon(string? name) => Enum.TryParse<Icon>(name, out var icon) ? icon : Icon.Apps;

    public void Refresh(ClientPluginTab? factory, bool throwOnError = false) =>
        Bind(factory, factory?.Title, factory?.Icon, throwOnError, current =>
            factory!.Create(() => { if (current()) close(); }));

    public void RefreshDocument(ClientPluginDocuments? factory, ClientDocumentContext context, bool throwOnError)
    {
        IsDocument = true;
        Bind(factory, factory?.Title, factory?.Icon, throwOnError, current =>
            factory!.Create(new ClientDocumentContext(context.InitialPath,
                path => { if (current()) context.Open(path); },
                path => current() && context.IsOpenElsewhere(path),
                (path, title, icon) =>
                {
                    if (!current()) return;
                    Title = title;
                    _icon = icon ?? factory.Icon;
                    context.Update(path, title, icon);
                },
                () => { if (current()) context.Close(); })));
    }

    private void Bind(object? factory, string? title, string? icon, bool throwOnError,
        Func<Func<bool>, ClientPluginTabView> create)
    {
        if (ReferenceEquals(_factory, factory) && Child != null) return;
        Dispose();
        _factory = factory;
        Title = title;
        _icon = icon;
        if (factory != null)
        {
            try
            {
                var generation = _generation;
                _content = create(() => generation == _generation);
                Child = _content.View;
            }
            catch (Exception error)
            {
                Dispose();
                Child = new TextBlock { Text = $"无法打开{title}。{error.Message}", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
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
        _generation++;
        Child = null;
        _factory = null;
        Title = null;
        _icon = null;
        if (_content?.View is IDisposable view) view.Dispose();
        _content = null;
    }
}
