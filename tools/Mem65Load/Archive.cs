using AgMemory.Core;
using AgMemory.Storage.LanceDb;
using Microsoft.Data.Sqlite;
using static Mem65Load.Corpus;

namespace Mem65Load;

/// <summary>Distinguish a legacy warm miss from an indexed G2 read and actual restoration on presentation.</summary>
internal static class Archive
{
    /// <summary>Check 11 long gaps and time distinct disjoint cold sources. Never read the live journal.</summary>
    internal static async Task<(int Restored, object Report)> RunAsync(
        string root, KnowledgeJournalStore store, Corpus corpus, int samples)
    {
        object? maintenance = null;
        int coldBefore = 0;
        int coldAfter = 0;
#if !BASELINE
        int scheduled = CountCold(root);
        Check((scheduled > 0) == store.AutomaticMaintenance, "automatic maintenance mode");
        var preview = await store.MaintainAsync(Profile, corpus.Now, 64, dryRun: true);
        Check(preview.Examined is > 0 and <= 64 && CountCold(root) == scheduled, "dry run altered G2");
        maintenance = await AgeAsync(store, corpus, scheduled);
        coldBefore = CountCold(root, samples);
        Check(coldBefore == samples, "not all cold targets reached G2");
#endif
        using var timings = new Measurements();
        var service = corpus.Service(store);
        for (int i = 0; i < samples; i++)
        {
            int index = ColdIndex(i);
            await timings.TimeAsync("coldLookup", () => corpus.CheckLookupAsync(store, index, false));
            await timings.TimeAsync("restoreViaPresent", () =>
                service.PresentAsync(Id(index), 1, $"return-{index}", $"restore-{index}"));
            if (i < Gaps) await CheckReturnAsync(store, corpus, index);
        }
#if !BASELINE
        coldAfter = CountCold(root, samples);
        Check(coldAfter == 0, "presented targets still in G2");
#endif
        return (samples, new { maintenance, coldBefore, coldAfter, checkedGaps = Gaps, timings = timings.Summary() });
    }

    /// <summary>Skip all timed writes by selecting rows above their range in all fixtures.</summary>
    private static int ColdIndex(int i)
    {
        if (i < Gaps) return i;
        return 630 + i;
    }

    /// <summary>Old events stay in all-time totals. Only the new exposure contributes inside the 30-day window.</summary>
    private static async Task CheckReturnAsync(KnowledgeJournalStore store, Corpus corpus, int index)
    {
        string id = Id(index);
        var state = await ReadAsync(store, id);
        var utility = KnowledgeService.GetUtility(state, id, 1, corpus.Now);
        Check(state.Warm.ContainsKey(id) && state.Metadata[id] == Label(index), "restored classification");
        Check(utility.Presented == 2 && utility.Presented30Days == 1 &&
            utility.Applied == 1 && utility.Applied30Days == 0, "historical utility");
    }

#if !BASELINE
    /// <summary>Drain already due rows at the same clock used for lookup and presentation.</summary>
    private static async Task<object> AgeAsync(KnowledgeJournalStore store, Corpus corpus, int scheduled)
    {
        var cutoff = corpus.Now;
        int examined = 0, archived = 0, promoted = 0;
        using var timings = new Measurements();
        for (int batch = 0; batch <= corpus.Rows; batch++)
        {
            int current = 0;
            await timings.TimeAsync("batch", async () =>
            {
                var result = await store.MaintainAsync(Profile, cutoff, 1024, dryRun: false);
                current = result.Examined;
                examined += current;
                archived += result.Archived;
                promoted += result.Promoted;
            });
            if (current == 0)
                return new { scheduled, examined, archived, promoted, timings = timings.Summary() };
        }
        throw new InvalidDataException("Maintenance never drained.");
    }

    /// <summary>Count all G2 rows, or only those sampled for restoration, through a read-only connection.</summary>
    internal static int CountCold(string root, int? samples = null)
    {
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, ".agmemory-knowledge", "knowledge-v2.sqlite"),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };
        using var connection = new SqliteConnection(options.ToString());
        connection.Open();
        using var query = connection.CreateCommand();
        query.Parameters.AddWithValue("$profile", Profile);
        if (samples is null)
        {
            query.CommandText = "SELECT count(*) FROM metadata WHERE profile=$profile AND generation=2";
            return Convert.ToInt32(query.ExecuteScalar());
        }
        query.CommandText = "SELECT generation FROM metadata WHERE profile=$profile AND source=$source";
        var source = query.Parameters.Add("$source", SqliteType.Text);
        int count = 0;
        for (int i = 0; i < samples; i++)
        {
            source.Value = Id(ColdIndex(i));
            if (query.ExecuteScalar() is 2L) count++;
        }
        return count;
    }
#endif
}
