using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Heron.ClientControls;

#if DEBUG
[assembly: System.Reflection.Metadata.MetadataUpdateHandler(typeof(ViewHotReload))]
#endif

namespace Heron.ClientControls;

#if DEBUG
/// <summary>Postpone rebuilding a view and its containers while it owns a pending edit or operation.</summary>
public interface IViewHotReloadGuard
{
    bool CanRefreshView { get; }
}
#endif

/// <summary>Refresh attached view boundaries on the UI thread after a managed hot reload.</summary>
public static class ViewHotReload
{
    /// <summary>Bind once to an owned, unbound content slot. Dispose only the view being replaced.</summary>
    public static void Bind(ContentControl slot, Func<Control> create,
        Action<Control, Control>? transfer = null, params Type[] dependencies)
    {
#if DEBUG
        Register(slot, () => (slot.Content as Control)?.GetType(), Replace, dependencies);

        void Replace()
        {
            if (slot.Content is not Control old) return;
            var next = create();
            if (ReferenceEquals(old, next)) return;
            try
            {
                transfer?.Invoke(old, next);
                slot.Content = next;
            }
            catch
            {
                if (!ReferenceEquals(slot.Content, next)) (next as IDisposable)?.Dispose();
                throw;
            }
            (old as IDisposable)?.Dispose();
        }
#endif
    }

#if DEBUG
    /// <summary>Refresh an existing owner in place. The owner controls the lifetime of its children.</summary>
    public static void Observe(Control owner, Action refresh, params Type[] dependencies) =>
        Register(owner, owner.GetType, refresh, dependencies);

    public static bool CanRefresh(Visual owner) => owner.GetVisualDescendants().Prepend(owner)
        .OfType<IViewHotReloadGuard>().All(guard => guard.CanRefreshView);

    /// <summary>Coalesce edits until the current editors can be rebuilt. Detaching cancels the pending refresh.</summary>
    public static void ObserveWhenIdle(Control owner, Action refresh, params Type[] dependencies)
    {
        IDisposable? pending = null;
        Observe(owner, TryRefresh, dependencies);
        owner.DetachedFromVisualTree += (_, _) => Cancel();

        void Cancel()
        {
            pending?.Dispose();
            pending = null;
        }

        void TryRefresh()
        {
            if (CanRefresh(owner))
            {
                Cancel();
                refresh();
                return;
            }
            pending ??= DispatcherTimer.RunOnce(() =>
            {
                pending = null;
                if (!owner.IsAttachedToVisualTree()) return;
                try { TryRefresh(); }
                catch (Exception error) { Console.Error.WriteLine($"Deferred view HMR failed: {error}"); }
            }, TimeSpan.FromSeconds(1));
        }
    }

    private static readonly HashSet<WeakReference<Boundary>> Active = [];

    /// <summary>Use for a view that owns the presentation of an entire UI assembly.</summary>
    public static void ObserveAssembly(Control owner, Action refresh, Assembly assembly) =>
        Register(owner, owner.GetType, refresh, [], assembly);

    private static void Register(Control owner, Func<Type?> current, Action refresh, Type[] dependencies,
        Assembly? assembly = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        var boundary = new Boundary(current, refresh, dependencies, assembly);
        var reference = new WeakReference<Boundary>(boundary);
        // The owner retains the callback. The static registry must never keep a plugin alive.
        owner.AttachedToVisualTree += (_, _) => boundary.Attach(reference);
        owner.DetachedFromVisualTree += (_, _) => Active.Remove(reference);
        if (owner.IsAttachedToVisualTree()) boundary.Attach(reference);
    }

    internal static void UpdateApplication(Type[]? updatedTypes) => Dispatcher.UIThread.Post(() =>
    {
        if (updatedTypes is { Length: > 0 })
        {
            foreach (var module in updatedTypes.GroupBy(type => type.Assembly))
                Console.WriteLine($"Managed HMR: pid={Environment.ProcessId} assembly={module.Key.GetName().Name} mvid={module.Key.ManifestModule.ModuleVersionId} types={string.Join(',', module.Select(t => t.Name))}");
        }
        foreach (var reference in Active.ToArray())
        {
            if (!reference.TryGetTarget(out var boundary)) { Active.Remove(reference); continue; }
            // A parent refresh can detach another boundary during this same batch.
            if (!Active.Contains(reference)) continue;
            try { boundary.Refresh(updatedTypes); }
            catch (Exception error) { Console.Error.WriteLine($"View HMR failed: {error}"); }
        }

        // Custom drawing and layout methods are patched in place, including in secondary windows.
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        var visuals = updatedTypes?.Where(type => typeof(Visual).IsAssignableFrom(type)).ToArray();
        if (visuals is { Length: 0 } && updatedTypes is { Length: > 0 }) return;
        foreach (var window in desktop.Windows.ToArray())
            foreach (var visual in window.GetVisualDescendants().Prepend(window))
            {
                if (visuals is { Length: > 0 } && !visuals.Any(type => type.IsInstanceOfType(visual))) continue;
                if (visual is Control control) control.InvalidateMeasure();
                visual.InvalidateVisual();
            }
    });

    private sealed class Boundary(Func<Type?> current, Action refresh, Type[] dependencies, Assembly? assembly)
    {
        internal void Attach(WeakReference<Boundary> reference) => Active.Add(reference);

        private bool Matches(Type? type, Type page)
        {
            for (; type != null; type = type.DeclaringType)
                if (type == page || dependencies.Contains(type) || type.Assembly == assembly ||
                    type.Assembly == typeof(ViewHotReload).Assembly)
                    return true;
            return false;
        }

        internal void Refresh(Type[]? changes)
        {
            if (current() is not { } type) return;
            if (changes is { Length: > 0 } && !changes.Any(t => Matches(t, type))) return;
            refresh();
            Console.WriteLine($"View HMR: pid={Environment.ProcessId} view={type.Name} collectible={type.Assembly.IsCollectible}");
        }
    }
#endif
}
