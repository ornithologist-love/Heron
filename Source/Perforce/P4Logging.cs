using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Heron.Perforce;

/// <summary>
///     Optional logging bridge for <c>Heron.Perforce</c>. Hosts may assign
///     <see cref="LoggerFactory"/> at startup; otherwise logging is a no-op.
/// </summary>
public static class P4Logging
{
    private static volatile ILoggerFactory _loggerFactory = NullLoggerFactory.Instance;

    public static ILoggerFactory LoggerFactory
    {
        get => _loggerFactory;
        set => _loggerFactory = value ?? NullLoggerFactory.Instance;
    }

    internal static ILogger<T> CreateLogger<T>() => _loggerFactory.CreateLogger<T>();

    internal static ILogger CreateLogger(string categoryName) => _loggerFactory.CreateLogger(categoryName);
}
