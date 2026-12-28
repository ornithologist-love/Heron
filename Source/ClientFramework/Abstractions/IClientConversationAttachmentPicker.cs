using Avalonia.Controls;

namespace Heron.ClientFramework.Abstractions;

public sealed record ClientConversationAttachment(string FileName, string Markdown);

/// <summary>Returns an attachment only after the user explicitly confirms it in the owned dialog.</summary>
public interface IClientConversationAttachmentPicker
{
    Task<ClientConversationAttachment?> PickAsync(Window owner);
}
