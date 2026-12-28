using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Serilog;

namespace Heron.ClientFramework.Infrastructure;

/// <summary>A bitmap shared by Image controls. Dispose only before publishing it to the UI.</summary>
public sealed class TrackedBitmap : IImage, IDisposable
{
    // An image can be reused by a popup, a sidebar and a plugin. Never keep it alive for diagnostics.
    private static readonly ConditionalWeakTable<Bitmap, Lifetime> Lifetimes = new();
    private static long _lastID;

    private sealed class Lifetime(Bitmap bitmap, string origin)
    {
        public readonly long ID = Interlocked.Increment(ref _lastID);
        public readonly Bitmap Bitmap = bitmap;
        public readonly string Origin = origin;
        public readonly int OriginThread = Environment.CurrentManagedThreadId;
        public string? Disposal;
    }

    private readonly Lifetime _lifetime;
    private readonly WeakReference<Image>? _target;

    public TrackedBitmap(Bitmap bitmap, [CallerFilePath] string file = "",
        [CallerMemberName] string member = "", [CallerLineNumber] int line = 0)
    {
        ArgumentNullException.ThrowIfNull(bitmap);
        _lifetime = Lifetimes.GetValue(bitmap, b => new Lifetime(b, $"{Path.GetFileName(file)}:{line} {member}"));
    }

    private TrackedBitmap(Lifetime lifetime, Image image)
    {
        _lifetime = lifetime;
        _target = new(image);
    }

    /// <summary>Install once before the host builds its UI, including plugin and XAML images.</summary>
    public static IDisposable ObserveImageSources() =>
        Image.SourceProperty.Changed.AddClassHandler<Image>(static (image, change) =>
        {
            var lifetime = change.NewValue switch
            {
                TrackedBitmap tracked when !tracked.IsFor(image) => tracked._lifetime,
                Bitmap bitmap => Lifetimes.GetValue(bitmap, FirstBinding),
                _ => null
            };
            // Keep the binding, and give each consumer its own weak link to the rendering control.
            if (lifetime != null)
                image.SetCurrentValue(Image.SourceProperty, new TrackedBitmap(lifetime, image));
        });

    private bool IsFor(Image image) =>
        _target?.TryGetTarget(out var target) == true && ReferenceEquals(target, image);

    private static Lifetime FirstBinding(Bitmap bitmap)
    {
        // A plugin or XAML may hand us a raw bitmap. Capture the assigner once, never on a render.
        var caller = new StackTrace(false).GetFrames().Select(frame => frame.GetMethod())
            .FirstOrDefault(method => method?.DeclaringType is { } type &&
                type != typeof(TrackedBitmap) && type.DeclaringType != typeof(TrackedBitmap) &&
                type.Assembly != typeof(object).Assembly && type.Assembly != typeof(Bitmap).Assembly &&
                type.Assembly != typeof(Image).Assembly);
        return new Lifetime(bitmap, caller == null
            ? "Image.Source"
            : $"Image.Source assigned by {caller.DeclaringType!.FullName}.{caller.Name}");
    }

    public Size Size
    {
        get
        {
            try { return _lifetime.Bitmap.Size; }
            catch (Exception error)
            {
                LogFailure(nameof(Size), error);
                throw;
            }
        }
    }

    public void Draw(DrawingContext context, Rect sourceRect, Rect destRect)
    {
        try { ((IImage)_lifetime.Bitmap).Draw(context, sourceRect, destRect); }
        catch (Exception error)
        {
            LogFailure(nameof(Draw), error);
            throw;
        }
    }

    public void Dispose()
    {
        var disposal = $"{DateTimeOffset.UtcNow:O} tid={Environment.CurrentManagedThreadId}\n{new StackTrace(1, false)}";
        if (Interlocked.CompareExchange(ref _lifetime.Disposal, disposal, null) == null)
            _lifetime.Bitmap.Dispose();
    }

    private void LogFailure(string operation, Exception error)
    {
        string? view = null, dataContext = null;
        if (_target?.TryGetTarget(out var image) == true && image.CheckAccess())
        {
            view = string.Join(" > ", image.GetSelfAndVisualAncestors().Select(v => v.GetType().FullName));
            dataContext = image.DataContext?.GetType().FullName;
        }
        // The exception stack ends at this wrapper. Include the rendering caller as well.
        var stack = $"{new StackTrace(error, false)}{new StackTrace(2, false)}";
        Log.ForContext<TrackedBitmap>().Fatal(
            "Bitmap {Operation} failed type={ExceptionType} hresult={HResult} bitmap_id={BitmapID} origin={Origin} " +
            "origin_tid={OriginThread} view={View} data_context={DataContextType} first_dispose={FirstDispose} " +
            "access_stack={AccessStack}",
            operation, error.GetType().FullName, error.HResult, _lifetime.ID,
            _lifetime.Origin, _lifetime.OriginThread, view, dataContext,
            Volatile.Read(ref _lifetime.Disposal) ?? "not observed by wrapper", stack);
    }
}
