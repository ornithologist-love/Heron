using Avalonia.Controls;
using Heron.ClientFramework.Abstractions;
using Heron.ClientFramework.AI;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
public sealed class PluginDocumentTests
{
    [Fact]
    [Anchor("Docs/client-plugins.md#document-tabs")]
    public async Task RebindingInvalidatesOldDocumentCallbacksAndPendingClose()
    {
        HeadlessAppSupport.EnsureInitialized();
        var contexts = new List<ClientDocumentContext>();
        var confirm = new TaskCompletionSource<bool>();
        var provider = new ClientPluginDocuments("Sample", "Document", context =>
        {
            contexts.Add(context);
            return new ClientPluginTabView(new Border(), () => confirm.Task);
        });
        var calls = 0;
        var host = new ClientDocumentContext("sample.txt", _ => calls++, _ => false, (_, _, _) => calls++, () => calls++);
        using var slot = new PluginDockTab("sample", () => calls++);
        slot.RefreshDocument(provider, host, true);
        var closing = slot.ConfirmCloseAsync();
        slot.RefreshDocument(null, host, true);
        slot.RefreshDocument(provider, host, true);
        confirm.SetResult(true);
        Assert.False(await closing);
        contexts[0].Update(null, "old", null);
        contexts[0].Open(null);
        contexts[0].Close();
        Assert.Equal(0, calls);
        Assert.Equal(host.InitialPath, contexts[1].InitialPath);
        contexts[1].Update(host.InitialPath, "new", null);
        Assert.Equal("new", slot.Title);
        Assert.Equal(1, calls);
    }
}
