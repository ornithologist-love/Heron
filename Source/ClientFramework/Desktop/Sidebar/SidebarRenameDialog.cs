using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using Heron.ClientControls.Dialogs;

namespace Heron.ClientFramework.Shell;

public class SidebarDialog : ModalDialog
{
    protected override Type StyleKeyOverride => typeof(ModalDialog);

    public async Task ShowAsync(ShellWindow owner)
    {
        var overlay = (Panel)owner.OverlayContent!;
        if (overlay.Children.OfType<SidebarDialog>().Any()) return;
        var closed = new TaskCompletionSource();
        Closed += (_, _) => closed.TrySetResult();
        // NativeWebView has its own HWND. Temporarily mask the host without replacing its update-dialog binding.
        using var hidden = owner.SetValue(ShellWindow.IsContentVisibleProperty, false, BindingPriority.Animation);
        overlay.Children.Add(this);
        owner.Closed += OwnerClosed;
        try
        {
            IsOpen = true;
            await closed.Task;
        }
        finally
        {
            owner.Closed -= OwnerClosed;
            overlay.Children.Remove(this);
        }
        void OwnerClosed(object? sender, EventArgs args) => Close();
    }

}

public sealed class SidebarRenameDialog : SidebarDialog
{
    public SidebarRenameDialog(JsonElement form, Func<string, Task> save)
    {
        Title = form.GetProperty("caption").GetString();
        DialogMaxWidth = 420;
        var input = new TextBox { Text = form.GetProperty("initial").GetString() };
        AutomationProperties.SetName(input, form.GetProperty("field").GetString());
        var stored = form.TryGetProperty("stored", out var original) ? original.GetString() : null;
        var conflicts = form.GetProperty("conflicts").EnumerateArray().ToArray();
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        error.Bind(TextBlock.ForegroundProperty, error.GetResourceObservable("TextWarningBrush"));
        var cancel = new Button { Content = form.GetProperty("cancel").GetString(), IsCancel = true };
        var confirm = new Button { Content = form.GetProperty("confirm").GetString(), IsDefault = true };
        cancel.Classes.AddRange(["contentButton", "buttonMedium"]);
        confirm.Classes.AddRange(["contentButton", "buttonPrimary", "buttonMedium"]);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Children = { cancel, confirm } };
        Content = new StackPanel { Spacing = 12, Children = { input, error } };
        Footer = buttons;
        InitialFocus = input;
        var busy = false;
        void Validate(string? failure = null)
        {
            var draft = input.Text?.Trim() ?? "";
            var conflict = conflicts.FirstOrDefault(item => item.GetProperty("name").GetString() == draft);
            var duplicate = conflict.ValueKind != JsonValueKind.Undefined;
            error.Text = duplicate ? conflict.GetProperty("error").GetString() : failure;
            error.IsVisible = !string.IsNullOrEmpty(error.Text);
            IsEnabled = !busy;
            confirm.IsEnabled = !busy && !duplicate && draft.Length > 0 && stored != draft;
        }
        input.SelectAll();
        input.TextChanged += (_, _) => Validate();
        cancel.Click += (_, _) => Close();
        confirm.Click += async (_, _) =>
        {
            if (!confirm.IsEnabled) return;
            busy = true;
            Validate();
            try
            {
                await save(input.Text!.Trim());
                Close();
            }
            catch (Exception ex)
            {
                busy = false;
                Validate(ex.Message);
                input.Focus();
            }
        };
        Validate();
    }
}
