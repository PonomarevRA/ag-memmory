using System.Diagnostics;
using AgMemory.Contracts;
using AgMemory.Core;
using AgMemory.Storage.LanceDb;
using static Mem65Load.Corpus;

namespace Mem65Load;

/// <summary>Measure matched operations before changing the number of labels or exercising archive recall.</summary>
internal sealed class Workload(string root, Corpus corpus, int samples, bool automaticMaintenance)
{
    private object? _background = null;

    /// <summary>Only the independent scheduler probe performs automatic maintenance.</summary>
    private KnowledgeJournalStore Open(bool preparing = false)
    {
        var store = new KnowledgeJournalStore(root);
#if !BASELINE
        store.AutomaticMaintenance = !preparing && automaticMaintenance;
#endif
        return store;
    }

    /// <summary>Seed once, reopen, exercise the public calls, then reconcile an independent full read.</summary>
    internal async Task<object> RunAsync()
    {
        var started = Stopwatch.GetTimestamp();
        await corpus.SeedAsync(Open(preparing: true));
        double fixtureMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        long allocation = GC.GetTotalAllocatedBytes(true);
        started = Stopwatch.GetTimestamp();
        var store = Open(preparing: true);
        await corpus.CheckLookupAsync(store, 0, false);
        double reopenAndReadMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        long reopenAllocatedBytes = GC.GetTotalAllocatedBytes(true) - allocation;
        await corpus.WarmupAsync(store, corpus.Service(store));
        store = Open();
        var service = corpus.Service(store);
        var serial = await SerialAsync(store, service);
        var mixed = await MixedAsync();
        var history = await Archive.RunAsync(root, store, corpus, samples);
        object? pages = null;
#if !BASELINE
        pages = await Pages.VerifyAsync(store, corpus.Rows);
#endif
        await CompeteAsync();
        int accepted = await BoundaryAsync(service);
        var final = await ReconcileAsync(mixed.Labels, mixed.Presentations, history.Restored, accepted);
        long databaseBytes = new FileInfo(Path.Combine(root, ".agmemory-knowledge", "knowledge-v2.sqlite")).Length;
        return new
        {
            automaticMaintenance, fixtureMs, reopenAndReadMs, reopenAllocatedBytes, databaseBytes, serial,
            mixed = mixed.Report, background = _background, archive = history.Report, pages, extraClassesAccepted = accepted,
            rejectedStaleWriters = 1, final
        };
    }

    /// <summary>Reconcile committed mutations with the full export and every retained feedback link.</summary>
    private async Task<object> ReconcileAsync(int mixedLabels, int mixedEvents, int restored, int accepted)
    {
        var state = await Open().ReadAsync(Profile, default);
        int receipts = await Open().CountRequestsAsync(Profile, default);
        // Two fixture commits and one successful racing writer are outside the timed loops.
        int expectedWrites = 3 + WarmupWrites + (3 * samples) + mixedLabels + mixedEvents + restored + accepted;
        Check(state.Version == expectedWrites && receipts == expectedWrites, "versions and receipts");
        Check(state.Metadata.Count == corpus.Rows + accepted, "label count");
        Check(state.Presentations.Count == corpus.Rows + samples + mixedEvents + restored, "exposure count");
        Check(state.Feedback.Count == corpus.Rows + samples, "vote count");
        Check(state.Metadata[Id(55)].MetadataRevision == 2, "competing metadata revision");
        for (int i = 0; i < accepted; i++)
            Check(state.Metadata[Id(corpus.Rows + i)] == Label(corpus.Rows + i, (KnowledgeClass)i), "extra class");
        foreach (var vote in state.Feedback.Values)
            Check(state.Presentations[vote.Receipt].TaskKey == vote.TaskKey, "dangling vote");
        return new { state.Version, receipts, labels = state.Metadata.Count,
            presentations = state.Presentations.Count, votes = state.Feedback.Count };
    }

    /// <summary>Read the same 128 warm rows and rotate through disjoint labels for CAS writes.</summary>
    private async Task<object> SerialAsync(KnowledgeJournalStore store, KnowledgeService service)
    {
        using var timings = new Measurements();
        for (int i = 0; i < samples; i++)
            await corpus.MeasurePairAsync(store, service, i, timings);
        for (int i = 0; i < samples; i++)
        {
            KnowledgePresentation? exposure = null;
            await timings.TimeAsync("present", async () =>
                exposure = await service.PresentAsync(Id(100 + i), 1, $"serial-{i}", $"present-{i}"));
            await timings.TimeAsync("feedback", () =>
                service.FeedbackAsync(exposure!.Receipt, KnowledgeFeedbackKind.Applied, 0, $"feedback-{i}"));
        }
        return timings.Summary();
    }

    /// <summary>Two readers, one metadata writer and one presenter contend on independent journal instances.</summary>
    private async Task<(int Labels, int Presentations, object Report)> MixedAsync()
    {
        using var timings = new Measurements();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readerA = ReadLoopAsync(Open(), timings, start.Task);
        var readerB = ReadLoopAsync(Open(), timings, start.Task);
        var metadata = WriteLoopAsync(corpus.Service(Open()), timings, start.Task, present: false);
        var events = WriteLoopAsync(corpus.Service(Open()), timings, start.Task, present: true);
#if !BASELINE
        var background = automaticMaintenance ? BackgroundPass.RunAsync(root) : null;
#endif
        start.SetResult();
        await Task.WhenAll(readerA, readerB, metadata, events);
#if !BASELINE
        var end = Stopwatch.GetTimestamp();
        if (background is not null) _background = (await background).Report(end);
#endif
        return (await metadata, await events, timings.Summary());
    }

    /// <summary>Read untouched rows so contention cannot invalidate the expected revision or event history.</summary>
    private async Task ReadLoopAsync(KnowledgeJournalStore store, Measurements timings, Task start)
    {
        await start;
        for (int i = 0; i < samples; i++)
            await timings.TimeAsync("lookup", () => corpus.CheckLookupAsync(store, 20 + (i % 32), false));
    }

    /// <summary>Count committed requests independently of attempts for the final ledger check.</summary>
    private async Task<int> WriteLoopAsync(KnowledgeService service, Measurements timings, Task start, bool present)
    {
        await start;
        int committed = 0;
        for (int i = 0; i < samples; i++)
        {
            bool success;
            if (present)
                success = await timings.TimeAsync("present", () =>
                    service.PresentAsync(Id(100 + i), 1, $"mixed-{i}", $"event-{i}"), allowConflict: true);
            else
                success = await timings.TimeAsync("write", () =>
                    service.SetMetadataAsync(Label(370 + i), 1, $"mixed-write-{i}"), allowConflict: true);
            if (success) committed++;
        }
        return committed;
    }

    /// <summary>Two independent clients target the same revision. Exactly one must commit.</summary>
    private async Task CompeteAsync()
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = TryChangeAsync(corpus.Service(Open()), "race-1", start.Task);
        var second = TryChangeAsync(corpus.Service(Open()), "race-2", start.Task);
        start.SetResult();
        var results = await Task.WhenAll(first, second);
        Check(results[0] != results[1], "competing writers");
    }

    /// <summary>Only an explicit stale-revision rejection counts as a correct losing writer.</summary>
    private static async Task<bool> TryChangeAsync(KnowledgeService service, string request, Task start)
    {
        await start;
        try
        {
            var result = await service.SetMetadataAsync(Label(55), 1, request);
            Check(result.Revision == 2, "winning revision");
            return true;
        }
        catch (InvalidOperationException error) when (error.Message == "revision_conflict") { return false; }
    }

    /// <summary>At 1,024 labels the legacy service rejects every class. Indexed storage must admit each.</summary>
    private async Task<int> BoundaryAsync(KnowledgeService service)
    {
        int accepted = 0;
        foreach (var kind in Enum.GetValues<KnowledgeClass>())
        {
            var label = Label(corpus.Rows + (int)kind, kind);
#if BASELINE
            await ExpectAsync("knowledge_capacity_exceeded", () => service.SetMetadataAsync(label, 0, $"extra-{kind}"));
#else
            var result = await service.SetMetadataAsync(label, 0, $"extra-{kind}");
            Check(result.Outcome == "updated" && result.Revision == 1, $"append {kind}");
            accepted++;
#endif
        }
        return accepted;
    }
}
