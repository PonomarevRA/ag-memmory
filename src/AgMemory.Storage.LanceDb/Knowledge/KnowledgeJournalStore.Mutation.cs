using System.Text.Json;
using AgMemory.Contracts;
using Microsoft.Data.Sqlite;

namespace AgMemory.Storage.LanceDb;

public sealed partial class KnowledgeJournalStore
{
    /// <summary>Run a domain mutation once under the cross-process lease. A replay bypasses the callback,
    /// so a late retry cannot renew a presentation or transfer an old vote to another revision.</summary>
    public async Task<KnowledgeMutationResult> ApplyIndexedAsync(string profile, string operation, string requestKey,
        string fingerprint, string? sourceId, string? receipt, Func<DateTimeOffset> utcNow,
        Func<KnowledgeState, DateTimeOffset, KnowledgeMutationResult> change, CancellationToken token)
    {
        if (_taskWorking) throw new InvalidOperationException("Requires a knowledge namespace.");
        var path = _legacy.PrepareMigrationLease(profile);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var existing = await OpenProfileAsync(profile, path, false, token).ConfigureAwait(false);
            if (existing is not null && LookupReplay(existing, profile, requestKey, fingerprint) is { } replay)
                return replay;
            long committedBytes = 0;
            var state = existing is null ? new KnowledgeState() : ReadState(existing, profile, out committedBytes);
            if (existing is not null) LoadMutationInputs(existing, profile, state, sourceId, receipt);
            // A request may have waited for a different process past the end of its voting window.
            var now = utcNow();
            var result = change(state, now);
            var next = state with { Version = checked(state.Version + 1) };
            var request = new KnowledgeRequestReceipt(requestKey, fingerprint, operation, result.Key, result.Revision, now);
            var json = SerializeState(BaseState(next), committedBytes);
            if (existing is null)
                await CommitFirstMutationAsync(profile, path, next, json, request, token, indexed: true).ConfigureAwait(false);
            else
                CommitIndexed(existing, profile, next, request, json, token);
            return result;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Guard request identity before evaluating any potentially stale domain revision.</summary>
    private static KnowledgeMutationResult? LookupReplay(SqliteConnection db, string profile, string key, string fingerprint)
    {
        using var cmd = Command(db, "SELECT json FROM receipts WHERE profile=$p AND key=$k", profile, key:key);
        if (cmd.ExecuteScalar() is not string json) return null;
        var prior = Decode<KnowledgeRequestReceipt>(json);
        if (prior.Fingerprint != fingerprint) throw new InvalidOperationException("request_conflict");
        return new("replayed", prior.ResultKey, prior.ResultRevision);
    }

    /// <summary>Metadata mutations only need the current row. A vote additionally needs the task's previous dimensions.</summary>
    private static void LoadMutationInputs(SqliteConnection db, string profile, KnowledgeState state,
        string? sourceId, string? receipt)
    {
        if (sourceId is not null)
        {
            using var cmd = Command(db, "SELECT json FROM metadata WHERE profile=$p AND source=$k", profile, key:sourceId);
            if (cmd.ExecuteScalar() is string json) state.Metadata.Add(sourceId, Decode<KnowledgeMetadata>(json));
        }
        if (receipt is null || Presentation(db, profile, receipt) is not { } item) return;
        state.Presentations.Add(receipt, item);
        using var votes = Command(db, """
            SELECT key,json FROM feedback INDEXED BY feedback_source WHERE profile=$p AND source=$k AND revision=$r
                AND json_extract(json,'$.TaskKey')=$task
            """, profile, key:item.SourceId);
        votes.Parameters.AddWithValue("$r", item.SourceRevision);
        votes.Parameters.AddWithValue("$task", item.TaskKey);
        using var reader = votes.ExecuteReader();
        while (reader.Read()) state.Feedback.Add(reader.GetString(0), Decode<KnowledgeFeedback>(reader.GetString(1)));
    }

    /// <summary>Publish the bounded state, dependent rows and one replay receipt in one transaction.</summary>
    private void CommitIndexed(SqliteConnection db, string profile, KnowledgeState state,
        KnowledgeRequestReceipt request, string json, CancellationToken token)
    {
        using var tx = db.BeginTransaction();
        EnsureReceiptCapacity(db, tx, 1);
        using var update = Command(db, "UPDATE states SET version=$v,json=$j WHERE profile=$p AND version=$v-1",
            profile, state.Version, json, transaction:tx);
        if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("knowledge_conflict");
        WriteDelta(db, tx, profile, state, request);
        InsertReceipt(db, profile, request, tx);
        CommitMutation(tx, token);
    }

    /// <summary>Only the operation's result key may change. Retain superseded metadata with its own revision.</summary>
    private void WriteDelta(SqliteConnection db, SqliteTransaction tx, string profile,
        KnowledgeState state, KnowledgeRequestReceipt request)
    {
        var key = request.ResultKey;
        switch (request.Operation)
        {
            case "metadata":
            case "warm_visibility":
                Execute(db, """
                    INSERT INTO metadata_history(profile,source,version,json)
                    SELECT profile,source,json_extract(json,'$.MetadataRevision'),json FROM metadata
                    WHERE profile=$p AND source=$k
                    """, profile, key:key, transaction:tx);
                using (var writer = MetadataWriter(db, tx, profile))
                    SaveMetadata(writer, state.Metadata[key], request.CreatedAtUtc.ToUnixTimeSeconds());
                break;
            case "presentation":
                var item = state.Presentations[key];
                using (var writer = EventWriter(db, tx, profile, false))
                    SaveEvent(writer, key, item.SourceId, item.SourceRevision, item);
                Touch(db, tx, profile, item, request.CreatedAtUtc, false);
                break;
            case "feedback":
                var vote = state.Feedback[key];
                var shown = state.Presentations[vote.Receipt];
                using (var writer = EventWriter(db, tx, profile, true))
                    SaveEvent(writer, key, shown.SourceId, shown.SourceRevision, vote);
                if (vote.Kind == KnowledgeFeedbackKind.Applied)
                    Touch(db, tx, profile, shown, request.CreatedAtUtc, true);
                break;
        }
    }

    /// <summary>Return a matching cold revision to the working index. Never grant a new class or trust.</summary>
    private void Touch(SqliteConnection db, SqliteTransaction tx, string profile, KnowledgePresentation item,
        DateTimeOffset now, bool applied)
    {
        if (!AutomaticRehydration) return;
        using var cmd = Command(db, """
            UPDATE metadata SET touched=max(touched,$t),last_task=$task,
                uses=CASE WHEN $applied OR uses>=2 OR last_task<>$task THEN 2 ELSE 1 END,
                generation=CASE WHEN $applied OR uses>=2 OR last_task<>$task THEN 1 ELSE 0 END,
                next_check=max(touched,$t)+604800
            WHERE profile=$p AND source=$k AND revision=$r
            """, profile, key:item.SourceId, transaction:tx);
        cmd.Parameters.AddWithValue("$r", item.SourceRevision);
        cmd.Parameters.AddWithValue("$t", now.ToUnixTimeSeconds());
        cmd.Parameters.AddWithValue("$applied", applied);
        cmd.Parameters.AddWithValue("$task", item.TaskKey);
        cmd.ExecuteNonQuery();
    }
}
