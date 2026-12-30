#if !BASELINE
using System.Diagnostics;
using AgMemory.Storage.LanceDb;
using static Mem65Load.Corpus;

namespace Mem65Load;

/// <summary>Verify the journal's page and overview contracts on one unchanged synthetic snapshot.</summary>
internal static class Pages
{
    /// <summary>Time both calls at position 51 and the last page. Exact scopes here contain every source.</summary>
    internal static async Task<object> VerifyAsync(KnowledgeJournalStore store, int rows)
    {
        var revisions = new Dictionary<string, long>(rows, StringComparer.Ordinal);
        for (int i = 0; i < rows; i++) revisions.Add(Id(i), 1);
        var reports = new List<object>();
        foreach (int offset in new[] { 50, (rows - 1) / 50 * 50 })
        {
            int expected = Math.Min(50, rows - offset);
            long started = Stopwatch.GetTimestamp();
            var page = await store.ReadPageAsync(Profile, offset, 50);
            double pageMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            started = Stopwatch.GetTimestamp();
            var view = await store.ReadOverviewAsync(Profile, revisions, offset, 50, default);
            double overviewMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Check(view.Usage.CurrentMetadata == rows && view.Usage.StoredMetadata == rows, "overview totals");
            Check(view.SourceIds.Count == expected && page.Metadata.Count == expected, "page size");
            for (int i = 0; i < expected; i++)
            {
                string id = Id(offset + i);
                Check(view.SourceIds[i] == id && page.Metadata[id].Class == Label(offset + i).Class, "page class");
            }
            reports.Add(new { offset, expected, pageMs, overviewMs, view.Usage.ColdMetadata });
        }
        return reports;
    }
}
#endif
