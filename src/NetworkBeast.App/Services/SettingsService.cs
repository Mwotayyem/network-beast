using NetworkBeast.Core.Abstractions;
using NetworkBeast.Core.Models;

namespace NetworkBeast.App.Services;

/// <summary>
/// Owns the current settings. Updates clone → mutate → normalize → save → atomically swap, so background
/// loops always read a consistent object.
/// </summary>
public sealed class SettingsService(ISettingsStore store, IAppLog log)
{
    private AppSettings _current = store.Load();

    public AppSettings Current => _current;
    public string Path => store.SettingsPath;

    /// <summary>Raised on the calling thread with (old, new).</summary>
    public event Action<AppSettings, AppSettings>? Changed;

    public void Update(Action<AppSettings> mutate)
    {
        var old = _current;
        var next = old.Clone();
        mutate(next);
        next.Normalize();
        try { store.Save(next); }
        catch (Exception ex) { log.Error("Saving settings failed", ex); }
        _current = next;
        Changed?.Invoke(old, next);
    }
}
