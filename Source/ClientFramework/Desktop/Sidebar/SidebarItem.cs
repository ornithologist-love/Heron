using Avalonia;
using Avalonia.Media;
using FluentIcons.Common;

namespace Heron.ClientFramework.Shell;

public interface ISidebarSource
{
    IEnumerable<ISidebarItem> Items { get; }
    event Action<int>? RevealRequested;
    void Search(string text);
}

public record SidebarOption(string Id, string? Label, string? Type = null, bool Selected = false);
public record SidebarMenuItem(string Id, string? Label, bool Disabled, bool Danger, bool SeparatorBefore,
    Icon? Glyph, bool Filled, SidebarMenuItem[]? Children);
public record SidebarMenu(SidebarMenuItem[] Items, Func<string?, Task> Complete);
public enum SidebarActionKind { Activate, ToggleChildren, Add, Create, View, Rename, Shortcut, Move }

public interface ISidebarItem
{
    string Title { get; }
    string? Id { get; }
    int Depth { get; }
    Thickness Indent => new(Depth * 14, 0, 0, 0);
    string? Time { get; }
    string? Detail { get; }
    bool HasDetail => !string.IsNullOrEmpty(Detail);
    string? Snippet { get; }
    bool HasSnippet => !string.IsNullOrEmpty(Snippet);
    string? HoverTime { get; }
    string? HoverState { get; }
    string? HoverPath { get; }
    bool Selected { get; }
    bool Expanded { get; }
    bool Archived { get; }
    bool Pinned { get; }
    bool Searchable { get; }
    bool Renamable { get; }
    bool Draggable { get; }
    bool Running { get; }
    bool Waiting { get; }
    bool Scheduled { get; }
    bool Done { get; }
    string? StatusTitle { get; }
    bool HasStatus => Running || Waiting || Scheduled || Done;
    bool ReserveStatus { get; }
    bool IsCard { get; }
    bool IsWorkspace { get; }
    bool IsGroup => false;
    IBrush? BranchBrush => null;
    bool IsHeading { get; }
    bool IsEntry { get; }
    bool IsEmpty { get; }
    bool IsOverflow { get; }
    bool LeaveArchived { get; }
    int ChildCount { get; }
    bool HasChildren => ChildCount > 0;
    string? ToggleTitle { get; }
    string? ActionTitle { get; }
    bool ActionActive { get; }
    bool HasAction => !string.IsNullOrEmpty(ActionTitle);
    string? PinTitle { get; }
    string? ArchiveTitle { get; }
    string? IconTitle { get; }
    string? MoreTitle { get; }
    string? CreateTitle { get; }
    string? AddTitle { get; }
    string? ViewTitle { get; }
    IReadOnlyList<SidebarOption>? ViewOptions { get; }
    bool HasOptions => ViewOptions != null;
    bool CanAdd => AddTitle != null;
    bool CanCreate => CreateTitle != null;
    bool CanEditIcon => IconTitle != null;
    bool CanArchive => ArchiveTitle != null;
    bool HasMore => MoreTitle != null;
    bool ShowPin => Pinned && !Archived && !IsCard;
    bool WorkspacePin => IsWorkspace && PinTitle != null;
    bool ItemPin => !IsWorkspace && PinTitle != null;
}

public interface ISidebarChild : ISidebarItem
{
    bool HasNext { get; }
    bool Failed { get; }
}
