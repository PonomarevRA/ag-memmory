using System.Globalization;
using AgMemory.Contracts;
using Microsoft.Data.Sqlite;

namespace AgMemory.Storage.LanceDb;

/// <summary>Safe totals for one profile. Only database bytes, receipts and their growth span the shared namespace.</summary>
public sealed record KnowledgeJournalUsage(int StoredMetadata, int CurrentMetadata, int CurrentClassified, int CurrentWarm,
    int StoredWarm, int ColdMetadata, int Presentations, IReadOnlyDictionary<string, int> Feedback,
    IReadOnlyDictionary<string, int> ReviewReasons, int PendingClassifications, int AwaitingReview,
    DateTimeOffset? LastDeferredUtc, DateTimeOffset? LastClassificationUtc,
    int DatabaseBytes, int MaximumDatabaseBytes, int NamespaceRequests, int MaximumRequests, int ProfileRequests,
    int RequestsLast7Days, int? EstimatedDaysToRequestLimit)
{
    /// <summary>Most recent committed operation in this profile, including shows and votes.</summary>
    public DateTimeOffset? LastMutationUtc { get; init; }
}

/// <summary>Internal identifiers never enter either response. Hosts project the safe usage and recheck every hydrated source.</summary>
public sealed record KnowledgeOverview(KnowledgeJournalUsage Usage, KnowledgeState State,
    IReadOnlyList<string> SourceIds, IReadOnlyList<KnowledgeReviewItem> Reviews)
{
    /// <summary>Effective start shared by the source and procedure slices.</summary>
    public int Offset { get; init; }
}

public sealed partial class KnowledgeJournalStore
{
    /// <summary>Reports the size of the configured namespace when SQLite has rejected a write.</summary>
    internal long AllocatedBytes => DatabaseExists() ? new FileInfo(_database).Length : 0;

    /// <summary>Reads only live warm dependencies under one lease and ignores old classification history.</summary>
    public async Task<KnowledgeState> ReadWarmProjectionAsync(string profile, DateTimeOffset now, CancellationToken token)
    {
        if (_taskWorking) throw new InvalidOperationException("Requires a knowledge namespace.");
        var path = _legacy.PrepareMigrationLease(profile);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var db = await OpenProfileAsync(profile, path, false, token).ConfigureAwait(false);
            if (db is null) return new();
            var state = ReadState(db, profile);
            var ids = new List<string>();
            foreach (var item in state.Warm.Values)
                if (item.ExpiresAtUtc > now) ids.Add(item.SourceId);
            LoadCollections(db, profile, state, ids, token);
            return state;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Preserve explicit offsets, including empty slices and MCP's count-only request.</summary>
    public Task<KnowledgeOverview> ReadOverviewAsync(string profile, IReadOnlyDictionary<string, long> revisions,
        int offset, int limit, CancellationToken token) =>
        ReadOverviewAsync(profile, revisions, offset, limit, false, token);

    /// <summary>
    /// Count all current classifications in one scan. Numbered pages can recover the last
    /// available page when records have disappeared since the previous request.
    /// </summary>
    public async Task<KnowledgeOverview> ReadOverviewAsync(string profile, IReadOnlyDictionary<string, long> revisions,
        int offset, int limit, bool recoverLastPage, CancellationToken token)
    {
        if (offset < 0 || limit is < 0 or > 50 || _taskWorking) throw new ArgumentOutOfRangeException(nameof(limit));
        if (recoverLastPage && (limit == 0 || offset % limit != 0)) throw new ArgumentOutOfRangeException(nameof(offset));
        var path = _legacy.PrepareMigrationLease(profile);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var selected = await OpenProfileAsync(profile, path, create: false, token).ConfigureAwait(false);
            using var other = selected is null && DatabaseExists() ? Open() : null;
            var db = selected ?? other;
            var state = selected is null ? new() : ReadState(selected, profile);
            var summary = new OverviewBuilder(offset, limit, recoverLastPage);
            if (db is not null)
            {
                summary.ReadReceipts(db, profile);
                if (selected is not null)
                {
                    summary.ReadMetadata(db, profile, revisions, state, token);
                    summary.ReadEvents(db, profile);
                    if (summary.Page.Count != 0) LoadCollections(db, profile, state, summary.Page, token);
                }
            }
            var usage = summary.Build(db is null ? 0 : checked((int)new FileInfo(_database).Length), MaximumRequests, state, revisions);
            return new(usage, state, summary.Page, summary.Reviews) { Offset = summary.Offset };
        }
        finally { _gate.Release(); }
    }

    /// <summary>Collects bounded page and review identifiers while counting the full profile with no source bodies.</summary>
    private sealed class OverviewBuilder(int offset, int limit, bool recoverLastPage)
    {
        public int Offset { get; private set; } = recoverLastPage ? 0 : offset;
        public List<string> Page { get; } = [];
        public List<KnowledgeReviewItem> Reviews { get; } = [];
        private readonly Dictionary<string, int> _reasons = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _feedback = new(StringComparer.Ordinal);
        private readonly HashSet<string> _blockedWarm = new(StringComparer.Ordinal);
        private int _stored, _current, _classified, _cold, _presentations, _pending, _requests, _profileRequests, _recent;
        private DateTimeOffset? _lastClassification, _lastDeferred, _lastMutation;
        private int _awaitingReview;

        /// <summary>Use only eligible revisions for pagination and apply review rules across the full catalogue.</summary>
        public void ReadMetadata(SqliteConnection db, string profile, IReadOnlyDictionary<string, long> revisions,
            KnowledgeState state, CancellationToken token)
        {
            // A procedure alone can keep a page reachable even when there are fewer source cards.
            if (recoverLastPage)
            {
                var lastProcedureOffset = Math.Max(0, state.Procedures.Count - 1) / limit * limit;
                Offset = Math.Min(offset, lastProcedureOffset);
            }
            using var command = Command(db, """
                WITH votes AS (
                    SELECT source, revision, count(DISTINCT json_extract(json, '$.TaskKey')) AS tasks,
                        sum(json_extract(json, '$.Kind') IN ($incorrect, $outdated)) AS issues,
                        sum(json_extract(json, '$.Kind') = $harmful) - sum(json_extract(json, '$.Kind') = $helpful) AS negative
                    FROM feedback WHERE profile=$p GROUP BY source,revision)
                SELECT m.source,m.revision,json_extract(m.json,'$.Class'),json_extract(m.json,'$.WarmExcluded'),
                       m.generation,coalesce(v.issues,0),coalesce(v.tasks,0),coalesce(v.negative,0)
                FROM metadata m LEFT JOIN votes v ON m.source=v.source AND m.revision=v.revision
                WHERE m.profile=$p ORDER BY m.source
                """, profile);
            command.Parameters.AddWithValue("$incorrect", (int)KnowledgeFeedbackKind.Incorrect);
            command.Parameters.AddWithValue("$outdated", (int)KnowledgeFeedbackKind.Outdated);
            command.Parameters.AddWithValue("$helpful", (int)KnowledgeFeedbackKind.Helpful);
            command.Parameters.AddWithValue("$harmful", (int)KnowledgeFeedbackKind.Harmful);
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                _stored++;
                if (rows.GetInt32(4) == 2) _cold++;
                var source = rows.GetString(0);
                var revision = rows.GetInt64(1);
                var excluded = rows.GetBoolean(3);
                if (state.Warm.TryGetValue(source, out var warm) && (excluded || warm.SourceRevision != revision))
                    _blockedWarm.Add(source);
                if (!revisions.TryGetValue(source, out var current) || current != revision) continue;
                IncludeSource(source);
                if (rows.GetInt32(2) != (int)KnowledgeClass.Unclassified) _classified++;
                if (rows.GetInt32(5) > 0) AddReview(source, revision, "reported_content_issue", excluded);
                else if (rows.GetInt32(6) >= 5 && rows.GetInt32(7) > 0)
                    AddReview(source, revision, "negative_agent_feedback_review_only", excluded);
            }
        }

        /// <summary>
        /// Hold at most one page of keys. Only advance a numbered page when the next eligible
        /// source exists. The last full page therefore survives withdrawal of the following one.
        /// </summary>
        private void IncludeSource(string source)
        {
            var index = _current++;
            if (index < Offset || limit == 0) return;
            if (Page.Count == limit)
            {
                if (Offset == offset) return;
                Page.Clear();
                Offset += limit;
            }
            Page.Add(source);
        }

        /// <summary>Bounds the MCP sample separately from the all-page Web counters.</summary>
        private void AddReview(string source, long revision, string reason, bool excluded)
        {
            _reasons[reason] = _reasons.GetValueOrDefault(reason) + 1;
            if (Reviews.Count < 32) Reviews.Add(new(source, revision, reason, excluded));
        }

        /// <summary>
        /// Count recent namespace traffic and retain only the selected profile's last successful dates.
        /// Compare instants because imported receipts may carry different UTC offsets.
        /// </summary>
        public void ReadReceipts(SqliteConnection db, string profile)
        {
            // Sort the usual +00:00 JSON timestamps directly. Convert offset dates without
            // rounding to SQLite's millisecond resolution or reading every receipt into .NET.
            db.CreateFunction("receipt_utc", static (string value) =>
                DateTimeOffset.Parse(value, CultureInfo.InvariantCulture).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                isDeterministic: true);
            using var command = Command(db, """
                WITH events AS (
                    SELECT profile, json_extract(json,'$.CreatedAtUtc') AS created,
                           json_extract(json,'$.Operation') AS operation FROM receipts
                ), times AS (
                    SELECT profile, operation, created,
                           CASE WHEN substr(created,-6)='+00:00' THEN created ELSE receipt_utc(created) END AS utc
                    FROM events
                )
                SELECT count(*), count(*) FILTER (WHERE profile=$p),
                       max(utc) FILTER (WHERE profile=$p AND operation='metadata'),
                       max(utc) FILTER (WHERE profile=$p),
                       count(*) FILTER (WHERE julianday(created) BETWEEN julianday('now','-7 days') AND julianday('now'))
                FROM times
                """, profile);
            using var row = command.ExecuteReader();
            if (!row.Read()) return;
            _requests = row.GetInt32(0);
            _profileRequests = row.GetInt32(1);
            if (!row.IsDBNull(2)) _lastClassification = row.GetDateTimeOffset(2);
            if (!row.IsDBNull(3)) _lastMutation = row.GetDateTimeOffset(3);
            _recent = row.GetInt32(4);
        }

        /// <summary>Returns historical totals separately from current-revision review proposals.</summary>
        public void ReadEvents(SqliteConnection db, string profile)
        {
            using var presentations = Command(db, "SELECT count(*) FROM presentations WHERE profile=$p", profile);
            _presentations = Convert.ToInt32(presentations.ExecuteScalar());
            if (HasIntents(db))
            {
                using var intents = Command(db, """
                    SELECT count(*) FILTER (WHERE result IS NULL),
                           count(*) FILTER (WHERE result IS NULL AND attempted=1),max(created)
                    FROM pending_intents WHERE profile=$p
                    """, profile);
                using var row = intents.ExecuteReader();
                if (row.Read())
                {
                    _pending = row.GetInt32(0);
                    _awaitingReview = row.GetInt32(1);
                    if (!row.IsDBNull(2)) _lastDeferred = DateTimeOffset.FromUnixTimeSeconds(row.GetInt64(2));
                }
            }
            using var feedback = Command(db, "SELECT json_extract(json,'$.Kind'),count(*) FROM feedback WHERE profile=$p GROUP BY 1", profile);
            using var rows = feedback.ExecuteReader();
            while (rows.Read())
            {
                var kind = (KnowledgeFeedbackKind)rows.GetInt32(0);
                if (!Enum.IsDefined(kind)) throw new InvalidDataException("Unknown feedback kind.");
                _feedback.Add(kind.ToString(), rows.GetInt32(1));
            }
        }

        /// <summary>Report an exhausted quota immediately. Otherwise estimate whole days from recent namespace traffic.</summary>
        public KnowledgeJournalUsage Build(int bytes, int maximum, KnowledgeState state, IReadOnlyDictionary<string, long> revisions)
        {
            var currentWarm = 0;
            var now = DateTimeOffset.UtcNow;
            foreach (var item in state.Warm.Values)
                if (item.ExpiresAtUtc > now && !_blockedWarm.Contains(item.SourceId) &&
                    revisions.TryGetValue(item.SourceId, out var revision) && item.SourceRevision == revision) currentWarm++;
            int? days = null;
            if (_requests >= maximum) days = 0;
            else if (_recent != 0) days = (int)Math.Ceiling((maximum - _requests) * 7d / _recent);
            return new(_stored, _current, _classified, currentWarm, state.Warm.Count, _cold, _presentations, _feedback,
                _reasons, _pending, _awaitingReview, _lastDeferred, _lastClassification, bytes, MaximumDatabaseBytes, _requests, maximum, _profileRequests, _recent, days)
                { LastMutationUtc = _lastMutation };
        }
    }
}
