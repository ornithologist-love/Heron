using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Heron.ClientFramework.Shell;

public partial class ShellWindow
{
    private HashSet<AutomationPeer>? _pendingPeerRefresh;

    static ShellWindow()
    {
        VisualParentProperty.Changed.AddClassHandler<Control>(static (child, change) =>
        {
            // Avalonia invalidates the parent's child list on removal, but retains the
            // old peers until the next GetChildren. Never create peers for unobserved trees.
            if (change.OldValue is not Control parent ||
                ControlAutomationPeer.FromElement(child) is null ||
                ControlAutomationPeer.FromElement(parent) is not { } peer ||
                GetTopLevel(parent) is not ShellWindow window)
                return;

            window.QueuePeerRefresh(peer);
        });
    }

    private void QueuePeerRefresh(AutomationPeer peer)
    {
        // VisualParent changes before the peer receives the collection notification.
        // Wait for the mutation to finish and refresh each affected parent only once.
        _pendingPeerRefresh ??= [];
        if (_pendingPeerRefresh.Add(peer) && _pendingPeerRefresh.Count == 1)
            Dispatcher.UIThread.Post(RefreshAutomationChildren, DispatcherPriority.Background);
    }

    private void RefreshAutomationChildren()
    {
        var pending = _pendingPeerRefresh!;
        _pendingPeerRefresh = null;
        foreach (var peer in pending)
        {
            try
            {
                peer.GetChildren();
            }
            catch (Exception error)
            {
                // A plugin can supply its own peer and tear it down before this callback.
                Serilog.Log.ForContext<ShellWindow>().Warning(error,
                    "Could not refresh automation children of {PeerType}", peer.GetType().Name);
            }
        }
    }
}
