using System.Buffers.Binary;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Heron.ClientFramework.Abstractions;

namespace Heron.ClientFramework.Runtime;

/// <summary>All access occurs on the desktop dispatcher. Removal is synchronous so the shell detaches views before stop.</summary>
public sealed partial class ClientPluginRegistry : IClientToolCatalog, IClientTabCatalog
{
    IReadOnlyList<(string Owner, ClientPluginTab Tab)> IClientTabCatalog.Tabs => ImportVisible<ClientPluginTab>();
    IReadOnlyList<(string Owner, ClientPluginDocuments Documents)> IClientTabCatalog.Documents => ImportVisible<ClientPluginDocuments>();

    private HashSet<string> _hiddenOwners = new(StringComparer.OrdinalIgnoreCase);
    public bool IsOwnerVisible(string owner) => Volatile.Read(ref _hiddenOwners).Contains(owner) == false;
    public void SetHiddenOwners(IEnumerable<string> owners)
    {
        var hidden = owners.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_hiddenOwners.SetEquals(hidden)) return;
        Volatile.Write(ref _hiddenOwners, hidden);
        Changed?.Invoke();
    }

    private readonly Dictionary<string, (string Owner, ClientPluginStatus Status)> _statuses = new();
    public IReadOnlyList<ClientPluginStatus> Statuses => _statuses.Values.Where(s => IsOwnerVisible(s.Owner)).Select(s => s.Status).ToArray();
    public IDisposable RegisterStatus(ClientPluginStatus status) => RegisterStatus(status.Id, status);
    public IDisposable RegisterStatus(string owner, ClientPluginStatus status)
    {
        if (!_statuses.TryAdd(status.Id, (owner, status))) throw new InvalidOperationException($"Duplicate status '{status.Id}'.");
        try { Changed?.Invoke(); } catch { _statuses.Remove(status.Id); throw; }
        return new Registration(() => { _statuses.Remove(status.Id); Changed?.Invoke(); });
    }
    private readonly Dictionary<(string, Type), (string Version, object Service)> _exports = new();
    public IDisposable Export<T>(string owner, string version, T service) where T : class
    {
        var key = (owner.ToLowerInvariant(), typeof(T));
        if (!_exports.TryAdd(key, (version, service))) throw new InvalidOperationException($"Duplicate service {owner}/{typeof(T)}.");
        try { Changed?.Invoke(); } catch { _exports.Remove(key); throw; }
        return new Registration(() => { _exports.Remove(key); Changed?.Invoke(); });
    }
    public IPluginService<T> ImportOptional<T>(string owner, string range) where T : class => new ServiceHandle<T>(this, owner.ToLowerInvariant(), Heron.ClientFramework.Plugins.PluginVersionRange.Parse(range));
    public IReadOnlyList<(string Owner, T Service)> ImportVisible<T>() where T : class =>
        _exports
            .Where(entry => entry.Key.Item2 == typeof(T) && IsOwnerVisible(entry.Key.Item1))
            .OrderBy(entry => entry.Key.Item1, StringComparer.OrdinalIgnoreCase)
            .Select(entry => (entry.Key.Item1, (T)entry.Value.Service))
            .ToArray();
    private sealed class ServiceHandle<T>(ClientPluginRegistry registry, string owner, Heron.ClientFramework.Plugins.PluginVersionRange range) : IPluginService<T> where T : class
    {
        public T? Value => registry._exports.TryGetValue((owner, typeof(T)), out var export)
            && range.Contains(Heron.ClientFramework.Plugins.PluginVersion.Parse(export.Version)) ? (T)export.Service : null;
    }
    private readonly Dictionary<string, (string Owner, ClientPluginPage Page, string? Directory)> _pages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (Bitmap Atlas, ImageBrush Regular, ImageBrush Filled)> _navigationIcons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Owner, ClientPluginCommand Command)> _commands = new(StringComparer.OrdinalIgnoreCase);
    public event Action? Changed;
#if DEBUG
    internal Action? CapturePageState(string owner) =>
        Shell.NativePageDeck.CaptureForDevelopment(id => _pages.TryGetValue(id, out var entry) &&
            string.Equals(entry.Owner, owner, StringComparison.OrdinalIgnoreCase));

    internal bool TryReleasePagePackage(string owner)
    {
        // This path is restricted to a single, explicitly releasable page. A service, tool or
        // background feature requires the module's own development lifecycle check.
        bool Owned(string id) => string.Equals(id, owner, StringComparison.OrdinalIgnoreCase);
        if (_commands.Values.Any(c => Owned(c.Owner)) || _statuses.Values.Any(s => Owned(s.Owner)) ||
            _exports.Keys.Any(key => Owned(key.Item1))) return false;
        lock (_tools)
            if (_tools.Values.Any(tool => Owned(tool.Owner))) return false;
        var pages = _pages.Values.Where(p => Owned(p.Owner)).Select(p => p.Page).ToArray();
        return pages is [{ TryReleaseView: not null, KeepMounted: false } page] &&
            Shell.NativePageDeck.TryReleaseForDevelopment(page);
    }
#endif
    public ClientPluginPage? FirstVisiblePage(string owner) => !IsOwnerVisible(owner) ? null : _pages.Values
        .Where(p => string.Equals(p.Owner, owner, StringComparison.OrdinalIgnoreCase))
        .Select(p => p.Page).OrderBy(p => p.Order).ThenBy(p => p.Id).FirstOrDefault();

    public IReadOnlyList<ClientPluginPage> AllPages => _pages.Values.Select(p => p.Page).OrderBy(p => p.Order).ThenBy(p => p.Id).ToArray();
    public IReadOnlyList<ClientPluginPage> Pages => _pages.Values.Where(p => IsOwnerVisible(p.Owner)).Select(p => p.Page).OrderBy(p => p.Order).ThenBy(p => p.Id).ToArray();
    public IReadOnlyList<ClientPluginCommand> Commands => _commands.Values.Where(c => IsOwnerVisible(c.Owner)).Select(c => c.Command).ToArray();

    /// <summary>Optional package-owned sidebar masks. The upper square is regular, the lower one selected.</summary>
    public (ImageBrush Regular, ImageBrush Filled)? GetNavigationIcons(string pageId)
    {
        if (_navigationIcons.TryGetValue(pageId, out var cached)) return (cached.Regular, cached.Filled);
        if (!_pages.TryGetValue(pageId, out var entry) || entry.Directory == null) return null;
        var path = Path.Combine(entry.Directory, "navigation.png");
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = File.OpenRead(path);
            // Bound both the file and the decoded texture before the UI thread allocates it.
            if (stream.Length is < 24 or > 128 * 1024) return null;
            Span<byte> header = stackalloc byte[24];
            stream.ReadExactly(header);
            if (BinaryPrimitives.ReadUInt64BigEndian(header) != 0x89504E470D0A1A0AUL ||
                !header[12..16].SequenceEqual("IHDR"u8)) return null;
            var width = BinaryPrimitives.ReadUInt32BigEndian(header[16..]);
            if (width is 0 or > 512 || BinaryPrimitives.ReadUInt32BigEndian(header[20..]) != 2 * width) return null;

            stream.Position = 0;
            var atlas = new Bitmap(stream);
            ImageBrush Mask(double top) => new(atlas)
            {
                SourceRect = new RelativeRect(0, top, 1, 0.5, RelativeUnit.Relative),
                Stretch = Stretch.Uniform
            };
            var pair = (atlas, Mask(0), Mask(0.5));
            _navigationIcons[pageId] = pair;
            return (pair.Item2, pair.Item3);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Missing or malformed optional artwork must not prevent a page from registering.
            System.Diagnostics.Trace.TraceWarning("Cannot load navigation icon for {0}: {1}", pageId, error.Message);
            return null;
        }
    }

    private void ReleaseNavigationIcons(string pageId)
    {
        if (_navigationIcons.Remove(pageId, out var cached)) cached.Atlas.Dispose();
    }

    public IDisposable RegisterPage(string owner, ClientPluginPage page) => RegisterPage(owner, page, null);

    internal IDisposable RegisterPage(string owner, ClientPluginPage page, string? packageDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(page.Id);
        if (!_pages.TryAdd(page.Id, (owner, page, packageDirectory))) throw new InvalidOperationException($"Duplicate page '{page.Id}'.");
        try { Changed?.Invoke(); }
        catch { _pages.Remove(page.Id); ReleaseNavigationIcons(page.Id); throw; }
        return new Registration(() => { _pages.Remove(page.Id); ReleaseNavigationIcons(page.Id); Changed?.Invoke(); });
    }

    public IDisposable RegisterCommand(string owner, ClientPluginCommand command)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command.Id);
        if (!_commands.TryAdd(command.Id, (owner, command))) throw new InvalidOperationException($"Duplicate command '{command.Id}'.");
        try { Changed?.Invoke(); } catch { _commands.Remove(command.Id); throw; }
        return new Registration(() => { _commands.Remove(command.Id); Changed?.Invoke(); });
    }

    private sealed class Registration(Action remove) : IDisposable
    {
        private Action? _remove = remove;
        public void Dispose() => Interlocked.Exchange(ref _remove, null)?.Invoke();
    }
}
