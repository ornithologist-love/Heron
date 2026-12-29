using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Heron.ClientControls.Text;
using SkiaSharp;

namespace Heron.ClientControls.Files;

/// <summary>Native image preview over bytes already authorized by the host. No resource or network lookups.</summary>
public sealed class WorkspaceImagePreview : Image, IDisposable
{
    public WorkspaceImagePreview(string path, byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        if (Path.GetExtension(path).Equals(".svg", StringComparison.OrdinalIgnoreCase))
            Source = MarkdownSvg.Load(stream) ?? throw new InvalidOperationException("此 SVG 超出原生预览支持的静态绘图范围。");
        else
        {
            // Probe dimensions before allocating the Avalonia bitmap; encoded size alone is not a pixel bound.
            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            if (codec is null) throw new InvalidOperationException("无法解码此图片。");
            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > 24_000_000)
                throw new InvalidOperationException("图片尺寸过大，无法预览。");
            Source = new Bitmap(stream);
            ToolTip.SetTip(this, $"{info.Width} × {info.Height}");
        }
        Stretch = Stretch.Uniform;
        StretchDirection = StretchDirection.DownOnly;
        AutomationProperties.SetName(this, "图片预览：" + Path.GetFileName(path));
    }

    public void Dispose()
    {
        var source = Source;
        Source = null;
        (source as IDisposable)?.Dispose();
    }
}
