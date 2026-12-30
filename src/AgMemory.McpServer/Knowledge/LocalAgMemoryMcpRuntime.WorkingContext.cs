using System.Text.Json;
using System.Runtime.CompilerServices;
using AgMemory.Contracts;
using AgMemory.Core;
using AgMemory.Storage.LanceDb;

namespace AgMemory.McpServer;

public sealed partial class LocalAgMemoryMcpRuntime
{
    private const int MaximumWorkingContextBudget = 8192;
    private const int WorkingContextCandidates = 64;
    private const string WorkingContextPolicy = "knowledge-working-v2";

    /// <summary>
    /// Builds a bounded shared-authority response. Nonempty queries use the configured canonical ranking;
    /// empty working requests hydrate only current warm entries. Required L2 is never silently truncated.
    /// </summary>
    public Task<AgentResponse<KnowledgeContextView>> WorkingContextAsync(string query, int budget = 2048,
        string mode = "working", CancellationToken cancellationToken = default) =>
        WorkingContextCoreAsync(null, query, budget, mode, 10, null, cancellationToken);

    /// <summary>Reads only the named task's L2 while canonical search and warm residency retain the configured authority.</summary>
    public Task<AgentResponse<KnowledgeContextView>> TaskContextAsync(string taskKey, string query = "", int budget = 2048,
        string mode = "working", CancellationToken cancellationToken = default) =>
        WorkingContextCoreAsync(taskKey ?? string.Empty, query, budget, mode, 10, null, cancellationToken);

    /// <summary>Reads a bounded task context and prioritizes distinct evidence from client-supplied facets.</summary>
    public Task<AgentResponse<KnowledgeContextView>> TaskContextCompactAsync(string taskKey, string query = "",
        int budget = 2048, string mode = "working", int maxCards = 3, string[]? queryFacets = null,
        CancellationToken cancellationToken = default) =>
        WorkingContextCoreAsync(taskKey ?? string.Empty, query, budget, mode, maxCards, queryFacets, cancellationToken,
            _configuration.UseProjectCompactRanking);

    /// <summary>Read the exact task's continuation hint without resolving canonical sources or exposing expired content.</summary>
    public Task<AgentResponse<KnowledgeTaskResumeView>> TaskResumeAsync(string taskKey,
        CancellationToken cancellationToken = default) => SafeKnowledgeAsync(async () =>
    {
        KnowledgeProfileIdentity.ValidateTaskKey(taskKey);
        var state = await TaskKnowledge(taskKey).GetAsync(cancellationToken).ConfigureAwait(false);
        var working = state.WorkingSet;
        if (working is null)
            return new KnowledgeTaskResumeView(taskKey, "missing", 0, null, null, null);
        if (working.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            return new KnowledgeTaskResumeView(taskKey, "expired", working.Revision, null, null, working.ExpiresAtUtc);
        return new KnowledgeTaskResumeView(taskKey, "active", working.Revision, working.Goal, working.NextAction,
            working.ExpiresAtUtc);
    });

    /// <summary>Shares source validation and packing; explicit task requests never fall back to unrelated legacy L2.</summary>
    private Task<AgentResponse<KnowledgeContextView>> WorkingContextCoreAsync(string? taskKey, string query, int budget,
        string mode, int maxCards, string[]? queryFacets, CancellationToken cancellationToken, bool projectRanking = false) => SafeKnowledgeAsync(async () =>
    {
        if (query is null || query.Length > 1000 || budget is < 256 or > MaximumWorkingContextBudget || mode is not ("working" or "search"))
            throw new ArgumentException("Invalid working context request.");
        if (mode == "search" && string.IsNullOrWhiteSpace(query)) throw new ArgumentException("Search requires a query.");
        if (!string.IsNullOrWhiteSpace(query)) ValidateAgentText(query, 1000);
        if (maxCards is < 1 or > 10) throw new ArgumentException("Invalid context card limit.");
        var facets = ValidateTaskQueryFacets(query, queryFacets);
        if (taskKey is not null) KnowledgeProfileIdentity.ValidateTaskKey(taskKey);
        _activity?.Query(query);
        var now = DateTimeOffset.UtcNow;
        KnowledgeState state;
        var residents = new List<MemoryRecord>();
        IReadOnlyList<MemoryLexicalRecallItem>? ranked = null;
        (int CandidateCount, IReadOnlyList<MemoryRecallSource> Sources)? indexed = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var eligibility = new MemorySearchEligibility(AgentScopes, null, now) { RequireStableRecallRevision = projectRanking };
        // An empty request resumes the bounded warm set without scanning the canonical corpus.
        // Query requests must search canonical data: a partial warm hit cannot prove that better answers are absent.
        if (mode == "working" && string.IsNullOrWhiteSpace(query))
        {
            state = await _knowledgeStore.ReadWarmProjectionAsync(KnowledgeProfileRef, now, cancellationToken).ConfigureAwait(false);
            residents = await ReadRankedWarmAsync(state, now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            if (facets.Count != 0 || projectRanking)
                ranked = await SearchTaskContextFacetsAsync(eligibility, query, facets, cancellationToken).ConfigureAwait(false);
            else if (_configuration.UseRecallIndex && (!_configuration.UseQueryAliases || RecallQueryAliases.Expand(query).Count == 0))
                indexed = await _store.SearchIndexedContextAsync(eligibility, query, WorkingContextCandidates,
                    _configuration.UseBm25Recall, cancellationToken).ConfigureAwait(false);
            else
                ranked = (await SearchAgentCandidatesAsync(eligibility, query, WorkingContextCandidates, cancellationToken).ConfigureAwait(false)).Items;
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (ranked is not null) foreach (var candidate in ranked) ids.Add(candidate.Id.Value);
            if (indexed is not null) foreach (var source in indexed.Value.Sources) ids.Add(source.Id.Value);
            state = await _knowledgeStore.ReadProjectionAsync(KnowledgeProfileRef, ids, cancellationToken).ConfigureAwait(false);
        }
        var workingState = taskKey is null ? state : await TaskKnowledge(taskKey).GetAsync(cancellationToken).ConfigureAwait(false);
        var working = mode == "working" && workingState.WorkingSet?.ExpiresAtUtc > DateTimeOffset.UtcNow ? workingState.WorkingSet : null;
        var selected = new List<KnowledgeContextItem>();
        var context = new KnowledgeContextView(selected, working, 0, indexed?.CandidateCount ?? ranked?.Count ?? residents.Count, mode, WorkingContextPolicy)
        {
            WorkingSetRevision = workingState.WorkingSet?.Revision ?? 0,
            TaskKey = taskKey
        };
        if (EstimateKnowledgeContext(context).EstimatedTokenCost > budget)
            throw new AgentRequestException("required_context_exceeds_budget");
        await foreach (var source in ReadContextSourcesAsync(eligibility, ranked, indexed?.Sources, residents, cancellationToken).ConfigureAwait(false))
        {
            if (!seen.Add(source.Id.Value) || source.ExpiresAt <= DateTimeOffset.UtcNow) continue;
            var level = mode == "working" && HasCurrentWarmResidency(state, source.Id.Value, source.Revision, now) ? "L3" : "L10";
            var item = ToKnowledgeContextItem(state, source, level);
            // Try each complete candidate; skipping a large hit leaves room for useful lower-ranked answers.
            selected.Add(item);
            var proposed = context with { OmittedCandidateCount = context.OmittedCandidateCount - 1 };
            if (EstimateKnowledgeContext(proposed).EstimatedTokenCost > budget)
                selected.RemoveAt(selected.Count - 1);
            else
                context = proposed;
            if (selected.Count == maxCards) break;
        }
        return EstimateKnowledgeContext(context);
    });

    /// <summary>Projects current canonical metadata only; stale classifications and feedback never transfer to a new source revision.</summary>
    private KnowledgeContextItem ToKnowledgeContextItem(KnowledgeState state, MemoryRecallSource source, string fallbackLevel)
    {
        var level = fallbackLevel;
        var review = false;
        if (state.Metadata.TryGetValue(source.Id.Value, out var metadata) && metadata.SourceRevision == source.Revision)
        {
            review = metadata.ReviewAtUtc <= DateTimeOffset.UtcNow;
            if (fallbackLevel != "L3") level = metadata.Class switch
            {
                KnowledgeClass.Knowledge => "L11",
                KnowledgeClass.Procedure => "L12",
                KnowledgeClass.Experience => "L13",
                _ => "L10"
            };
        }
        return new(ToAgentMemory(source), level, KnowledgeService.GetUtility(state, source.Id.Value, source.Revision), review);
    }

    /// <summary>Yields sources verified with ranking, hydrates multi-channel and scan candidates, or resumes validated warm residents.</summary>
    private async IAsyncEnumerable<MemoryRecallSource> ReadContextSourcesAsync(MemorySearchEligibility eligibility,
        IReadOnlyList<MemoryLexicalRecallItem>? ranked, IReadOnlyList<MemoryRecallSource>? indexed, IReadOnlyList<MemoryRecord> residents,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (indexed is not null)
        {
            foreach (var source in indexed)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return source;
            }
            yield break;
        }
        if (ranked is null)
        {
            foreach (var source in residents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new(source.Id, source.Type, source.CanonicalText, source.Version, source.UpdatedAt, source.ExpiresAt);
            }
            yield break;
        }
        var current = await _store.ReadCurrentRecallSourcesAsync(eligibility, ranked, cancellationToken).ConfigureAwait(false);
        foreach (var source in current) yield return source;
    }

    /// <summary>Warmth describes residency only; stale revisions and excluded metadata cannot label a canonical result as warm.</summary>
    private static bool HasCurrentWarmResidency(KnowledgeState state, MemoryRecord source, DateTimeOffset now) =>
        HasCurrentWarmResidency(state, source.Id.Value, source.Version, now);

    private static bool HasCurrentWarmResidency(KnowledgeState state, string sourceId, long revision, DateTimeOffset now)
    {
        if (!state.Warm.TryGetValue(sourceId, out var resident) || resident.ExpiresAtUtc <= now || resident.SourceRevision != revision) return false;
        return !state.Metadata.TryGetValue(sourceId, out var metadata) || metadata.SourceRevision == revision && !metadata.WarmExcluded;
    }

    /// <summary>Converges the same serialized-envelope character estimate used by versioned agent context.</summary>
    private static KnowledgeContextView EstimateKnowledgeContext(KnowledgeContextView context)
    {
        for (var iteration = 0; iteration < 8; iteration++)
        {
            var cost = (JsonSerializer.Serialize(AgentResponse<KnowledgeContextView>.Success(context)).Length + 3) / 4;
            if (cost == context.EstimatedTokenCost) return context;
            context = context with { EstimatedTokenCost = cost };
        }
        return context;
    }

    /// <summary>Checks the mandatory working envelope with worst-case omission digits for any supported query.</summary>
    private static void ValidateWorkingContextBudget(KnowledgeWorkingSet working, string? taskKey)
    {
        var mandatory = new KnowledgeContextView([], working, 0, WorkingContextCandidates, "working", WorkingContextPolicy)
        {
            WorkingSetRevision = working.Revision,
            TaskKey = taskKey
        };
        if (EstimateKnowledgeContext(mandatory).EstimatedTokenCost > MaximumWorkingContextBudget)
            throw new AgentRequestException("required_context_exceeds_budget");
    }
}
