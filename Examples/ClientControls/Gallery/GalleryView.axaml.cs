using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Styling;

namespace Heron.ClientControls.Gallery;

/// <summary>
///     The Gallery workbench: grouped scenes, an independent preview window and, when it owns the
///     application, theme and scale pickers. Hosted by the standalone window and the Gallery plugin page.
/// </summary>
public sealed partial class GalleryView : UserControl
{
    private bool _ready;
    private bool _changingGroup;
    private string _scene = "components";

    public GalleryView() : this(ownsTheme: true) { }

    /// <param name="ownsTheme">False inside a host that controls the application theme; hides the picker.</param>
    public GalleryView(bool ownsTheme)
    {
        InitializeComponent();
#if DEBUG
        WatchScene(PreviewContent, () => GalleryCatalog.Create(_scene));
#endif
        ThemePicker.IsVisible = ownsTheme;
        ScalePicker.IsVisible = ownsTheme;
        Groups.ItemsSource = GalleryCatalog.Scenes.Select(scene => scene.Group).Distinct()
            .Select(group => NamedTab(group)).ToArray();
        Groups.SelectedIndex = 0;
        _ready = true;
        LoadGroup();
        DetachedFromVisualTree += (_, _) =>
        {
            DisposeContent(PreviewContent.Content);
            PreviewContent.Content = null;
        };
        AttachedToVisualTree += (_, _) => { if (PreviewContent.Content == null) LoadScene(); };
    }

    private void ChangeGroup(object? sender, SelectionChangedEventArgs args)
    {
        if (!_ready || args.Source != Groups) return;
        LoadGroup();
    }

    private void LoadGroup()
    {
        if (Groups.SelectedItem is not TabItem group) return;
        var scenes = GalleryCatalog.Scenes.Where(scene => scene.Group == (string)group.Header!)
            .Select(scene => NamedTab(scene.Title, scene.Id)).ToArray();
        _changingGroup = true;
        try
        {
            Scenes.SelectedItem = null;
            Scenes.ItemsSource = scenes;
            Scenes.SelectedItem = scenes[0];
            _scene = (string)scenes[0].Tag!;
            LoadScene();
        }
        finally
        {
            _changingGroup = false;
        }
    }

    private static TabItem NamedTab(string title, string? id = null)
    {
        var tab = new TabItem { Header = title, Tag = id };
        AutomationProperties.SetName(tab, title);
        if (id is not null) AutomationProperties.SetAutomationId(tab, $"gallery-scene-{id}");
        return tab;
    }

    private void ChangeScene(object? sender, SelectionChangedEventArgs args)
    {
        if (!_ready || _changingGroup || args.Source != Scenes || Scenes.SelectedItem is not TabItem scene) return;
        _scene = (string)scene.Tag!;
        LoadScene();
    }

    private void ChangeTheme(object? sender, SelectionChangedEventArgs args)
    {
        if (!_ready || args.Source != ThemePicker) return;
        Application.Current!.RequestedThemeVariant = ThemePicker.SelectedIndex == 1 ? ThemeVariant.Dark : ThemeVariant.Light;
    }

    private void ChangeScale(object? sender, SelectionChangedEventArgs args)
    {
        if (!_ready || args.Source != ScalePicker) return;
        var scale = ScalePicker.SelectedIndex switch { 1 => 1.25, 2 => 1.5, _ => 1.0 };
        PreviewTransform.LayoutTransform = new ScaleTransform(scale, scale);
    }

    private void LoadScene()
    {
        DisposeContent(PreviewContent.Content);
        PreviewContent.Content = GalleryCatalog.Create(_scene);
    }

    private void OpenPreviewWindow(object? sender, RoutedEventArgs args)
    {
        var scene = _scene;
        var window = new Window { Title = "控件独立预览", Width = 900, Height = 700, Content = GalleryCatalog.Create(scene) };
#if DEBUG
        WatchScene(window, () => GalleryCatalog.Create(scene));
#if GALLERY_PLUGIN
        Previews.Add(window);
        window.Closed += (_, _) => Previews.Remove(window);
#endif
#endif
        window.Closed += (_, _) => DisposeContent(window.Content);
        if (TopLevel.GetTopLevel(this) is Window owner) window.Show(owner);
        else window.Show();
    }

    private static void DisposeContent(object? content)
    {
        if (content is IDisposable disposable) disposable.Dispose();
    }
}
