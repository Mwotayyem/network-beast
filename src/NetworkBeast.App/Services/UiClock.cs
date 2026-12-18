using System.Diagnostics;

namespace NetworkBeast.App.Services;

/// <summary>Single monotonic clock shared by scan events and the map renderer (seconds since app start).</summary>
public static class UiClock
{
    private static readonly Stopwatch Watch = Stopwatch.StartNew();
    public static double Seconds => Watch.Elapsed.TotalSeconds;
}
