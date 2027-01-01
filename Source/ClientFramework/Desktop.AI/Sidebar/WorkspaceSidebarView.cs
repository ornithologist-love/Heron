using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Input.Platform;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Heron.ClientControls.Dialogs;
using Heron.ClientControls.Icons;
using Heron.ClientFramework.Shell;
using Heron.ClientFramework.Infrastructure;

namespace HeronAI.Sidebar;

public sealed class WorkspaceSidebarView : SidebarTree
{
    public event EventHandler? ConnectorsRequested
    {
        add => ActionRequested += value;
        remove => ActionRequested -= value;
    }

    protected override void Report(Exception error) =>
        DesktopNotificationService.Instance.Show(Tr("sidebar.workspace"), error.Message, DesktopNotificationKind.Warning);

    protected override bool DropInside(ISidebarItem source, ISidebarItem target) =>
        source is AISidebarRow { Kind: "session" } row && target is AISidebarRow dest &&
        row.FleetID != dest.FleetID && (dest.Kind == "fleet" || dest.Searchable || dest.IsWorkspace);

    protected override bool CanMove(ISidebarItem source, ISidebarItem destination) =>
        DropInside(source, destination) || (source is AISidebarRow row && destination is AISidebarRow target &&
        target.Kind == row.Kind && target.Id != row.Id &&
        (row.Kind == "session" && target.FleetID != null ||
         row.FleetID == null && target.FleetID == null && target.Account == row.Account &&
         (row.IsWorkspace || target.Pinned == row.Pinned)));

    protected override bool IsDropGroup(ISidebarItem group, ISidebarItem target) =>
        group is AISidebarRow { Kind: "fleet" } parent && target is AISidebarRow { FleetID: not null } child &&
        parent.FleetID == child.FleetID;

    protected override string MoveHint(ISidebarItem source, ISidebarItem? destination, string? position)
    {
        if (destination is not AISidebarRow target)
            return Tr(source is AISidebarRow { Kind: "session" } ? "fleet.dragSession" : "fleet.dragRow");
        if (position == "inside")
            return target.FleetID == null ? Tr("fleet.remove") : Tr("fleet.moveTo", target.Title);
        return Tr(position == "before" ? "fleet.placeBefore" : "fleet.placeAfter", target.Title);
    }

    protected override Control? RowIcon(ISidebarItem item, bool detail)
    {
        if (DataContext is not AISidebar sidebar || item is not AISidebarRow row) return null;
        if (row.Kind == "fleet") return FleetIcon(row);
        if (detail) row = new AISidebarRow("workspace", row.Detail!, Icon: row.WorkspaceIcon);
        const string png = "data:image/png;base64,";
        if (row.IsWorkspace && row.Icon?.StartsWith(png, StringComparison.Ordinal) == true)
        {
            try { return new Image { Source = WorkspaceIconDialog.Decode(row.Icon), Width = IconMetrics.Inline, Height = IconMetrics.Inline }; }
            catch (Exception) { return new FluentIcon { Icon = Icon.Folder, FontSize = IconMetrics.Inline }; }
        }
        var icon = sidebar.CreateIcon(row) ?? new FluentIcon
        {
            Icon = row.Kind == "workspace" ? row.Expanded ? Icon.FolderOpen : Icon.Folder : Icon.Chat,
            FontSize = IconMetrics.Inline
        };
        icon.Width = icon.Height = IconMetrics.Inline;
        return icon;
    }

    internal static Icon FleetGlyph(string? key) => key switch
    {
        "users" => Icon.People,
        "code" => Icon.Code,
        "globe" => Icon.Globe,
        "database" => Icon.Database,
        "branch" => Icon.Branch,
        "checklist" => Icon.TaskListSquare,
        "shield" => Icon.Shield,
        _ => Icon.Layer
    };

    internal static Control FleetIcon(AISidebarRow row)
    {
        var color = row.FleetBrush;
        var badge = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11), ClipToBounds = true };
        if (color != null) badge.Background = color;
        else badge.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BorderDefaultBrush"));

        if (row.Icon?.StartsWith("data:image/png;base64,", StringComparison.Ordinal) == true)
        {
            try
            {
                var image = new Image { Source = WorkspaceIconDialog.Decode(row.Icon), Stretch = Stretch.UniformToFill };
                if (color != null)
                {
                    badge.Padding = new Thickness(2);
                    badge.Child = new Border { CornerRadius = new CornerRadius(9), ClipToBounds = true, Child = image };
                }
                else badge.Child = image;
                return badge;
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        }

        var glyph = new FluentIcon
        {
            Icon = FleetGlyph(row.Icon),
            FontSize = IconMetrics.Inline, Width = IconMetrics.Inline, Height = IconMetrics.Inline
        };
        if (color != null) glyph.Foreground = Brushes.White;
        badge.Child = glyph;
        return badge;
    }

    protected override async Task ExecuteAsync(SidebarActionKind action, ISidebarItem? item, string? value, ISidebarItem? target)
    {
        if (DataContext is not AISidebar sidebar) return;
        if (action == SidebarActionKind.Add) { await sidebar.RequestAsync("sidebar-add", null); return; }
        if (action == SidebarActionKind.View) { await sidebar.RequestAsync("sidebar-view", value); return; }
        if (item is not AISidebarRow row) return;
        switch (action)
        {
            case SidebarActionKind.Activate:
                if (row.LeaveArchived) await sidebar.RequestAsync("sidebar-view", "hide-archived");
                else if (row.IsOverflow) await sidebar.ExpandAsync(row.Id!);
                else await sidebar.ActivateAsync(row);
                break;
            case SidebarActionKind.ToggleChildren:
                sidebar.ToggleAgents(row);
                break;
            case SidebarActionKind.Move when target is AISidebarRow destination && (value == "inside" || destination.FleetID != null):
                await sidebar.RequestAsync("fleet-move", new
                {
                    action = "move", id = destination.FleetID, sessionID = row.Id, from = row.FleetID,
                    anchor = value == "inside" ? null : destination.Id, after = value == "after"
                });
                break;
            case SidebarActionKind.Move:
                await sidebar.RequestAsync("sidebar-drop", new { kind = row.Kind, id = row.Id, target = target?.Id, half = value });
                break;
            case SidebarActionKind.Create when row.Kind is "heading" or "fleet":
                await sidebar.RequestAsync("fleet-dialog", new { mode = row.IsHeading ? "create" : "add", id = row.FleetID });
                break;
            case SidebarActionKind.Create:
                await sidebar.RequestAsync("sidebar-create", row.Id);
                break;
            case SidebarActionKind.Rename:
                await RenameAsync(row);
                break;
            case SidebarActionKind.Shortcut:
                if (value == "icon") await WorkspaceSettingsAsync(row);
                else if (value == "archive") await ConfirmAsync(row, value);
                else await sidebar.RequestAsync("sidebar-row", new { kind = row.Kind, id = row.Id, tool = value });
                break;
        }
    }

    public static async Task<SidebarRenameDialog> CreateRenameDialogAsync(AISidebar sidebar, AISidebarRow row)
    {
        var form = await sidebar.RequestAsync("sidebar-rename", new { kind = row.Kind, id = row.Id });
        return new SidebarRenameDialog(form, title => sidebar.RequestAsync("sidebar-rename",
            new { kind = row.Kind, id = row.Id, title }));
    }

    public static async Task<WorkspaceIconDialog> CreateIconDialogAsync(AISidebar sidebar, AISidebarRow row)
    {
        var form = await sidebar.RequestAsync("sidebar-icon", new { id = row.Id });
        return WorkspaceIconDialog.Create(row.Title, form,
            edit => sidebar.RequestAsync("sidebar-icon", new { id = row.Id, edit }),
            title => sidebar.RequestAsync("sidebar-rename", new { kind = "workspace", id = row.Id, title }),
            async () =>
            {
                var key = Guid.NewGuid().ToString("N");
                await sidebar.RequestAsync("sidebar-confirm", new { key, operation = "delete", id = row.Id, title = row.Title });
                await sidebar.RequestAsync("sidebar-confirm", new { key, operation = "settle", accepted = true });
            },
            remove => sidebar.RequestAsync("sidebar-folders", new { id = row.Id, remove }));
    }

    private async Task ConfirmAsync(AISidebarRow row, string operation)
    {
        if (DataContext is not AISidebar sidebar || TopLevel.GetTopLevel(this) is not Window owner) return;
        var key = Guid.NewGuid().ToString("N");
        try
        {
            var form = await sidebar.RequestAsync("sidebar-confirm", new
            {
                key, operation, id = row.Id, title = row.Title, archived = row.Archived
            });
            if (form.ValueKind != JsonValueKind.Object) return;
            var dialog = new ConfirmDialog(form.GetProperty("title").GetString()!, form.GetProperty("message").GetString()!,
                form.GetProperty("confirm").GetString()!, true, form.GetProperty("cancel").GetString()!)
            {
                Height = double.NaN, SizeToContent = SizeToContent.Height, MinHeight = 180
            };
            await dialog.ShowDialog(owner);
            await sidebar.RequestAsync("sidebar-confirm", new { key, operation = "settle", accepted = dialog.Result });
        }
        catch (Exception error) { Report(error); }
    }

    private async Task WorkspaceSettingsAsync(AISidebarRow row)
    {
        if (DataContext is not AISidebar sidebar || TopLevel.GetTopLevel(this) is not Heron.ClientFramework.Shell.ShellWindow owner) return;
        try
        {
            var dialog = await CreateIconDialogAsync(sidebar, row);
            await dialog.ShowAsync(owner);
        }
        catch (Exception error) { Report(error); }
    }

    private async Task RenameAsync(AISidebarRow row)
    {
        if (DataContext is not AISidebar sidebar || TopLevel.GetTopLevel(this) is not Heron.ClientFramework.Shell.ShellWindow owner) return;
        try
        {
            var dialog = await CreateRenameDialogAsync(sidebar, row);
            await dialog.ShowAsync(owner);
        }
        catch (Exception error) { Report(error); }
    }

    private static SidebarMenuItem[] MenuItems(JsonElement actions) => actions.EnumerateArray().Select(action =>
    {
        bool Flag(string name) => action.TryGetProperty(name, out var flag) && flag.GetBoolean();
        var key = action.TryGetProperty("icon", out var icon) && icon.TryGetProperty("key", out var name) ? name.GetString() : null;
        Icon? glyph = key switch
        {
            "workspace.rename" => Icon.Edit,
            "workspace.delete" => Icon.Delete,
            "workspace.pin" or "workspace.unpin" => Icon.Pin,
            "workspace.archive" => Icon.Archive,
            "workspace.unarchive" => Icon.ArchiveArrowBack,
            "workspace.copy" => Icon.Copy,
            "workspace.fork" => Icon.Branch,
            "workspace.icon" => Icon.Options,
            "workspace.folder" => Icon.Folder,
            _ => null
        };
        return new SidebarMenuItem(action.GetProperty("id").GetString()!, action.GetProperty("label").GetString(),
            Flag("disabled"), Flag("danger"), Flag("separatorBefore"), glyph, key == "workspace.unpin",
            action.TryGetProperty("children", out var children) ? MenuItems(children) : null);
    }).ToArray();

    protected override async Task<SidebarMenu?> GetMenuAsync(ISidebarItem item)
    {
        if (item is not AISidebarRow row || DataContext is not AISidebar sidebar) return null;
        var key = Guid.NewGuid().ToString("N");
        var actions = await sidebar.RequestAsync("sidebar-menu", new { kind = row.Kind, id = row.Id, key });
        return new SidebarMenu(MenuItems(actions), async id =>
        {
            if (id == null) { await sidebar.RequestAsync("sidebar-dismiss", new { key }); return; }
            if (id == "session.id/copy" && row.Kind == "session" && row.Id is { } sessionId)
            {
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard
                    ?? throw new InvalidOperationException(Tr("sidebar.copyFailed"));
                try
                {
                    await clipboard.SetTextAsync(sessionId);
                    DesktopNotificationService.Instance.Show(Tr("sidebar.workspace"), Tr("sidebar.sessionIdCopied"), DesktopNotificationKind.Success);
                }
                finally { await sidebar.RequestAsync("sidebar-dismiss", new { key }); }
            }
            else if (id is "workspace.delete/delete" or "session.archive/archive" or "delete-archived")
            {
                await sidebar.RequestAsync("sidebar-dismiss", new { key });
                await ConfirmAsync(row, row.IsWorkspace ? "delete" : id == "delete-archived" ? id : "archive");
            }
            else if (id == "workspace.decoration/icon")
            {
                await sidebar.RequestAsync("sidebar-dismiss", new { key });
                await WorkspaceSettingsAsync(row);
            }
            else if (id == $"{row.Kind}.rename/rename")
            {
                await sidebar.RequestAsync("sidebar-dismiss", new { key });
                await RenameAsync(row);
            }
            else await sidebar.RequestAsync("sidebar-command", new { key, id });
        });
    }
}
