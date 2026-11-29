using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using SkiaSharp;

namespace Heron.ClientControls.Gallery;

internal static class Program
{
    private static readonly (string Suffix, int Width, int Height, double Scale)[] CaptureProfiles =
    [
        ("", 1180, 820, 1),
        ("-min1024", 1024, 640, 1),
        ("-dpi125", 1180, 820, 1.25)
    ];

    private static readonly double[] LinearSrgb = Enumerable.Range(0, 256).Select(value =>
    {
        var srgb = value / 255.0;
        return srgb <= 0.04045 ? srgb / 12.92 : Math.Pow((srgb + 0.055) / 1.055, 2.4);
    }).ToArray();

    [STAThread]
    public static int Main(string[] args)
    {
        var capture = Array.IndexOf(args, "--capture");
        if (capture >= 0)
        {
            if (capture + 1 >= args.Length) throw new ArgumentException("--capture 缺少输出目录。");
            AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                .UseSkia().WithInterFont().SetupWithoutStarting();
            Capture(Path.GetFullPath(args[capture + 1]));
            return 0;
        }
        return AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace()
            .StartWithClassicDesktopLifetime(args);
    }

    private static void Capture(string directory)
    {
        Directory.CreateDirectory(directory);
        var images = new List<object>();
        foreach (var dark in new[] { false, true })
        {
            Application.Current!.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            var theme = dark ? "dark" : "light";
            foreach (var scene in GalleryCatalog.Scenes)
            foreach (var (suffix, width, height, scale) in CaptureProfiles)
            {
                var file = $"{scene.Id}-{theme}{suffix}.png";
                var (meanLuminance, whitePixelRatio) = CaptureScene(scene, width, height, scale, Path.Combine(directory, file));
                var warning = dark && whitePixelRatio > 0.25 ? "Dark theme pure white pixel ratio exceeds 25%." : null;
                images.Add(new { file, scene = scene.Id, theme, width, height, scale, meanLuminance, whitePixelRatio, warning });
            }
        }
        File.WriteAllText(Path.Combine(directory, "manifest.json"), JsonSerializer.Serialize(images, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static (double MeanLuminance, double WhitePixelRatio) CaptureScene(
        GalleryScene scene, int width, int height, double scale, string path)
    {
        var view = GalleryCatalog.Create(scene.Id);
        var surface = new Border
        {
            ClipToBounds = true,
            Child = new LayoutTransformControl { Child = view, LayoutTransform = new ScaleTransform(scale, scale) }
        };
        surface.Bind(Border.BackgroundProperty, new DynamicResourceExtension("BgContentBrush"));
        var window = new Window { Width = width, Height = height, Content = surface };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var size = new PixelSize(width, height);
            using var bitmap = new RenderTargetBitmap(size);
            bitmap.Render(surface);
            bitmap.Save(path, PngBitmapEncoderOptions.Default);
            using var pixels = SKBitmap.Decode(path);
            if (pixels is null || pixels.Width != width || pixels.Height != height)
                throw new InvalidOperationException($"无法读取截图像素：{path}");

            return MeasurePixels(pixels);
        }
        finally
        {
            window.Close();
            if (view is IDisposable disposable) disposable.Dispose();
        }
    }

    private static (double MeanLuminance, double WhitePixelRatio) MeasurePixels(SKBitmap bitmap)
    {
        var sum = 0.0;
        var white = 0;
        var samples = 0;
        // Sample one pixel for every 2 × 2 block across the viewport.
        for (var y = 0; y < bitmap.Height; y += 2)
        for (var x = 0; x < bitmap.Width; x += 2)
        {
            var pixel = bitmap.GetPixel(x, y);
            sum += 0.2126 * LinearSrgb[pixel.Red] + 0.7152 * LinearSrgb[pixel.Green] + 0.0722 * LinearSrgb[pixel.Blue];
            if (pixel.Alpha == 255 && pixel.Red == 255 && pixel.Green == 255 && pixel.Blue == 255) white++;
            samples++;
        }
        return (sum / samples, (double)white / samples);
    }
}
