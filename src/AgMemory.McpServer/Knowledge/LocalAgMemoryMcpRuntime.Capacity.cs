using AgMemory.Contracts;
using AgMemory.Core;
using AgMemory.Storage.LanceDb;

namespace AgMemory.McpServer;

public sealed partial class LocalAgMemoryMcpRuntime
{
    /// <summary>Read the bounded working/procedure state without materializing unrelated source history.</summary>
    private Task<KnowledgeState> KnowledgeBaseAsync(CancellationToken token) =>
        _knowledgeStore.ReadProjectionAsync(KnowledgeProfileRef, [], token);

    /// <summary>Compare global usage with the same exact canonical eligibility used by the Web catalogue.</summary>
    private async Task<KnowledgeOverview> KnowledgeOverviewAsync(CancellationToken token)
    {
        var revisions = await _store.ReadKnowledgeRevisionsAsync(_configuration.Scope, token).ConfigureAwait(false);
        return await _knowledgeStore.ReadOverviewAsync(KnowledgeProfileRef, revisions, 0, 0, token).ConfigureAwait(false);
    }

    /// <summary>Indexed rows consume database bytes and receipts. Legacy document counts no longer constrain them.</summary>
    private static KnowledgeCapacity JournalCapacity(KnowledgeOverview overview)
    {
        var usage = overview.Usage;
        var collections = new List<KnowledgeCollectionCapacity>();
        foreach (var entry in KnowledgeService.GetCapacity(overview.State).Collections)
            if (entry.Collection is not ("requests" or "metadata" or "presentations" or "feedback")) collections.Add(entry);
        collections.Add(new("requests", usage.NamespaceRequests, usage.MaximumRequests,
            Math.Max(0, usage.MaximumRequests - usage.NamespaceRequests), usage.NamespaceRequests >= usage.MaximumRequests * .8));
        collections.Add(new("databaseBytes", usage.DatabaseBytes, usage.MaximumDatabaseBytes,
            Math.Max(0, usage.MaximumDatabaseBytes - usage.DatabaseBytes), usage.DatabaseBytes >= usage.MaximumDatabaseBytes * .8));
        return new(collections, "durable_journal_no_eviction_namespace_limits_apply", false)
            { RequestCountScope = "namespace", ProfileRequestCount = usage.ProfileRequests };
    }

    /// <summary>Project the exact rejecting resource. Re-reading another profile after releasing the lease can misreport it.</summary>
    private static CapacityException QuotaCapacity(KnowledgeQuotaException error, bool shared)
    {
        var profile = shared ? "shared_procedure_profile" : "profile";
        var (reason, scope, action) = error.Resource switch
        {
            KnowledgeResource.KnowledgeRequests => ("requests", "knowledge_namespace", "expand_receipt_storage"),
            KnowledgeResource.TaskRequests => ("requests", "task_namespace", "expand_receipt_storage"),
            KnowledgeResource.ProfileRequests => ("requests", profile, "review_collection_capacity"),
            KnowledgeResource.KnowledgeProfiles => ("knowledge_profiles", "knowledge_namespace", "review_profile_capacity"),
            KnowledgeResource.ActiveTasks => ("active_tasks", "task_namespace", "wait_for_task_expiry"),
            KnowledgeResource.RetainedTasks => ("retained_tasks", "task_namespace", "expand_task_registry"),
            KnowledgeResource.AnnotationProfiles => ("annotation_profiles", "annotation_namespace", "review_annotation_capacity"),
            KnowledgeResource.Claims => ("claims", profile, "review_annotation_capacity"),
            KnowledgeResource.ProcedureFacets => ("procedure_facets", profile, "review_annotation_capacity"),
            KnowledgeResource.NoteProfiles => ("note_profiles", "temporary_notes", "wait_for_note_expiry"),
            KnowledgeResource.ActiveNotes => ("active_notes", "temporary_notes", "wait_for_note_expiry"),
            KnowledgeResource.NoteHistory => ("note_history", "temporary_notes", "wait_for_note_expiry"),
            KnowledgeResource.NoteRecipients => ("note_recipients", "temporary_notes", "wait_for_note_expiry"),
            KnowledgeResource.NoteDeliveries => ("note_deliveries", "temporary_notes", "wait_for_note_expiry"),
            _ => (CollectionName(error.Resource), profile, "review_collection_capacity")
        };
        return new(new(reason, scope, error.Used, error.Limit) { Library = shared ? "shared" : null }, action);
    }

    /// <summary>Use the same stable labels as the capacity table without loading a second copy of the profile.</summary>
    private static string CollectionName(KnowledgeResource resource) => resource switch
    {
        KnowledgeResource.Procedures => "procedures",
        KnowledgeResource.ProcedureHistory => "procedureHistory",
        KnowledgeResource.Occurrences => "occurrences",
        KnowledgeResource.Applications => "applications",
        KnowledgeResource.Metadata => "metadata",
        KnowledgeResource.Presentations => "presentations",
        KnowledgeResource.Feedback => "feedback",
        KnowledgeResource.Warm => "warm",
        _ => throw new InvalidDataException("Unknown knowledge quota.")
    };

    /// <summary>Distinguish bounded serialized documents from a full database or a dependency outage.</summary>
    private static CapacityException DocumentCapacity(KnowledgeDocumentCapacityException error, bool shared)
    {
        var (reason, scope, action) = error.Kind switch
        {
            KnowledgeDocumentKind.Profile => ("journal_state_bytes", shared ? "shared_procedure_profile" : "knowledge_profile", "reduce_payload_or_expand_profile_capacity"),
            KnowledgeDocumentKind.Task => ("journal_state_bytes", "task_profile", "reduce_working_context"),
            KnowledgeDocumentKind.Annotations => ("annotation_bytes", "annotation_profile", "reduce_payload_or_expand_annotation_capacity"),
            KnowledgeDocumentKind.TemporaryNotes => ("annotation_bytes", "temporary_notes", "reduce_payload_or_wait_for_note_expiry"),
            _ => throw new InvalidDataException("Unknown knowledge document.")
        };
        return new(new(reason, scope, error.UsedBytes, error.LimitBytes) { Library = shared ? "shared" : null }, action);
    }

    /// <summary>SQLITE_FULL may also reflect a full device below the configured database ceiling.</summary>
    private CapacityException DatabaseCapacity(string operation, bool shared)
    {
        var task = operation == nameof(TaskWorkingAsync);
        var store = task ? _taskKnowledgeStore : _knowledgeStore;
        var action = operation is nameof(KnowledgeMetadataAsync) or nameof(KnowledgeMetadataRetryAsync)
            ? "check_disk_then_retry_metadata_only" : "check_disk_and_database_quota";
        return new(new("database_or_device_full", task ? "task_namespace" : "knowledge_namespace",
            store.AllocatedBytes, KnowledgeJournalStore.MaximumDatabaseBytes) { Library = shared ? "shared" : null }, action);
    }
}
