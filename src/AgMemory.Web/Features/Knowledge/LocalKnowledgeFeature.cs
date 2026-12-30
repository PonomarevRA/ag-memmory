using AgMemory.Contracts;
using AgMemory.Storage.LanceDb;
using AgMemory.Web.Features.MemoryGraph;

namespace AgMemory.Web.Features.Knowledge;

/// <summary>Reads a fixed server-authority knowledge profile only after endpoint access checks have succeeded.</summary>
public sealed class LocalKnowledgeFeature
{
    private readonly MemoryGraphHostConfiguration? _configuration;
    public bool IsConfigured => _configuration is not null;

    /// <summary>Validates fixed server options without opening a store or creating its signing key.</summary>
    public LocalKnowledgeFeature(MemoryGraphHostOptions options, string dataDirectory) => _configuration = options.TryCreate(dataDirectory);

    /// <summary>Read one exact offset. A slice beyond the end remains empty.</summary>
    public Task<KnowledgeApiResponse> ReadAsync(CancellationToken cancellationToken, int offset = 0, int limit = 50) =>
        ReadAsync(cancellationToken, offset, limit, false);

    /// <summary>
    /// Filter current versions before slicing. Use the same effective offset for both collections
    /// when a numbered page has disappeared, then recheck the selected source bodies.
    /// </summary>
    internal async Task<KnowledgeApiResponse> ReadAsync(CancellationToken cancellationToken, int offset, int limit, bool numberedPage)
    {
        var config = _configuration ?? throw new InvalidOperationException("Knowledge is unavailable.");
        if (offset < 0 || limit is < 1 or > 50) throw new ArgumentOutOfRangeException(nameof(limit));
        var profile = KnowledgeProfileIdentity.GetKnowledge(config.StoragePath, config.Actor, config.Scope, config.KnowledgeTeamId);
        var store = new KnowledgeJournalStore(config.StoragePath);
        await using var canonical = new LanceDbMemoryStore(new(config.StoragePath));
        var revisions = await canonical.ReadKnowledgeRevisionsAsync(config.Scope, cancellationToken).ConfigureAwait(false);
        var overview = await store.ReadOverviewAsync(profile, revisions, offset, limit, numberedPage, cancellationToken).ConfigureAwait(false);
        var records = await canonical.ReadKnowledgeSourcesAsync(config.Scope, overview.SourceIds, cancellationToken).ConfigureAwait(false);
        var sources = ReadSources(overview.State, config.Scope, records, DateTimeOffset.UtcNow);
        var slots = await new KnowledgeJournalStore(config.StoragePath, taskWorking: true)
            .ReadTaskWorkingCapacityAsync(cancellationToken).ConfigureAwait(false);
        return Project(overview.State, overview.Usage, overview.Offset, limit) with { Sources = sources, TaskWorkingCapacity = slots };
    }

    /// <summary>Hydrates at most 50 sources and rejects stale metadata, expired content and foreign scopes before exposing observations.</summary>
    internal static List<KnowledgeSourceView> ReadSources(KnowledgeState state, MemoryScope scope,
        IReadOnlyDictionary<string, MemoryRecord> records, DateTimeOffset now)
    {
        var sources = new List<KnowledgeSourceView>();
        foreach (var metadata in state.Metadata.Values.OrderBy(item => item.SourceId, StringComparer.Ordinal))
        {
            if (sources.Count == 50) break;
            var source = records.GetValueOrDefault(metadata.SourceId);
            if (source is null || source.Id.Value != metadata.SourceId || source.Scope != scope || source.Version != metadata.SourceRevision ||
                source.Status != MemoryLifecycleStatus.Active || source.ExpiresAt <= now) continue;
            var tier = metadata.Class switch { KnowledgeClass.Knowledge => "L11", KnowledgeClass.Procedure => "L12", KnowledgeClass.Experience => "L13", _ => "Unclassified" };
            var preview = source.CanonicalText.Length > 400 ? source.CanonicalText[..400] : source.CanonicalText;
            var windows = new List<KnowledgeUtilityWindow>();
            foreach (var days in new[] { 1, 7, 30, 0 }) windows.Add(Window(state, source.Id.Value, source.Version, now, days));
            sources.Add(new(tier, preview, source.Version, metadata.WarmExcluded, windows));
        }
        return sources;
    }

    /// <summary>Counts recent presentations separately from timestamped self-reported feedback; unknown utility remains null.</summary>
    private static KnowledgeUtilityWindow Window(KnowledgeState state, string sourceId, long revision, DateTimeOffset now, int days)
    {
        var cutoff = days == 0 ? DateTimeOffset.MinValue : now.AddDays(-days);
        var presented = 0; var helpful = 0; var harmful = 0; var applied = 0;
        var tasks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in state.Presentations.Values)
            if (item.SourceId == sourceId && item.SourceRevision == revision && item.PresentedAtUtc >= cutoff && item.PresentedAtUtc <= now) presented++;
        foreach (var item in state.Feedback.Values)
        {
            if (item.UpdatedAtUtc < cutoff || item.UpdatedAtUtc > now || !state.Presentations.TryGetValue(item.Receipt, out var exposure) ||
                exposure.SourceId != sourceId || exposure.SourceRevision != revision) continue;
            tasks.Add(item.TaskKey);
            if (item.Kind == KnowledgeFeedbackKind.Helpful) helpful++;
            if (item.Kind == KnowledgeFeedbackKind.Harmful) harmful++;
            if (item.Kind == KnowledgeFeedbackKind.Applied) applied++;
        }
        double? utility = helpful + harmful == 0 ? null : (helpful + 1d) / (helpful + harmful + 2d);
        return new(days, presented, applied, helpful + harmful, tasks.Count, utility);
    }

    /// <summary>Produces a bounded read-only browser projection without source identifiers or runbook URLs.</summary>
    private static KnowledgeApiResponse Project(KnowledgeState state, KnowledgeJournalUsage usage, int offset, int limit)
    {
        var procedures = new List<KnowledgeProcedureView>();
        var ordered = state.Procedures.Values.OrderByDescending(item => item.UpdatedAtUtc).ThenBy(item => item.Key, StringComparer.Ordinal);
        foreach (var procedure in ordered.Skip(offset).Take(limit))
            procedures.Add(new(procedure.Goal, procedure.Revision, procedure.Applicability, procedure.Preconditions, procedure.Steps, procedure.Verification));
        var applications = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in state.Applications.Values)
        {
            var name = item.Outcome.ToString();
            applications[name] = applications.GetValueOrDefault(name) + 1;
        }
        return new("available", usage.CurrentClassified, state.Procedures.Count, state.Occurrences.Count,
            usage.Presentations, usage.CurrentWarm, state.WorkingSet?.ExpiresAtUtc > DateTimeOffset.UtcNow,
            procedures, usage.Feedback, applications, usage.ReviewReasons)
        {
            Offset = offset, Limit = limit, Usage = usage, SnapshotVersion = state.Version,
            HasMore = (long)offset + limit < Math.Max(usage.CurrentMetadata, state.Procedures.Count)
        };
    }
}

/// <summary>Public content allowlist: no permanent IDs, profile keys, authority or raw configuration.</summary>
public sealed record KnowledgeProcedureView(string Goal, long Revision, string Applicability, string Preconditions, string Steps, string Verification);
public sealed record KnowledgeUtilityWindow(int Days, int Presented, int Applied, int RatingSampleSize, int SelfReportedTasks, double? Utility);
public sealed record KnowledgeSourceView(string Class, string Preview, long SourceRevision, bool WarmExcluded, IReadOnlyList<KnowledgeUtilityWindow> Windows);
public sealed record KnowledgeApiResponse(string Status, int ClassifiedCount, int ProcedureCount, int OccurrenceCount,
    int PresentationCount, int ActiveWarmCount, bool WorkingSetActive, IReadOnlyList<KnowledgeProcedureView> Procedures,
    IReadOnlyDictionary<string, int> Feedback, IReadOnlyDictionary<string, int> Applications, IReadOnlyDictionary<string, int> ReviewReasons)
{
    public int Offset { get; init; }
    public int Limit { get; init; }
    public bool HasMore { get; init; }
    public long SnapshotVersion { get; init; }
    public KnowledgeJournalUsage? Usage { get; init; }
    public TaskWorkingCapacity? TaskWorkingCapacity { get; init; }
    public IReadOnlyList<KnowledgeSourceView> Sources { get; init; } = [];
    public static KnowledgeApiResponse Unavailable { get; } = new("unavailable", 0, 0, 0, 0, 0, false, [],
        new Dictionary<string, int>(), new Dictionary<string, int>(), new Dictionary<string, int>());
}
