using System.Globalization;
using AgMemory.Contracts;

namespace AgMemory.Storage.LanceDb;

public sealed partial class LanceDbMemoryStore
{
    /// <summary>Scans only eligible canonical keys and versions for explicit diagnostics. No source text leaves this lease.</summary>
    public async Task<IReadOnlyDictionary<string, long>> ReadKnowledgeRevisionsAsync(MemoryScope scope, CancellationToken token)
    {
        scope.Validate();
        ThrowIfDisposed();
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(token).ConfigureAwait(false);
            var eligibility = new MemorySearchEligibility(new([new(scope)]), null, DateTimeOffset.UtcNow);
            using var table = await OpenTableAsync(RecordsTable, token).ConfigureAwait(false);
            using var scan = table.Query().Select(["id", "version"]).Where(BuildEligibilityPredicate(eligibility));
            using var reader = await scan.ToBatches(maxBatchLength: 1024).ConfigureAwait(false);
            var revisions = new Dictionary<string, long>(StringComparer.Ordinal);
            await foreach (var batch in reader.WithCancellation(token).ConfigureAwait(false))
            using (batch)
            {
                for (var row = 0; row < batch.Length; row++)
                {
                    var version = long.Parse(Required(batch, "version", row), CultureInfo.InvariantCulture);
                    revisions.Add(Required(batch, "id", row), version);
                }
            }
            return revisions;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Hydrates one ordered page or warm pool in one exact-scope read. Callers also verify each expected revision.</summary>
    public async Task<IReadOnlyDictionary<string, MemoryRecord>> ReadKnowledgeSourcesAsync(MemoryScope scope,
        IReadOnlyCollection<string> sourceIds, CancellationToken token)
    {
        scope.Validate();
        ThrowIfDisposed();
        if (sourceIds.Count > 128) throw new ArgumentOutOfRangeException(nameof(sourceIds));
        var records = new Dictionary<string, MemoryRecord>(StringComparer.Ordinal);
        if (sourceIds.Count == 0) return records;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(token).ConfigureAwait(false);
            var eligibility = new MemorySearchEligibility(new([new(scope)]), null, DateTimeOffset.UtcNow);
            var ids = string.Join(",", sourceIds.Select(Literal));
            var predicate = $"({BuildEligibilityPredicate(eligibility)}) AND id IN ({ids})";
            foreach (var record in await ReadRecordsAsync(predicate, token).ConfigureAwait(false))
                if (record.Scope == scope && eligibility.IsEligible(record)) records.Add(record.Id.Value, record);
            return records;
        }
        finally { _gate.Release(); }
    }
}
