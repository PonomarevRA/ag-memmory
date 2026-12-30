#if !BASELINE
using System.Diagnostics;
using AgMemory.Core;
using AgMemory.Storage.LanceDb;
using static Mem65Load.Corpus;

namespace Mem65Load;

/// <summary>Alternate two identical journals to reduce bias from host load changing during a long run.</summary>
internal static class Paired
{
    /// <summary>Each cycle measures both modes, reversing their order every cycle. Lease telemetry is shared.</summary>
    internal static async Task<object> RunAsync(Corpus corpus, int samples)
    {
        var temp = Directory.CreateTempSubdirectory("agmemory-paired-");
        try
        {
            var off = await PrepareAsync(temp.FullName, corpus, "off", false);
            var on = await PrepareAsync(temp.FullName, corpus, "on", true);
            using var timings = new Measurements();
            var background = BackgroundPass.RunAsync(on.Root);
            for (int i = 0; i < samples; i++)
            {
                var first = (i % 2 == 0) ? off : on;
                var second = (i % 2 == 0) ? on : off;
                await first.MeasureAsync(corpus, i, timings);
                await second.MeasureAsync(corpus, i, timings);
            }
            var end = Stopwatch.GetTimestamp();
            var pass = await background;
            var paired = timings.Summary();
            int scheduled = Archive.CountCold(on.Root);
            Check(scheduled > 0 && Archive.CountCold(off.Root) == 0, "paired maintenance modes");
            return new { paired, scheduled, background = pass.Report(end) };
        }
        finally { temp.Delete(recursive: true); }
    }

    /// <summary>Prime both journals before the independent background run starts.</summary>
    private static async Task<Mode> PrepareAsync(string root, Corpus corpus, string name, bool enabled)
    {
        var path = Path.Combine(root, name);
        var store = new KnowledgeJournalStore(path) { AutomaticMaintenance = false };
        await corpus.SeedAsync(store);
        var service = corpus.Service(store);
        await corpus.WarmupAsync(store, service);
        store.AutomaticMaintenance = enabled;
        return new(path, store, service, name);
    }

    private sealed record Mode(string Root, KnowledgeJournalStore Store, KnowledgeService Service, string Name)
    {
        /// <summary>Use the same sequence of warm lookups and CAS writes as the standalone serial run.</summary>
        internal Task MeasureAsync(Corpus corpus, int i, Measurements timings) =>
            corpus.MeasurePairAsync(Store, Service, i, timings, Name + ".");
    }
}
#endif
