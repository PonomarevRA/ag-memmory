#if !BASELINE
using System.Diagnostics;
using AgMemory.Storage.LanceDb;

namespace Mem65Load;

/// <summary>Exercise the production scheduler once on a separate instance, tracking skips and actual overlap.</summary>
internal sealed record BackgroundPass(int BusyAttempts, double DurationMs, long StartedAt)
{
    /// <summary>Allow the measured clients to start first. As in the host, a missed lease retries after one second.</summary>
    internal static async Task<BackgroundPass> RunAsync(string root)
    {
        var store = new KnowledgeJournalStore(root) { AutomaticMaintenance = true };
        await Task.Delay(20);
        for (int busy = 0; busy < 10; busy++)
        {
            long start = Stopwatch.GetTimestamp();
            if (store.TryRunScheduledMaintenance(Corpus.Profile) is not null)
                return new(busy, Stopwatch.GetElapsedTime(start).TotalMilliseconds, start);
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
        throw new InvalidDataException("Background scheduler could not acquire the synthetic lease.");
    }

    /// <summary>Distinguish a pass overlapping the workload from one deferred until the journal became idle.</summary>
    internal object Report(long foregroundEnd) => new { BusyAttempts, DurationMs, duringLoad = StartedAt < foregroundEnd };
}
#endif
