namespace NetworkBeast.Core.Abstractions;

/// <summary>Local, size-bounded log. Implementations must redact identifiers and never receive secrets.</summary>
public interface IAppLog
{
    void Info(string message);
    void Warn(string message);
    void Error(string message, Exception? ex = null);
}

public sealed class NullLog : IAppLog
{
    public static NullLog Instance { get; } = new();
    public void Info(string message) { }
    public void Warn(string message) { }
    public void Error(string message, Exception? ex = null) { }
}
