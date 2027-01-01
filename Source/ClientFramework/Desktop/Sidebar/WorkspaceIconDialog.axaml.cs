using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using FluentIcons.Avalonia;
using FluentIcons.Common;
using Heron.ClientFramework.Infrastructure;

namespace Heron.ClientFramework.Shell;

public partial class WorkspaceIconDialog : UserControl
{
    private readonly SidebarDialog _modal = new() { Title = "工作区设置", DialogMaxWidth = 460 };
    public Task ShowAsync(Heron.ClientFramework.Shell.ShellWindow owner) => _modal.ShowAsync(owner);

    private readonly Func<object, Task<JsonElement>> _save;
    private string _color;
    private Task _pending = Task.CompletedTask;

    private readonly Func<string, Icon>? _presetIcon;
    private JsonElement _currentIcon;
    private Action? _accept;

    // Pick into a draft. No workspace identity or mutation callbacks are required.
    public static async Task<JsonElement?> PickAsync(ShellWindow owner, string title, string heading,
        JsonElement form, Func<object, Task<JsonElement>> render, Func<string, Icon>? presetIcon = null)
    {
        var view = new WorkspaceIconDialog(title, form, render, presetIcon);
        view._modal.Title = heading;
        BindPicker();
#if DEBUG
        view._restoreMode = BindPicker;
#endif
        void BindPicker()
        {
            view.IconHeading.Text = title;
            view.Workspace.IsVisible = false;
        }
        JsonElement? result = null;
        view._accept = () => result = JsonSerializer.SerializeToElement(new
        {
            icon = view._currentIcon.ValueKind == JsonValueKind.Object ? view._currentIcon : (JsonElement?)null
        });
        await view.ShowAsync(owner);
        return result;
    }

    public static WorkspaceIconDialog Create(string name, JsonElement form, Func<object, Task<JsonElement>> save,
        Func<string, Task> rename, Func<Task> delete, Func<string?, Task<JsonElement>> folders)
    {
        var view = new WorkspaceIconDialog(name, form, save);
        var directories = form;
        BindSettings();
#if DEBUG
        view._restoreMode = BindSettings;
#endif
        return view;

        void BindSettings()
        {
            view.WorkspaceSettings.IsVisible = true;
            view.WorkspaceName.Text = view.Workspace.Text;
            view.RenameButton.IsVisible = form.TryGetProperty("renamable", out var canRename) && canRename.GetBoolean();
            view.WorkspaceName.IsReadOnly = !view.RenameButton.IsVisible;
            view.DangerZone.IsVisible = form.TryGetProperty("removable", out var canRemove) && canRemove.GetBoolean();
            view.DangerMessage.Text = RemovalNotice(form);
            view.RenameButton.Click += async (_, _) => await Run(async () =>
            {
                var title = view.WorkspaceName.Text?.Trim();
                if (string.IsNullOrEmpty(title)) throw new InvalidOperationException("请输入工作区名称");
                if (title == view.Workspace.Text) return;
                await rename(title);
                view.Workspace.Text = view.WorkspaceName.Text = title;
            });
            view.AddFolder.Click += async (_, _) => await Folders(null);
            view.DeleteButton.Click += (_, _) =>
            {
                view.DeleteButton.IsVisible = false;
                view.DeleteConfirm.IsVisible = true;
            };
            view.CancelDelete.Click += (_, _) =>
            {
                view.DeleteConfirm.IsVisible = false;
                view.DeleteButton.IsVisible = true;
            };
            view.ConfirmDelete.Click += async (_, _) => await Run(async () =>
            {
                await delete();
                view._modal.Close();
            });
            RenderFolders(directories);
        }


        async Task Run(Func<Task> action)
        {
            view.IsEnabled = false;
            view.Failure.IsVisible = false;
            try { await action(); }
            catch (Exception ex) { view.Fail(ex.Message); }
            finally { view.IsEnabled = true; }
        }

        Task Folders(string? remove) => Run(async () =>
        {
            var result = await folders(remove);
            RenderFolders(directories = result);
        });

        void RenderFolders(JsonElement data)
        {
            view.Directories.Children.Clear();
            if (!data.TryGetProperty("roots", out var roots)) return;
            foreach (var root in roots.EnumerateArray())
            {
                var path = root.GetProperty("path").GetString()!;
                var line = new DockPanel { LastChildFill = true };
                if (root.TryGetProperty("userAdded", out var extra) && extra.GetBoolean())
                {
                    var remove = new Button { Content = "移除", Classes = { "contentButton", "buttonSmall", "buttonQuiet" } };
                    DockPanel.SetDock(remove, Dock.Right);
                    remove.Click += async (_, _) => await Folders(path);
                    line.Children.Add(remove);
                }
                var label = new TextBlock { Text = path, TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
                ToolTip.SetTip(label, path);
                line.Children.Add(label);
                view.Directories.Children.Add(line);
            }
        }
    }

    private WorkspaceIconDialog(string title, JsonElement form, Func<object, Task<JsonElement>> save,
        Func<string, Icon>? presetIcon = null)
    {
        InitializeComponent();
        _modal.Content = this;
        _presetIcon = presetIcon;
        _save = save;
        Workspace.Text = title;
        _color = string.Empty;
        BuildPicker(title, form, presetIcon);
#if DEBUG
        _restorePicker = () => BuildPicker(title, form, presetIcon);
        RememberFields();
#endif
    }

#if DEBUG
    private readonly Action _restorePicker;
    private Action? _restoreMode;
    private (TextBlock Title, TextBox Name, TextBox Label) _fields;
    private string? _tab;

    private void RememberFields() => _fields = (Workspace, WorkspaceName, LabelInput);

    private void InitializeComponentState()
    {
        // Restore the latest draft without replaying any save, rename or delete operation.
        var (title, name, label) = _fields;
        var (icon, color, tab) = (_currentIcon, _color, _tab);
        Workspace.Text = title.Text;
        _restorePicker();
        _restoreMode?.Invoke();
        WorkspaceName.Text = name.Text;
        LabelInput.Text = label.Text;
        _color = color;
        RenderPreview(icon);
        if (tab != null) ShowTab(tab);
        RememberFields();
    }
#endif

    private void BuildPicker(string title, JsonElement form, Func<string, Icon>? presetIcon)
    {
        var icon = form.TryGetProperty("icon", out var stored) ? stored : default;
        string? Field(string name) => icon.ValueKind == JsonValueKind.Object && icon.TryGetProperty(name, out var value)
            ? value.GetString() : null;
        _color = Field("color") ?? form.GetProperty("colors")[0].GetString()!;
        LabelInput.Text = Field("text") ?? (title.Length > 0 ? title.EnumerateRunes().First().ToString() : "工");
        foreach (var value in form.GetProperty("colors").EnumerateArray())
        {
            var color = value.GetString()!;
            var button = new Button { Tag = color, Background = Brush.Parse(color), Classes = { "swatch" } };
            AutomationProperties.SetName(button, color);
            button.Click += (_, _) => { _color = color; ApplyText(); };
            Colors.Children.Add(button);
        }
        foreach (var value in form.GetProperty("emojis").EnumerateArray())
        {
            var emoji = value.GetString()!;
            var button = new Button { Content = emoji, Tag = emoji, Classes = { "emoji" } };
            button.Click += (_, _) => Apply(new { kind = "emoji", emoji });
            Emojis.Children.Add(button);
        }
        if (presetIcon != null && form.TryGetProperty("presets", out var presets))
        {
            var tab = new Button { Content = form.GetProperty("presetTitle").GetString(), Tag = "preset", Classes = { "tab" } };
            tab.Click += ChangeTab;
            Tabs.Children.Insert(0, tab);
            foreach (var item in presets.EnumerateArray())
            {
                var key = item.GetProperty("key").GetString()!;
                var label = item.GetProperty("label").GetString()!;
                var button = new Button { Content = new FluentIcon { Icon = presetIcon(key), FontSize = 18 },
                    Tag = key, Classes = { "emoji" } };
                AutomationProperties.SetName(button, label);
                ToolTip.SetTip(button, label);
                button.Click += (_, _) => Apply(new { kind = "preset", key });
                Presets.Children.Add(button);
            }
        }
        ShowTab(Field("kind") ?? (Presets.Children.Count > 0 ? "preset" : "image"));
        RenderIcon(form);
        LabelInput.TextChanged += (_, e) =>
        {
            if (LabelInput.IsFocused && Letters.IsVisible) ApplyText();
        };
        DropArea.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            var files = e.DataTransfer.Contains(DataFormat.File);
            e.DragEffects = files ? DragDropEffects.Copy : DragDropEffects.None;
            DropArea.Classes.Set("over", files);
            e.Handled = true;
        });
        DropArea.AddHandler(DragDrop.DragLeaveEvent, (_, _) => DropArea.Classes.Remove("over"));
        DropArea.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            DropArea.Classes.Remove("over");
            e.Handled = true;
            await LoadImage(e.DataTransfer.TryGetFiles()?.OfType<IStorageFile>().FirstOrDefault());
        });
    }

    private static string RemovalNotice(JsonElement form)
    {
        var heads = new List<string>();
        if (form.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            int Count(string name) => usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
                ? value.GetInt32() : 0;
            var sessions = Count("sessions");
            var archived = Count("archived");
            if (Count("subWorkspaces") is > 0) heads.Add($"{Count("subWorkspaces")} 个子工作区");
            if (sessions > 0) heads.Add(archived > 0 ? $"{sessions} 个会话（{archived} 个已归档）" : $"{sessions} 个会话");
            if (Count("running") is > 0) heads.Add("正在运行的回合");
            if (Count("schedules") is > 0) heads.Add("关联的定时任务");
        }
        var impact = heads.Count == 0 ? "" : "涉及 " + string.Join("、", heads) + "。";
        return "删除只移除工作区登记，磁盘文件不会删除。" + impact
            + "会话会保留并归入未分组；正在运行的回合需先停止；关联的定时任务将无法继续运行；子工作区会一并移除。";
    }

    private void ShowTab(string tab)
    {
#if DEBUG
        _tab = tab;
#endif
        foreach (var button in Tabs.Children.OfType<Button>()) button.Classes.Set("current", Equals(button.Tag, tab));
        DropArea.IsVisible = tab == "image";
        Presets.IsVisible = tab == "preset";
        Emojis.IsVisible = tab == "emoji";
        Letters.IsVisible = tab == "text";
    }

    private void RenderIcon(JsonElement result)
    {
        result.TryGetProperty("icon", out var icon);
        RenderPreview(icon);
    }

    private void RenderPreview(JsonElement icon)
    {
        var hasIcon = icon.ValueKind == JsonValueKind.Object;
        var key = hasIcon && icon.TryGetProperty("key", out var preset) ? preset.GetString() : null;
        if (_presetIcon != null) Folder.Icon = _presetIcon(key ?? "");
        Folder.IsVisible = !hasIcon || key != null;
        foreach (var button in Presets.Children.OfType<Button>())
            button.Classes.Set("current", key == null ? !hasIcon && button == Presets.Children[0] : Equals(button.Tag, key));
        // A hidden dialog or a queued render can still reference the previous preview.
        Preview.Source = hasIcon && key == null ? Decode(icon.GetProperty("src").GetString()!) : null;
        _currentIcon = icon;
        var emoji = hasIcon && icon.TryGetProperty("emoji", out var field) ? field.GetString() : null;
        foreach (var button in Emojis.Children.OfType<Button>()) button.Classes.Set("current", Equals(button.Tag, emoji));
        foreach (var button in Colors.Children.OfType<Button>()) button.Classes.Set("current", Equals(button.Tag, _color));
    }

    // Rows and previews often carry the same data URI. Only displayed images should keep pixels alive.
    private static readonly Dictionary<string, WeakReference<Bitmap>> Icons = new(StringComparer.Ordinal);

    public static IImage Decode(string src)
    {
        if (Icons.TryGetValue(src, out var cached) && cached.TryGetTarget(out var existing))
            return new TrackedBitmap(existing);
        using var stream = new MemoryStream(Convert.FromBase64String(src["data:image/png;base64,".Length..]));
        var bitmap = new Bitmap(stream);
        if (Icons.Count >= 64) Icons.Remove(Icons.Keys.First());
        Icons[src] = new(bitmap);
        return new TrackedBitmap(bitmap);
    }

    private void Apply(object edit) => _pending = SaveAsync(_pending, edit);

    private async Task SaveAsync(Task previous, object edit)
    {
        await previous;
        try
        {
            var result = await _save(edit);
            if (!_modal.IsOpen) return;
            Failure.IsVisible = false;
            RenderIcon(result);
        }
        catch (Exception ex) { Fail(ex.Message); }
    }

    private void Fail(string message)
    {
        Failure.Text = message;
        Failure.IsVisible = true;
    }

    private void ApplyText()
    {
        if (!string.IsNullOrWhiteSpace(LabelInput.Text)) Apply(new { kind = "text", text = LabelInput.Text, color = _color });
    }

    private void ChangeTab(object? sender, RoutedEventArgs e) => ShowTab((string)((Button)sender!).Tag!);
    private void Reset(object? sender, RoutedEventArgs e) => Apply(new { kind = "reset" });
    private async void Done(object? sender, RoutedEventArgs e)
    {
        if (_accept != null)
        {
            IsEnabled = false;
            await _pending;
            IsEnabled = true;
            if (Failure.IsVisible || !_modal.IsOpen) return;
            _accept();
        }
        _modal.Close();
    }

    private async void PickImage(object? sender, RoutedEventArgs e)
    {
        var files = await TopLevel.GetTopLevel(this)!.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            FileTypeFilter = [new FilePickerFileType("图片") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.svg", "*.ico", "*.webp", "*.gif", "*.bmp"] }]
        });
        await LoadImage(files.FirstOrDefault());
    }

    private async Task LoadImage(IStorageFile? file)
    {
        if (file == null) return;
        try
        {
            var type = Path.GetExtension(file.Name).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "image/jpeg", ".svg" => "image/svg+xml", ".ico" => "image/x-icon",
                ".png" or ".webp" or ".gif" or ".bmp" => "image/" + Path.GetExtension(file.Name)[1..].ToLowerInvariant(),
                _ => throw new InvalidDataException("请选择图片文件")
            };
            await using var stream = await file.OpenReadAsync();
            if (stream.Length > 4 * 1024 * 1024) throw new InvalidDataException("图片不能超过 4 MB");
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            Apply(new { kind = "image", type, data = Convert.ToBase64String(buffer.ToArray()) });
        }
        catch (Exception ex) { Fail(ex.Message); }
    }
}
