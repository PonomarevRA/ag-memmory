namespace AgMemory.Contracts;

/// <summary>Identifies the resource that actually blocked an admission, independently of the calling tool.</summary>
public enum KnowledgeResource
{
    ProfileRequests, KnowledgeRequests, TaskRequests, KnowledgeProfiles, ActiveTasks, RetainedTasks,
    Metadata, Presentations, Feedback, Procedures, ProcedureHistory, Occurrences, Applications, Warm,
    AnnotationProfiles, Claims, ProcedureFacets, NoteProfiles, ActiveNotes, NoteHistory, NoteRecipients, NoteDeliveries
}

/// <summary>Captures usage under the rejecting operation's lease. This detail contains no profile identity or user data.</summary>
public sealed class KnowledgeQuotaException(KnowledgeResource resource, long used, long limit)
    : Exception("Knowledge resource limit reached.")
{
    public KnowledgeResource Resource { get; } = resource;
    public long Used { get; } = used;
    public long Limit { get; } = limit;

    /// <summary>Older callers rely on the original exception type, message and task admission labels.</summary>
    public static InvalidOperationException Rejected(KnowledgeResource resource, long used, long limit)
    {
        var error = new InvalidOperationException("knowledge_capacity_exceeded", new KnowledgeQuotaException(resource, used, limit));
        if (resource == KnowledgeResource.ActiveTasks) error.Data["capacity"] = "active";
        if (resource == KnowledgeResource.RetainedTasks) error.Data["capacity"] = "retained";
        return error;
    }
}
