namespace Heron.Perforce;

public sealed class P4Exception(string message) : InvalidOperationException(message);
