using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Mem65Load;

/// <summary>Empirical nearest ranks in milliseconds. A short run's p99 can equal its maximum.</summary>
internal sealed record Distribution(int Count, double First, double P50, double P95, double P99, double Maximum)
{
    /// <summary>Summarizes completed operations, excluding unsuccessful attempts reported separately.</summary>
    public static Distribution From(IEnumerable<double> observations)
    {
        double[] sorted = observations.ToArray();
        if (sorted.Length == 0) throw new InvalidOperationException("No measurements.");
        double first = sorted[0];
        Array.Sort(sorted);
        double Rank(int percent) => sorted[(sorted.Length * percent + 99) / 100 - 1];
        return new(sorted.Length, first, Rank(50), Rank(95), Rank(99), sorted[^1]);
    }
}

/// <summary>Collects storage gate histograms from this process only. One workload owns each listener.</summary>
internal sealed class Measurements : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<double>> _timings = new();
    private readonly ConcurrentDictionary<string, int> _conflicts = new();

    /// <summary>Observe each gate acquisition and release, including internal retries.</summary>
    public Measurements()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "AgMemory.Storage.LanceDb" &&
                instrument.Name is "agmemory.storage.gate.wait" or "agmemory.storage.gate.hold")
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<double>((instrument, value, _, _) => Add(instrument.Name, value));
        _listener.Start();
    }

    /// <summary>Measure successful calls. Allow exhausted optimistic retries only for mixed writers.</summary>
    public async Task<bool> TimeAsync(string metric, Func<Task> operation, bool allowConflict = false)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            await operation();
            Add(metric, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            return true;
        }
        catch (InvalidOperationException error) when (allowConflict && error.Message == "knowledge_conflict")
        {
            _conflicts.AddOrUpdate(metric, 1, (_, count) => count + 1);
            return false;
        }
    }

    /// <summary>Validate telemetry coverage and close the sample only after all workers have joined.</summary>
    public object Summary()
    {
        if (_timings["agmemory.storage.gate.wait"].Count != _timings["agmemory.storage.gate.hold"].Count)
            throw new InvalidOperationException("Unbalanced storage gate observations.");
        var milliseconds = new SortedDictionary<string, Distribution>(StringComparer.Ordinal);
        foreach (var (metric, samples) in _timings) milliseconds.Add(metric, Distribution.From(samples));
        return new { milliseconds, exhaustedConflicts = _conflicts };
    }

    private void Add(string metric, double milliseconds) =>
        _timings.GetOrAdd(metric, static _ => new()).Enqueue(milliseconds);

    public void Dispose() => _listener.Dispose();
}
