using System.Text.Json;
using AgMemory.Contracts;
using AgMemory.Core;
using AgMemory.Storage.LanceDb;

namespace Mem65Load;

/// <summary>The synthetic journal starts with one receipt for the entire fixture.</summary>
internal sealed class Corpus(int rows, DateTimeOffset now)
{
    internal const string Profile = "mem65-synthetic";
    internal const int Gaps = 11;
    internal const int WarmupWrites = 12;
    internal int Rows => rows;
    internal DateTimeOffset Now => now;
    internal static string Id(int index) => $"source-{index:D6}";
    internal static string Receipt(int index) => $"receipt-{index:D6}";
    internal static KnowledgeMetadata Label(int index, KnowledgeClass? kind = null) =>
        new(Id(index), 1, kind ?? (KnowledgeClass)(index % 4), FoundationStatus.None, "synthetic load", null);

    /// <summary>Build N-1 labels and N linked events, then append label N through the public service.</summary>
    internal async Task SeedAsync(KnowledgeJournalStore store)
    {
        var state = new KnowledgeState { Version = 1 };
        state.Requests.Add("bulk", new("bulk", new string('0', 64), "fixture", "fixture", 1, now));
        for (int i = 0; i < rows; i++)
        {
            string source = Id(i);
            string task = $"fixture-{i}";
            string receipt = Receipt(i);
            if (i != rows - 1) state.Metadata.Add(source, Label(i));
            var at = now.AddDays(-AgeDays(i));
            state.Presentations.Add(receipt, new(receipt, source, 1, task, at, at.AddHours(24)));
            string voteKey = JsonSerializer.Serialize(new object[] { source, 1, task, "applied" });
            state.Feedback.Add(voteKey, new(receipt, task, KnowledgeFeedbackKind.Applied, 1, at));
            if (i >= rows - 129 && i < rows - 1)
                state.Warm.Add(source, new(source, 1, at.AddDays(7)));
        }
        Check(await store.CompareExchangeAsync(Profile, 0, state, default), "bulk CAS");
        var service = Service(store);
        var label = Label(rows - 1);
        var append = await service.SetMetadataAsync(label, 0, "last");
        var replay = await service.SetMetadataAsync(label, 0, "last");
        Check(append.Revision == 1 && replay.Outcome == "replayed" && replay.Key == append.Key, "append or replay");
        await ExpectAsync("revision_conflict", () => service.SetMetadataAsync(label, 0, "stale"));
        await ExpectAsync("presentation_unavailable", () =>
            service.FeedbackAsync(Receipt(0), KnowledgeFeedbackKind.Helpful, 0, "expired"));
        Check(await store.CountRequestsAsync(Profile, default) == 2, "failed operation left a receipt");
    }

    /// <summary>Eleven representative gaps longer than a month. Only the upper endpoint is historical.</summary>
    private double AgeDays(int index)
    {
        if (index < Gaps) return 31 + index * 1.558;
        if (index >= rows - 129) return 0;
        return 40;
    }

    internal KnowledgeService Service(KnowledgeJournalStore store) => new(store, Profile, () => now);

    /// <summary>Warm the same queries in each mode before enabling the scheduled pass.</summary>
    internal async Task WarmupAsync(KnowledgeJournalStore store, KnowledgeService service)
    {
        for (int i = 0; i < WarmupWrites; i++)
        {
            await CheckLookupAsync(store, rows - 2 - i, true);
            await service.SetMetadataAsync(Label(60 + i), 1, $"prime-{i}");
        }
    }

    /// <summary>Rotate the 128 warm keys, updating a different label on each serial or paired iteration.</summary>
    internal async Task MeasurePairAsync(KnowledgeJournalStore store, KnowledgeService service,
        int i, Measurements timings, string prefix = "")
    {
        int index = rows - 2 - (i % 128);
        await timings.TimeAsync(prefix + "lookup", () => CheckLookupAsync(store, index, true));
        await timings.TimeAsync(prefix + "write", () => service.SetMetadataAsync(Label(100 + i), 1, $"write-{i}"));
    }

    /// <summary>Keep the logical lookup identical, using the whole aggregate where projection was unavailable.</summary>
    internal static Task<KnowledgeState> ReadAsync(KnowledgeJournalStore store, string source)
    {
#if BASELINE
        return store.ReadAsync(Profile, default);
#else
        return store.ReadProjectionAsync(Profile, [source], default);
#endif
    }

    /// <summary>Verify that event identity, original application and class survive projection or a cache miss.</summary>
    internal async Task CheckLookupAsync(KnowledgeJournalStore store, int index, bool warm)
    {
        string id = Id(index);
        var state = await ReadAsync(store, id);
#if !BASELINE
        Check(state.Metadata.Count == 1 && state.Presentations.Count == 1 && state.Feedback.Count == 1,
            "projection included unrelated sources");
#endif
        var utility = KnowledgeService.GetUtility(state, id, 1, now);
        Check(state.Metadata[id] == Label(index), $"metadata {id}");
        Check(state.Presentations[Receipt(index)].SourceId == id, $"receipt {id}");
        Check(state.Warm.ContainsKey(id) == warm, $"residency {id}");
        Check(utility.Presented == 1 && utility.Applied == 1 && utility.Applied30Days == (warm ? 1 : 0),
            $"event history {id}");
    }

    /// <summary>Fail if an invalid operation succeeds or returns an unrelated rejection.</summary>
    internal static async Task ExpectAsync(string reason, Func<Task> operation)
    {
        try { await operation(); }
        catch (InvalidOperationException error) when (error.Message == reason) { return; }
        throw new InvalidOperationException($"Expected {reason}");
    }

    internal static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
