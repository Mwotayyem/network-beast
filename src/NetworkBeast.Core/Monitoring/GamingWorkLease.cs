namespace NetworkBeast.Core.Monitoring;

/// <summary>A bounded operation is cancelled when Gaming Mode starts; it never resumes automatically.</summary>
public sealed class GamingWorkLease : IDisposable
{
    private readonly MonitoringEngine _engine;
    private readonly CancellationTokenSource _source;
    public CancellationToken Token { get; }

    public GamingWorkLease(MonitoringEngine engine, CancellationToken cancellationToken)
    {
        _engine = engine;
        _source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Token = _source.Token;
        engine.GameModeChanged += OnGaming;
        // Close the race between the initial UI check and starting work, including confirmation dialogs.
        engine.PollGameOnce();
        if (engine.IsGaming) OnGaming(true);
    }

    private void OnGaming(bool gaming)
    {
        if (!gaming) return;
        try { _source.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        _engine.GameModeChanged -= OnGaming;
        _source.Dispose();
    }
}
