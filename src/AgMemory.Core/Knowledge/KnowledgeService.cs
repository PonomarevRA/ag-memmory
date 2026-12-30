using System.Security.Cryptography;
using System.Text.Json;
using AgMemory.Contracts;

namespace AgMemory.Core;

/// <summary>Authority-local knowledge workflow. CAS commits domain changes and replay receipts as one bounded state.</summary>
public sealed partial class KnowledgeService(IKnowledgeStore store, string profileKey, Func<DateTimeOffset>? utcNow = null)
{
    private readonly Func<DateTimeOffset> _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int MaximumRequests = 4096;
    private const int MaximumEntries = 1024;
    private const int MaximumHistoryEntries = 4096;
    private const int MaximumWarmEntries = 128;
    public Task<KnowledgeState> GetAsync(CancellationToken cancellationToken = default) => store.ReadAsync(profileKey, cancellationToken);

    /// <summary>Applies a retry-safe mutation. Request replay precedes optimistic revision checks; conflicting reuse never mutates state.</summary>
    private async Task<KnowledgeMutationResult> MutateAsync(string operation, string requestKey, object payload,
        Func<KnowledgeState, DateTimeOffset, KnowledgeMutationResult> change, CancellationToken cancellationToken,
        string? sourceId = null, string? presentation = null)
    {
        Text(requestKey, 160);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { operation, payload }, Json);
        var fingerprint = Convert.ToHexString(SHA256.HashData(bytes));
        if (store is IIndexedKnowledgeStore { SupportsIndexedWrites: true } indexed)
        {
            return await indexed.ApplyIndexedAsync(profileKey, operation, requestKey, fingerprint, sourceId,
                presentation, _utcNow, (partial, now) =>
                {
                    var result = change(partial, now);
                    CheckBounds(partial, indexed: true);
                    return result;
                }, cancellationToken).ConfigureAwait(false);
        }
        var ledger = store as IKnowledgeReplayStore;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var existing = await store.ReadAsync(profileKey, cancellationToken).ConfigureAwait(false);
            var replay = ledger is not null
                ? await ledger.ReadRequestAsync(profileKey, requestKey, cancellationToken).ConfigureAwait(false)
                : existing.Requests.GetValueOrDefault(requestKey);
            if (replay is not null)
            {
                if (replay.Fingerprint != fingerprint) throw new InvalidOperationException("request_conflict");
                return new("replayed", replay.ResultKey, replay.ResultRevision);
            }
            if (ledger is null && existing.Requests.Count >= MaximumRequests)
                throw KnowledgeQuotaException.Rejected(KnowledgeResource.ProfileRequests, existing.Requests.Count, MaximumRequests);
            // A store can opt into mutating its detached snapshot. Clone snapshots from other adapters.
            var next = existing;
            if (ledger?.ReadsDetachedState != true)
                next = JsonSerializer.Deserialize<KnowledgeState>(JsonSerializer.SerializeToUtf8Bytes(existing, Json), Json)!;
            var now = _utcNow();
            var result = change(next, now);
            next.Requests.Add(requestKey, new(requestKey, fingerprint, operation, result.Key, result.Revision, now));
            CheckBounds(next);
            next = next with { Version = existing.Version + 1 };
            if (await store.CompareExchangeAsync(profileKey, existing.Version, next, cancellationToken).ConfigureAwait(false)) return result;
        }
        throw new InvalidOperationException("knowledge_conflict");
    }

    /// <summary>Rejects unbounded documents rather than silently discarding receipts and accepting old retries as new events.</summary>
    private static void CheckBounds(KnowledgeState state, bool indexed = false)
    {
        if (!indexed)
        {
            Check(KnowledgeResource.Metadata, state.Metadata.Count, MaximumEntries);
            Check(KnowledgeResource.Presentations, state.Presentations.Count, MaximumHistoryEntries);
            Check(KnowledgeResource.Feedback, state.Feedback.Count, MaximumHistoryEntries);
        }
        Check(KnowledgeResource.Procedures, state.Procedures.Count, MaximumEntries);
        Check(KnowledgeResource.ProcedureHistory, state.ProcedureHistory.Count, MaximumHistoryEntries);
        Check(KnowledgeResource.Occurrences, state.Occurrences.Count, MaximumEntries);
        Check(KnowledgeResource.Applications, state.Applications.Count, MaximumEntries);
        Check(KnowledgeResource.Warm, state.Warm.Count, MaximumWarmEntries);

        // One mutation inserts at most one entry in each collection. Updates leave its count unchanged.
        static void Check(KnowledgeResource resource, int proposed, int maximum)
        {
            if (proposed > maximum) throw KnowledgeQuotaException.Rejected(resource, proposed - 1, maximum);
        }
    }

    /// <summary>Validates bounded nonempty text at the domain boundary; transport redaction remains the adapter's responsibility.</summary>
    private static void Text(string value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum) throw new ArgumentException("invalid_argument");
    }

    private static void Revision(long actual, long expected)
    {
        if (actual != expected) throw new InvalidOperationException("revision_conflict");
    }
    private static string HistoryKey(string key, long revision) => JsonSerializer.Serialize(new object[] { key, revision });
}
