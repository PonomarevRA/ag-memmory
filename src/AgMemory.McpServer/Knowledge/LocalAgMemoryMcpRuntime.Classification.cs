using AgMemory.Contracts;
using AgMemory.Storage.LanceDb;
using Microsoft.Data.Sqlite;

namespace AgMemory.McpServer;

public sealed partial class LocalAgMemoryMcpRuntime
{
    private string IntentIssuer => Hash(_agentReferences.Value.ProfileRef);

    /// <summary>Binds the retry locator to the issuing actor, including inside a shared knowledge profile.</summary>
    private string IntentDigest(string requestKey) => Hash(_agentReferences.Value.ProfileRef + ":" + requestKey);

    /// <summary>Rechecks scope, lifecycle and canonical revision from the internal locator after external tokens expire.</summary>
    public Task<AgentResponse<KnowledgeMutationResult>> KnowledgeMetadataRetryAsync(string requestKey,
        CancellationToken cancellationToken = default) =>
        SafeKnowledgeAsync(() => ResumeClassificationAsync(requestKey, cancellationToken));

    /// <summary>The same revision and authority checks guard manual and automatic recovery.</summary>
    private async Task<KnowledgeMutationResult> ResumeClassificationAsync(string requestKey, CancellationToken cancellationToken)
    {
        ValidateRequestKey(requestKey);
        var (intent, _) = await _knowledgeStore.ReadIntentAsync(KnowledgeProfileRef, IntentDigest(requestKey), cancellationToken).ConfigureAwait(false);
        if (intent is null) throw new AgentRequestException("reference_unavailable");
        var source = await _store.GetAsync(AgentScopes, new(intent.Metadata.SourceId), cancellationToken).ConfigureAwait(false);
        if (source is null || !IsActive(source) || source.Version != intent.Metadata.SourceRevision || source.Scope != _configuration.Scope)
            throw new AgentRequestException("reference_unavailable");
        if (intent.ResultRevision is { } revision) return new KnowledgeMutationResult("replayed", string.Empty, revision);
        return await ClassifyAsync(requestKey, intent, true, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>After a successful new classification retry at most one explicit intent. The foreground receipt is final.
    /// Failed retries remain pending and visible for review; validation never degrades into re-saving canonical content.</summary>
    private async Task ResumeOneDeferredAsync(CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        try
        {
            var key = await _knowledgeStore.ClaimDeferredAsync(KnowledgeProfileRef, IntentIssuer, token).ConfigureAwait(false);
            if (key is not null)
                await ExecuteSafeAgentAsync(() => ResumeClassificationAsync(key, token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException)
        {
            // No queue claim can change the already committed foreground response.
        }
    }

    /// <summary>Only a valid explicit request that reached the quota gate may be deferred. No path invokes remember.</summary>
    private async Task<KnowledgeMutationResult> ClassifyAsync(string requestKey, KnowledgeMetadataIntent intent,
        bool pending, CancellationToken token)
    {
        var digest = IntentDigest(requestKey);
        KnowledgeMutationResult result;
        try
        {
            result = await Knowledge.SetMetadataAsync(intent.Metadata, intent.ExpectedRevision, requestKey, token).ConfigureAwait(false);
        }
        catch (InvalidOperationException error) when (error.InnerException is KnowledgeQuotaException { Resource: KnowledgeResource.KnowledgeRequests } quota)
        {
            if (!pending && !await _knowledgeStore.DeferMetadataAsync(KnowledgeProfileRef, digest, IntentIssuer, requestKey, intent, token).ConfigureAwait(false))
                throw new CapacityException(new("pending_intents", "knowledge_namespace", KnowledgeJournalStore.MaximumPendingIntents,
                    KnowledgeJournalStore.MaximumPendingIntents), "restore_capacity_and_retry_metadata_only");
            throw new CapacityException(new("requests", "knowledge_namespace", quota.Used, quota.Limit, Deferred: true),
                "restore_capacity_then_memory_metadata_retry");
        }
        if (pending)
            await _knowledgeStore.ConfirmIntentAsync(KnowledgeProfileRef, digest, intent, result.Revision, token).ConfigureAwait(false);
        return result with { Key = string.Empty };
    }
}
