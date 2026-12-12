using System.Globalization;
using AgMemory.Contracts;
using Microsoft.Data.Sqlite;

namespace AgMemory.Storage.LanceDb;

internal sealed partial class RecallPostingIndex
{
    /// <summary>Ranks matching postings only; BM25 statistics exclude every ineligible type, lifecycle and expired row.</summary>
    public MemoryLexicalRecallPage Search(MemorySearchEligibility eligibility, IReadOnlyList<string> terms, int limit,
        bool bm25, CancellationToken token)
    {
        var predicate = EligiblePredicate(eligibility);
        var placeholders = string.Join(",", Enumerable.Range(0, terms.Count).Select(index => "$t" + index));
        var best = new List<(string Id, double Score)>(limit);
        // Postings are unique by (term,id). Group in SQLite for lexical overlap, keeping
        // canonical ordinal ID ties and the pre-dedup cutoff in the common managed selector.
        var join = " FROM postings p CROSS JOIN documents d INDEXED BY posting_eligibility ON d.id=p.id WHERE " +
            predicate + " AND p.term IN (" + placeholders + ")";
        var postingRows = bm25
            ? RankBm25(best, limit, terms, predicate, join, token)
            : RankOverlap(best, limit, terms, join, token);
        var items = ReadRankedDocuments(best, token);
        var queryExecutions = (bm25 ? 3 : 1) + (best.Count == 0 ? 0 : 1);
        return new(items, new(postingRows, 0, best.Count, queryExecutions, 4)
        { Provider = "sqlite-postings-v1", RowCountMeaning = "native_build_rows_plus_matching_postings_excludes_sqlite_internal_metadata_reads" });
    }

    /// <summary>Count matching postings without decoding the same document ID once per query term.</summary>
    private long RankOverlap(List<(string Id, double Score)> best, int limit, IReadOnlyList<string> terms,
        string join, CancellationToken token)
    {
        // One term has at most one posting per document and needs neither grouping nor sorting.
        var sql = terms.Count == 1 ? "SELECT p.id,1" + join : "SELECT p.id,count(*)" + join + " GROUP BY p.id";
        using var command = QueryCommand(sql, terms);
        using var reader = command.ExecuteReader();
        long rows = 0;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var matches = reader.GetInt64(1);
            rows += matches;
            Retain(best, reader.GetString(0), (double)matches / terms.Count, limit);
        }
        return rows;
    }

    /// <summary>Accumulate BM25 in original posting order to preserve floating-point scores and ties.</summary>
    private long RankBm25(List<(string Id, double Score)> best, int limit, IReadOnlyList<string> terms,
        string predicate, string join, CancellationToken token)
    {
        long documents, tokens;
        using (var statistics = Command("SELECT count(*),coalesce(sum(d.length),0) FROM documents d WHERE " + predicate))
        {
            using var reader = statistics.ExecuteReader();
            reader.Read();
            documents = reader.GetInt64(0);
            tokens = reader.GetInt64(1);
        }
        var frequencies = new Dictionary<string, long>(StringComparer.Ordinal);
        using (var df = QueryCommand("SELECT p.term,count(*)" + join + " GROUP BY p.term", terms))
        using (var counts = df.ExecuteReader())
        {
            while (counts.Read()) frequencies.Add(counts.GetString(0), counts.GetInt64(1));
        }
        long postingRows = 0;
        using (var command = QueryCommand("SELECT p.id,d.length,p.term,p.frequency" + join + " ORDER BY p.id,p.ordinal", terms))
        using (var reader = command.ExecuteReader())
        {
            string? id = null;
            var score = 0d;
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested(); postingRows++;
                var next = reader.GetString(0);
                if (id is not null && id != next) { Retain(best, id, score, limit); score = 0; }
                id = next;
                if (documents == 0 || tokens == 0) continue;
                var length = reader.GetInt32(1);
                var frequency = reader.GetInt32(3);
                var df = frequencies[reader.GetString(2)];
                var normalization = 1.2d * (.25d + .75d * length / ((double)tokens / documents));
                score += Math.Log(1d + (documents - df + .5d) / (df + .5d)) * frequency * 2.2d / (frequency + normalization);
            }
            if (id is not null) Retain(best, id, score, limit);
        }
        return postingRows;
    }

    /// <summary>Reads the retained IDs in one bound statement, with deduplication still applied in provider rank order.</summary>
    private List<MemoryLexicalRecallItem> ReadRankedDocuments(IReadOnlyList<(string Id, double Score)> best, CancellationToken token)
    {
        var items = new List<MemoryLexicalRecallItem>(best.Count);
        if (best.Count == 0) return items;

        var values = string.Join(",", Enumerable.Range(0, best.Count).Select(index => $"($id{index},{index})"));
        using var command = Command($"WITH ranked(id, position) AS (VALUES {values}) " +
            "SELECT d.type,d.content,d.importance,d.confidence,d.updated,d.dedup,ranked.position " +
            "FROM ranked JOIN documents d ON d.id=ranked.id ORDER BY ranked.position");
        for (var index = 0; index < best.Count; index++)
            Bind(command, "$id" + index, best[index].Id);

        var deduplicated = new HashSet<string>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        var position = 0;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (reader.GetInt32(6) != position) throw new IOException("A ranked recall document is missing from the derived index.");
            var candidate = best[position++];
            var deduplicationKey = reader.GetString(5);
            if (!deduplicated.Add(deduplicationKey)) continue;
            items.Add(new(new(candidate.Id), Enum.Parse<MemoryRecordType>(reader.GetString(0)), reader.GetString(1),
                reader.GetDouble(2), reader.GetDouble(3), DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture), candidate.Score)
                { DeduplicationKey = deduplicationKey });
        }
        if (position != best.Count) throw new IOException("A ranked recall document is missing from the derived index.");
        return items;
    }

    /// <summary>Keeps score-descending, ordinal-ID order while retaining only the requested pre-dedup provider limit.</summary>
    private static void Retain(List<(string Id, double Score)> best, string id, double score, int limit)
    {
        // Broad queries often tie. Reject a losing ID before walking the full retained prefix.
        if (best.Count == limit && !RanksBefore(id, score, best[^1])) return;
        var position = 0;
        while (position < best.Count && !RanksBefore(id, score, best[position])) position++;
        if (best.Count == limit) best.RemoveAt(best.Count - 1);
        best.Insert(position, (id, score));
    }

    /// <summary>Use .NET ordinal ordering even when SQLite orders non-BMP IDs by their UTF-8 bytes.</summary>
    private static bool RanksBefore(string id, double score, (string Id, double Score) other) =>
        score > other.Score || score == other.Score && string.CompareOrdinal(id, other.Id) < 0;

    /// <summary>Quotes fixed enum/time values only; query terms are always parameters.</summary>
    private static string EligiblePredicate(MemorySearchEligibility eligibility)
    {
        var status = eligibility.RequiredLifecycleStatus.ToString().Replace("'", "''", StringComparison.Ordinal);
        var now = eligibility.AsOfUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        var predicate = $"d.status='{status}' AND (d.expires IS NULL OR d.expires>'{now}')";
        if (eligibility.Types is { Count: > 0 })
            predicate += " AND d.type IN (" + string.Join(",", eligibility.Types.Select(type => "'" + type.ToString().Replace("'", "''", StringComparison.Ordinal) + "'")) + ")";
        return predicate;
    }

    private SqliteCommand QueryCommand(string sql, IReadOnlyList<string> terms)
    {
        var command = Command(sql);
        for (var index = 0; index < terms.Count; index++) Bind(command, "$t" + index, terms[index]);
        return command;
    }
}
