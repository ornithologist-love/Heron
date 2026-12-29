using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Heron.ClientControls.Chrome;
using Heron.ClientFramework.Infrastructure;
using Serilog;
using Xunit;

namespace Heron.ClientFramework.Tests;

[Collection(nameof(ShellWindowTests))]
[Anchor("Docs/client-framework.md#bitmap-lifetime")]
public sealed class TrackedBitmapTests
{
    [Theory]
    [InlineData(false, nameof(IImage.Size))]
    [InlineData(true, nameof(IImage.Draw))]
    public void SharedBitmapFailureLogsFirstReleaseAndActualConsumerBeforePropagating(bool raw, string operation)
    {
        HeadlessAppSupport.EnsureInitialized();
        using var tracking = TrackedBitmap.ObserveImageSources();
        var bitmap = CreateBitmap(12);
        var first = new Image { Source = raw ? bitmap : new TrackedBitmap(bitmap) };
        var image = new Image { Source = raw ? bitmap : first.Source, DataContext = new Sample("private-value") };
        var panel = new Border { Child = image };
        panel.Measure(new Size(12, 12));
        panel.Arrange(new Rect(0, 0, 12, 12));
        using var target = new RenderTargetBitmap(new PixelSize(12, 12));
        using var context = target.CreateDrawingContext();
        var previous = Log.Logger;
        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "test.log");
        try
        {
            using var logger = ClientLogging.CreateLogger(path, "sample", new ClientLogPolicy());
            Log.Logger = logger;
            image.Render(context);
            Release(Assert.IsAssignableFrom<IDisposable>(first.Source));
            var source = Assert.IsType<TrackedBitmap>(image.Source);
            source.Dispose();
            if (operation == nameof(IImage.Size))
                Assert.Throws<ObjectDisposedException>(() => image.Render(context));
            else
                Assert.Throws<ObjectDisposedException>(() => source.Draw(context, image.Bounds, image.Bounds));
            using var reader = new StreamReader(SharedFileAccess.OpenRead(path));
            var log = reader.ReadToEnd();
            Assert.Contains(raw ? $"assigned by {typeof(TrackedBitmapTests).FullName}" : "TrackedBitmapTests.cs", log);
            Assert.Contains($".{nameof(Release)}(", log);
            Assert.Contains(nameof(ObjectDisposedException), log);
            Assert.Contains(operation, log);
            if (operation == nameof(IImage.Size))
                Assert.Contains($"{typeof(Image).FullName}.{nameof(Image.Render)}", log);
            Assert.Contains(typeof(Border).FullName!, log);
            Assert.Contains(typeof(Sample).FullName!, log);
            Assert.DoesNotContain("private-value", log);
        }
        finally
        {
            Log.Logger = previous;
            File.Delete(path);
            directory.Delete();
        }
    }

    private static WriteableBitmap CreateBitmap(int size) =>
        new(new PixelSize(size, size), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Release(IDisposable image) => image.Dispose();

    private sealed record Sample(string Secret);
}
