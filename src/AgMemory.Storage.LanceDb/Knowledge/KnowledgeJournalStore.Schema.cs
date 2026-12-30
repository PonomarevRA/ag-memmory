using System.Text.Json;
using AgMemory.Contracts;
using Microsoft.Data.Sqlite;

namespace AgMemory.Storage.LanceDb;

public sealed partial class KnowledgeJournalStore
{
    /// <summary>Moves large collections out of the aggregate. Older writers reject user_version 3.
    /// Schema, row copies, receipt counts and version change share one rollback journal.</summary>
    private void UpgradeJournal(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        Execute(db, """
            CREATE TABLE receipt_total(n INTEGER NOT NULL CHECK(n>=0));
            INSERT INTO receipt_total SELECT COUNT(*) FROM receipts;
            CREATE TRIGGER count_insert AFTER INSERT ON receipts BEGIN UPDATE receipt_total SET n=n+1; END;
            CREATE TRIGGER count_delete AFTER DELETE ON receipts BEGIN UPDATE receipt_total SET n=n-1; END;
            """, transaction:tx);
        if (_taskWorking) InitializeTaskRegistry(db, tx);
        else
        {
            InitializeCollections(db, tx);
            var profiles = new List<string>();
            using (var command = Command(db, "SELECT profile FROM states", transaction:tx))
            using (var reader = command.ExecuteReader())
                while (reader.Read()) profiles.Add(reader.GetString(0));

            foreach (var profile in profiles)
            {
                var state = ReadState(db, profile, tx);
                ReplaceCollections(db, tx, profile, state, CancellationToken.None);
                var json = SerializeState(BaseState(state));
                Execute(db, "UPDATE states SET json=$j WHERE profile=$p", profile, json:json, transaction:tx);
            }
        }
        _checkpoint?.Invoke("indexes_before_activation");
        Execute(db, "PRAGMA user_version=3", transaction:tx);
        tx.Commit();
    }

    /// <summary>Keep cold records addressable by key. The partial index only tracks due hot records.</summary>
    private static void InitializeCollections(SqliteConnection db, SqliteTransaction tx) =>
        Execute(db, """
            CREATE TABLE metadata(
                profile TEXT NOT NULL, source TEXT NOT NULL, revision INTEGER NOT NULL, json TEXT NOT NULL,
                generation INTEGER NOT NULL DEFAULT 0 CHECK(generation BETWEEN 0 AND 2),
                touched INTEGER NOT NULL, next_check INTEGER NOT NULL, uses INTEGER NOT NULL DEFAULT 0, last_task TEXT,
                PRIMARY KEY(profile,source)) WITHOUT ROWID;
            CREATE INDEX pending_gc ON metadata(profile,next_check) WHERE generation<2;
            CREATE TABLE metadata_history(
                profile TEXT NOT NULL, source TEXT NOT NULL, version INTEGER NOT NULL, json TEXT NOT NULL,
                PRIMARY KEY(profile,source,version)) WITHOUT ROWID;
            CREATE TABLE presentations(
                profile TEXT NOT NULL, key TEXT NOT NULL, source TEXT NOT NULL, revision INTEGER NOT NULL,
                json TEXT NOT NULL, PRIMARY KEY(profile,key)) WITHOUT ROWID;
            CREATE INDEX presentation_source ON presentations(profile,source,revision);
            CREATE TABLE feedback(
                profile TEXT NOT NULL, key TEXT NOT NULL, source TEXT NOT NULL, revision INTEGER NOT NULL,
                json TEXT NOT NULL, PRIMARY KEY(profile,key)) WITHOUT ROWID;
            CREATE INDEX feedback_source ON feedback(profile,source,revision);
            CREATE TABLE maintenance(
                profile TEXT PRIMARY KEY, next_run INTEGER NOT NULL, pause INTEGER NOT NULL, batch INTEGER NOT NULL,
                scanned INTEGER NOT NULL, archived INTEGER NOT NULL, promoted INTEGER NOT NULL);
            """, transaction:tx);

    /// <summary>Bound the aggregate independently of the three indexed collections.</summary>
    private KnowledgeState BaseState(KnowledgeState state) => _taskWorking ? state :
        state with { Metadata = new(StringComparer.Ordinal), Feedback = new(StringComparer.Ordinal),
            Presentations = new(StringComparer.Ordinal) };

    /// <summary>Only full-state CAS and migrations replace a profile. Never truncate another profile or its receipts.</summary>
    private static void ReplaceCollections(SqliteConnection db, SqliteTransaction tx, string profile,
        KnowledgeState state, CancellationToken token)
    {
        Execute(db, """
            DELETE FROM metadata WHERE profile=$p;
            DELETE FROM presentations WHERE profile=$p;
            DELETE FROM feedback WHERE profile=$p;
            """, profile, transaction:tx);
        var touched = new Dictionary<string,long>(StringComparer.Ordinal);
        using (var dates = Command(db, """
            SELECT json_extract(json,'$.ResultKey'),max(unixepoch(json_extract(json,'$.CreatedAtUtc')))
            FROM receipts WHERE profile=$p AND json_extract(json,'$.Operation')='metadata' GROUP BY 1
            """, profile, transaction:tx))
        using (var reader = dates.ExecuteReader())
            while (reader.Read())
                if (!reader.IsDBNull(1)) touched[reader.GetString(0)] = reader.GetInt64(1);

        foreach (var receipt in state.Requests.Values)
            if (receipt.Operation == "metadata")
                touched[receipt.ResultKey] = Math.Max(touched.GetValueOrDefault(receipt.ResultKey), receipt.CreatedAtUtc.ToUnixTimeSeconds());

        var signals = new Dictionary<string,(string Task, int Uses)>(StringComparer.Ordinal);
        using var presentations = EventWriter(db, tx, profile, false);
        foreach (var (key, item) in state.Presentations)
        {
            token.ThrowIfCancellationRequested();
            if (key != item.Receipt) throw new InvalidDataException("Presentation key mismatch.");
            SaveEvent(presentations, key, item.SourceId, item.SourceRevision, item);
            if (state.Metadata.TryGetValue(item.SourceId, out var meta) && meta.SourceRevision == item.SourceRevision)
            {
                var prior = signals.GetValueOrDefault(item.SourceId);
                var uses = prior.Uses == 0 || prior.Task == item.TaskKey ? Math.Max(1, prior.Uses) : 2;
                signals[item.SourceId] = (item.TaskKey, uses);
                touched[item.SourceId] = Math.Max(touched.GetValueOrDefault(item.SourceId), item.PresentedAtUtc.ToUnixTimeSeconds());
            }
        }

        using var votes = EventWriter(db, tx, profile, true);
        foreach (var (key, vote) in state.Feedback)
        {
            token.ThrowIfCancellationRequested();
            if (!state.Presentations.TryGetValue(vote.Receipt, out var shown))
                throw new InvalidDataException("Feedback requires its original presentation.");
            SaveEvent(votes, key, shown.SourceId, shown.SourceRevision, vote);
            if (vote.Kind == KnowledgeFeedbackKind.Applied &&
                state.Metadata.TryGetValue(shown.SourceId, out var meta) && meta.SourceRevision == shown.SourceRevision)
            {
                signals[shown.SourceId] = (shown.TaskKey, 2);
                touched[shown.SourceId] = Math.Max(touched.GetValueOrDefault(shown.SourceId), vote.UpdatedAtUtc.ToUnixTimeSeconds());
            }
        }

        using var metadata = MetadataWriter(db, tx, profile);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var (key, item) in state.Metadata)
        {
            token.ThrowIfCancellationRequested();
            if (key != item.SourceId) throw new InvalidDataException("Metadata key mismatch.");
            var signal = signals.GetValueOrDefault(key);
            SaveMetadata(metadata, item, touched.GetValueOrDefault(key, now), signal.Task, signal.Uses);
        }
    }

    /// <summary>Use a prepared command so migration memory remains bounded to one row beyond the input.</summary>
    private static SqliteCommand MetadataWriter(SqliteConnection db, SqliteTransaction tx, string profile)
    {
        var cmd = Command(db, """
            INSERT INTO metadata(profile,source,revision,json,touched,next_check,last_task,uses)
            VALUES($p,$s,$r,$j,$t,$t+604800,$task,$uses)
            ON CONFLICT(profile,source) DO UPDATE SET revision=excluded.revision,json=excluded.json,
                generation=0,uses=0,last_task=NULL,touched=excluded.touched,next_check=excluded.next_check
            """, profile, transaction:tx);
        cmd.Parameters.Add("$s", SqliteType.Text);
        cmd.Parameters.Add("$r", SqliteType.Integer);
        cmd.Parameters.Add("$j", SqliteType.Text);
        cmd.Parameters.Add("$t", SqliteType.Integer);
        cmd.Parameters.Add("$task", SqliteType.Text);
        cmd.Parameters.Add("$uses", SqliteType.Integer);
        return cmd;
    }

    /// <summary>Every revision enters G0, including explicit reclassifications.</summary>
    private static void SaveMetadata(SqliteCommand cmd, KnowledgeMetadata item, long touched,
        string? task = null, int uses = 0)
    {
        cmd.Parameters["$s"].Value = item.SourceId;
        cmd.Parameters["$r"].Value = item.SourceRevision;
        cmd.Parameters["$j"].Value = JsonSerializer.Serialize(item);
        cmd.Parameters["$t"].Value = touched;
        cmd.Parameters["$task"].Value = (object?)task ?? DBNull.Value;
        cmd.Parameters["$uses"].Value = uses;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Presentations are immutable. A vote can change under its own revision fence.</summary>
    private static SqliteCommand EventWriter(SqliteConnection db, SqliteTransaction tx, string profile, bool vote)
    {
        var sql = vote
            ? "INSERT INTO feedback VALUES($p,$k,$s,$r,$j) ON CONFLICT(profile,key) DO UPDATE SET json=excluded.json, source=excluded.source, revision=excluded.revision"
            : "INSERT INTO presentations VALUES($p,$k,$s,$r,$j)";
        var cmd = Command(db, sql, profile, transaction:tx);
        cmd.Parameters.Add("$k", SqliteType.Text);
        cmd.Parameters.Add("$s", SqliteType.Text);
        cmd.Parameters.Add("$r", SqliteType.Integer);
        cmd.Parameters.Add("$j", SqliteType.Text);
        return cmd;
    }

    /// <summary>Index each event by the exact source revision as well as the original opaque key.</summary>
    private static void SaveEvent<T>(SqliteCommand cmd, string key, string source, long revision, T item)
    {
        cmd.Parameters["$k"].Value = key;
        cmd.Parameters["$s"].Value = source;
        cmd.Parameters["$r"].Value = revision;
        cmd.Parameters["$j"].Value = JsonSerializer.Serialize(item);
        cmd.ExecuteNonQuery();
    }
}
