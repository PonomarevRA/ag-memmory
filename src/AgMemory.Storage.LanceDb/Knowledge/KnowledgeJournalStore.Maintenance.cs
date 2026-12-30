using System.Diagnostics;
using AgMemory.Contracts;
using Microsoft.Data.Sqlite;

namespace AgMemory.Storage.LanceDb;

/// <summary>Bounded work over the partial index. A dry run reports the same decisions without applying them.</summary>
public sealed record KnowledgeMaintenanceResult(int Examined, int Archived, int Promoted);

public sealed partial class KnowledgeJournalStore
{
    private const int WeekSeconds = 7 * 86400;
    private const int ColdSeconds = 30 * 86400;

    /// <summary>Disable scheduling without disabling the durable, exact-source lookup path.</summary>
    public bool AutomaticMaintenance { get; set; } =
        !string.Equals(Environment.GetEnvironmentVariable("AGMEMORY_MAINTENANCE"), "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>Cold records remain readable and voting still works when promotion is disabled.</summary>
    public bool AutomaticRehydration { get; set; } =
        !string.Equals(Environment.GetEnvironmentVariable("AGMEMORY_REHYDRATION"), "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>Rehearse or run one bounded batch. No canonical record, audit entry or revision is removed.</summary>
    public async Task<KnowledgeMaintenanceResult> MaintainAsync(string profile, DateTimeOffset now,
        int batchSize = 64, bool dryRun = true, CancellationToken token = default)
    {
        if (_taskWorking) throw new InvalidOperationException("Requires a knowledge namespace.");
        if (batchSize is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(batchSize));
        var path = _legacy.PrepareMigrationLease(profile);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var db = await OpenProfileAsync(profile, path, false, token).ConfigureAwait(false);
            if (db is null) return new(0,0,0);
            using var tx = db.BeginTransaction();
            var result = ProcessBatch(db, tx, profile, now.ToUnixTimeSeconds(), batchSize, dryRun, token);
            if (!dryRun) tx.Commit();
            return result;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Try one background pass on a previously activated v3 journal. Null means a foreground
    /// owner already holds the lease. The returned delay is a hint, SQLite arbitrates across hosts.</summary>
    public TimeSpan? TryRunScheduledMaintenance(string profile, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (_taskWorking) throw new InvalidOperationException("Requires a knowledge namespace.");
        var idle = TimeSpan.FromMinutes(1);
        if (!AutomaticMaintenance || !File.Exists(_database)) return idle;
        var path = _legacy.PrepareMigrationLease(profile);
        if (!_gate.TryWait()) return null;
        try
        {
            if (ReadDocumentSchema(path) != 2) return idle;
            Prepare(requireExisting: true);
            // Opening through the foreground path could migrate v2 while the owner is offline.
            var options = new SqliteConnectionStringBuilder(_connectionString)
            {
                Mode = SqliteOpenMode.ReadWrite,
                DefaultTimeout = 1
            };
            using var db = new SqliteConnection(options.ToString());
            db.Open();
            using var schema = Command(db, "PRAGMA user_version");
            if (Convert.ToInt32(schema.ExecuteScalar()) != 3) return idle;
            using var size = Command(db, "PRAGMA page_size");
            if (Convert.ToInt64(size.ExecuteScalar()) != DatabasePageSize)
                throw new InvalidDataException("Unsupported journal page size.");
            Execute(db, JournalPragmas);
            using var tx = db.BeginTransaction();
            using var exists = Command(db, "SELECT 1 FROM states WHERE profile=$p", profile, transaction: tx);
            if (exists.ExecuteScalar() is null) return idle;
            var delay = RunDueMaintenance(db, tx, profile, token);
            _checkpoint?.Invoke("maintenance_before_commit");
            token.ThrowIfCancellationRequested();
            tx.Commit();
            return TimeSpan.FromSeconds(delay);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Publish the next run in the same transaction as the batch so another host never repeats it.</summary>
    private int RunDueMaintenance(SqliteConnection db, SqliteTransaction tx, string profile, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var delay = 60;
        var batch = 32;
        using (var query = Command(db, "SELECT next_run,pause,batch FROM maintenance WHERE profile=$p", profile, transaction:tx))
        using (var row = query.ExecuteReader())
        {
            if (row.Read())
            {
                var remaining = row.GetInt64(0) - now;
                if (remaining > 0) return (int)Math.Min(3600, remaining);
                delay = Math.Clamp(row.GetInt32(1), 5, 3600);
                batch = Math.Clamp(row.GetInt32(2), 16, 128);
            }
        }
        using var pressure = Command(db, """
            SELECT max((SELECT n FROM receipt_total)*1.0/$requests,
                       (SELECT page_count FROM pragma_page_count)*1.0/$pages)
            """, transaction:tx);
        pressure.Parameters.AddWithValue("$requests", MaximumRequests);
        pressure.Parameters.AddWithValue("$pages", MaximumDatabaseBytes / DatabasePageSize);
        var fraction = Convert.ToDouble(pressure.ExecuteScalar());
        var result = ProcessBatch(db, tx, profile, now, batch, false, token);
        var productive = result.Archived + result.Promoted > 0;
        if (!productive)
        {
            delay = Math.Min(3600, delay * 2);
            batch = Math.Max(16, batch / 2);
        }
        else
        {
            delay = fraction >= .90 ? 5 : fraction >= .80 ? 15 : 60;
            batch = Math.Min(128, batch * 2);
        }
        using var save = Command(db, """
            INSERT INTO maintenance VALUES($p,$next,$delay,$batch,$scanned,$archived,$promoted)
            ON CONFLICT(profile) DO UPDATE SET next_run=excluded.next_run,pause=excluded.pause,batch=excluded.batch,
                scanned=scanned+excluded.scanned,archived=archived+excluded.archived,promoted=promoted+excluded.promoted
            """, profile, transaction:tx);
        save.Parameters.AddWithValue("$next", now + delay);
        save.Parameters.AddWithValue("$delay", delay);
        save.Parameters.AddWithValue("$batch", batch);
        save.Parameters.AddWithValue("$scanned", result.Examined);
        save.Parameters.AddWithValue("$archived", result.Archived);
        save.Parameters.AddWithValue("$promoted", result.Promoted);
        save.ExecuteNonQuery();
        return delay;
    }

    /// <summary>Guarded records remain resident. A cold transition only drops the due-index entry.
    /// Events and classifications remain in the primary index and still participate in exact reads.</summary>
    private static KnowledgeMaintenanceResult ProcessBatch(SqliteConnection db, SqliteTransaction tx,
        string profile, long now, int limit, bool dryRun, CancellationToken token)
    {
        var start = Stopwatch.GetTimestamp();
        var candidates = new List<(KnowledgeMetadata Row, long Touched, int Generation, int Uses)>();
        using (var query = Command(db, """
            SELECT json,touched,generation,uses FROM metadata
            WHERE profile=$p AND generation<2 AND next_check<=$t ORDER BY next_check LIMIT $n
            """, profile, transaction:tx))
        {
            query.Parameters.AddWithValue("$t", now);
            query.Parameters.AddWithValue("$n", limit);
            using var reader = query.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (candidates.Count > 0 && Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 20) break;
                candidates.Add((Decode<KnowledgeMetadata>(reader.GetString(0)), reader.GetInt64(1), reader.GetInt32(2), reader.GetInt32(3)));
            }
        }

        var scanned = 0;
        var archived = 0;
        var promoted = 0;
        using var update = Command(db, """
            UPDATE metadata SET generation=$g,next_check=$next
            WHERE profile=$p AND source=$id AND revision=$r AND touched=$t AND generation<2
            """, profile, transaction:tx);
        foreach (var (row, touched, generation, uses) in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (scanned > 0 && Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 20) break;
            scanned++;
            var guarded = row.Foundation != FoundationStatus.None || row.ReviewAtUtc.HasValue;
            var target = generation;
            if (!guarded && touched <= now - ColdSeconds) target = 2;
            else if (uses > 1 || guarded) target = 1;
            if (target == 2) archived++;
            if (target == 1 && generation == 0) promoted++;
            if (dryRun) continue;

            update.Parameters.Clear();
            update.Parameters.AddWithValue("$p", profile);
            update.Parameters.AddWithValue("$id", row.SourceId);
            update.Parameters.AddWithValue("$r", row.SourceRevision);
            update.Parameters.AddWithValue("$t", touched);
            update.Parameters.AddWithValue("$g", target);
            update.Parameters.AddWithValue("$next", guarded ? now + WeekSeconds : touched + ColdSeconds);
            if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("knowledge_conflict");
        }
        return new(scanned, archived, promoted);
    }
}
