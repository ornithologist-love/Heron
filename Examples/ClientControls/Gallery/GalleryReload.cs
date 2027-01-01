#if DEBUG
using Avalonia.Controls;
using Heron.ClientControls.Gallery.Pages;

namespace Heron.ClientControls.Gallery;

public sealed partial class GalleryView : IDevelopmentViewState
{
#if GALLERY_PLUGIN
    // A preview can have a framework control (e.g. Grid) as its root.
    private static readonly HashSet<Window> Previews = [];

    internal static void ClosePreviews()
    {
        foreach (var window in Previews.ToArray()) window.Close();
    }
#endif

    void IDevelopmentViewState.Capture(Dictionary<string, string> state)
    {
        state["scene"] = _scene;
        if (PreviewContent.Content is not ComponentsPreviewPage page) return;
        state["draft"] = page.SampleInput.Text ?? "";
        state["index"] = page.SampleSelect.SelectedIndex.ToString();
    }

    void IDevelopmentViewState.Restore(IReadOnlyDictionary<string, string> state)
    {
        var scene = GalleryCatalog.Scenes.FirstOrDefault(x => x.Id == state.GetValueOrDefault("scene"));
        if (scene == null) return;
        Groups.SelectedItem = Groups.Items.OfType<TabItem>().First(t => Equals(t.Header, scene.Group));
        Scenes.SelectedItem = Scenes.Items.OfType<TabItem>().First(t => Equals(t.Tag, scene.Id));
        if (PreviewContent.Content is not ComponentsPreviewPage page) return;
        if (state.TryGetValue("draft", out var draft)) page.SampleInput.Text = draft;
        if (int.TryParse(state.GetValueOrDefault("index"), out var index) && index >= 0 && index < page.SampleSelect.ItemCount)
            page.SampleSelect.SelectedIndex = index;
    }

    private static void WatchScene(ContentControl slot, Func<Control> create) =>
        ViewHotReload.Bind(slot, create, TransferState, typeof(GalleryCatalog), typeof(GalleryView));

    private static void TransferState(Control current, Control next)
    {
        if (current is ComponentsPreviewPage before && next is ComponentsPreviewPage after)
        {
            EditorState.Read(before.SampleInput).Apply(after.SampleInput);
            after.SampleSelect.SelectedIndex = before.SampleSelect.SelectedIndex;
        }
    }
}
#endif
