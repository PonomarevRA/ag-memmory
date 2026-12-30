using AgMemory.Contracts;

namespace AgMemory.McpServer;

public sealed partial class LocalAgMemoryMcpRuntime
{
    /// <summary>Rank the entire eligible warm pool before truncating. Task labels and applications only affect ordering.</summary>
    private async Task<List<MemoryRecord>> ReadRankedWarmAsync(KnowledgeState state, DateTimeOffset now, CancellationToken token)
    {
        var ranks = new Dictionary<string, WarmRank>(StringComparer.Ordinal);
        foreach (var item in state.Warm.Values)
            if (HasCurrentWarmResidency(state, item.SourceId, item.SourceRevision, now))
                ranks.Add(item.SourceId, new(item));

        foreach (var item in state.Presentations.Values)
        {
            if (item.PresentedAtUtc > now || !ranks.TryGetValue(item.SourceId, out var rank) ||
                rank.Item.SourceRevision != item.SourceRevision) continue;
            rank.Tasks.Add(item.TaskKey);
        }
        foreach (var vote in state.Feedback.Values)
        {
            if (vote.Kind != KnowledgeFeedbackKind.Applied || vote.UpdatedAtUtc > now ||
                !state.Presentations.TryGetValue(vote.Receipt, out var item) || item.PresentedAtUtc > now ||
                !ranks.TryGetValue(item.SourceId, out var rank) || rank.Item.SourceRevision != item.SourceRevision) continue;
            rank.Applications.Add(vote.TaskKey);
        }

        var current = await _store.ReadKnowledgeSourcesAsync(_configuration.Scope, ranks.Keys, token).ConfigureAwait(false);
        var ordered = ranks.Values.OrderByDescending(rank => rank.Applications.Count)
            .ThenByDescending(rank => rank.Tasks.Count)
            .ThenByDescending(rank => rank.Item.ExpiresAtUtc)
            .ThenBy(rank => rank.Item.SourceId, StringComparer.Ordinal);
        var results = new List<MemoryRecord>(10);
        foreach (var rank in ordered)
        {
            if (!current.TryGetValue(rank.Item.SourceId, out var source) || !IsActive(source) ||
                !HasCurrentWarmResidency(state, source, DateTimeOffset.UtcNow)) continue;
            results.Add(source);
            if (results.Count == 10) break;
        }
        return results;
    }

    /// <summary>Repeated presentations in one self-reported task count once per current revision.</summary>
    private sealed class WarmRank(KnowledgeResidency item)
    {
        public KnowledgeResidency Item { get; } = item;
        public HashSet<string> Tasks { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Applications { get; } = new(StringComparer.Ordinal);
    }
}
