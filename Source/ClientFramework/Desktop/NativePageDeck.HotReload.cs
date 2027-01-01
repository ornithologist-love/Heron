#if DEBUG
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Heron.ClientControls;

namespace Heron.ClientFramework.Shell;

public sealed partial class NativePageDeck
{
    private readonly HashSet<object> _pendingRefresh = new(ReferenceEqualityComparer.Instance);

    internal static Action? CaptureForDevelopment(Func<string, bool> ownsPage)
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop) return null;
        Action? restore = null;
        foreach (var deck in desktop.Windows.SelectMany(w => w.GetVisualDescendants().OfType<NativePageDeck>()))
            restore += deck.CaptureActiveView(ownsPage);
        return restore;
    }

    internal Action? CaptureActiveView(Func<string, bool> ownsPage)
    {
        if (ActivePage is not PluginPageViewModel page || !ownsPage(page.Id) ||
            !_views.TryGetValue(page, out var entry)) return null;
        var id = page.Id;
        var state = CaptureView(entry.View);
        if (state.Count == 0) return null;
        // Keep only the page ID and scalar values across assembly generations. The host restores
        // navigation synchronously, then layout supplies the new scroll ranges and text controls.
        return () => Dispatcher.UIThread.Post(() =>
        {
            if (ActivePage is PluginPageViewModel current && current.Id == id &&
                _views.TryGetValue(current, out var next)) RestoreView(next.View, state);
        }, DispatcherPriority.Loaded);
    }

    internal static bool TryReleaseForDevelopment(Abstractions.ClientPluginPage page)
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop) return false;
        var mounted = desktop.Windows.SelectMany(window => window.GetVisualDescendants().OfType<NativePageDeck>())
            .SelectMany(deck => deck._views.Keys.OfType<PluginPageViewModel>())
            .Where(model => model.Id == page.Id).Distinct().ToArray();
        return mounted.Length == 0 || mounted is [var model] && model.TryReleaseForDevelopment(page);
    }

    internal static bool CanReplace(System.Reflection.Assembly module)
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is not
            Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop) return true;
        // A plugin-owned dialog can be awaiting a decision or a native operation. Its caller still
        // owns the continuation, so let it finish before unloading the assembly.
        if (desktop.Windows.Any(window => window.GetType().Assembly == module)) return false;
        return desktop.Windows.SelectMany(window => window.GetVisualDescendants().OfType<NativePageDeck>())
            .SelectMany(deck => deck._views.Values)
            .Where(entry => entry.View.GetType().Assembly == module)
            .All(entry => CanReleaseCachedView(entry.View, defaultValue: true));
    }

    private void WatchPage(object key, Control view)
    {
        if (key is not PluginPageViewModel { SupportsRefresh: true } page) return;
        ViewHotReload.ObserveAssembly(view, () => RefreshPage(page, view), view.GetType().Assembly);
    }

    private void RefreshPage(PluginPageViewModel page, Control view)
    {
        if (!_views.TryGetValue(page, out var entry) || entry.View != view) return;
        var index = Children.IndexOf(view);
        if (index < 0) return;
        var state = CaptureView(view);
        var next = page.RefreshView(view);
        if (next == null)
        {
            // Do not interrupt a live download, native session, modal dialog or other pinned operation.
            if (_pendingRefresh.Add(page))
                DispatcherTimer.RunOnce(() =>
                {
                    if (!_pendingRefresh.Remove(page) || !view.IsAttachedToVisualTree()) return;
                    try { RefreshPage(page, view); }
                    catch (Exception error) { Serilog.Log.Warning(error, "Deferred refresh failed for {Page}", page.Id); }
                }, TimeSpan.FromSeconds(1));
            return;
        }
        _pendingRefresh.Remove(page);
        if (ReferenceEquals(next, view)) return;
        _views[page] = new Entry(next) { Visit = entry.Visit, HiddenSince = entry.HiddenSince };
        Children[index] = next;
        WatchPage(page, next);
        if (state.Count > 0)
            Dispatcher.UIThread.Post(() => RestoreView(next, state), DispatcherPriority.Loaded);
        Console.WriteLine($"Page HMR: pid={Environment.ProcessId} page={page.Id} active={page.IsActive}");
    }

    // Skip template parts, repeated item names and masked inputs. Bound text belongs to the model.
    private static IEnumerable<Control> NamedFields(Control view) =>
        view.GetVisualDescendants().OfType<Control>()
            .Where(c => c is ScrollViewer or TextBox { PasswordChar: '\0' } &&
                        c.Name is { Length: > 0 } name && !name.StartsWith("PART_", StringComparison.Ordinal))
            .GroupBy(c => c.Name)
            .Where(group => group.Count() == 1)
            .Select(group => group.Single());

    private static Dictionary<string, object> CaptureView(Control view)
    {
        var state = new Dictionary<string, object>();
        foreach (var control in NamedFields(view))
        {
            if (control is ScrollViewer scroll) state[scroll.Name!] = scroll.Offset;
            if (control is TextBox { IsKeyboardFocusWithin: true } editor)
            {
                var cursor = EditorState.Read(editor);
                state[editor.Name!] = HasTextBinding(editor) ? cursor with { Text = null } : cursor;
            }
        }
        return state;
    }

    private static bool HasTextBinding(TextBox editor) =>
        Avalonia.Data.BindingOperations.GetBindingExpressionBase(editor, TextBox.TextProperty) != null;

    private static void RestoreView(Control view, Dictionary<string, object> state)
    {
        if (!view.IsAttachedToVisualTree()) return;
        foreach (var control in NamedFields(view))
        {
            if (!state.TryGetValue(control.Name!, out var value)) continue;
            if (control is ScrollViewer scroll && value is Avalonia.Vector offset) scroll.Offset = offset;
            if (control is not TextBox editor || value is not EditorState input || !editor.IsEffectivelyVisible) continue;
            editor.Focus();
            if (input.Text != null && !HasTextBinding(editor))
                editor.Text = input.Text;
            editor.CaretIndex = input.Caret;
            editor.SelectionStart = input.Start;
            editor.SelectionEnd = input.End;
        }
    }
}
#endif
