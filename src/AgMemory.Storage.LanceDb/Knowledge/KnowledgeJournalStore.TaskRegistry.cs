using System.Text.Json;
using AgMemory.Contracts;
using Microsoft.Data.Sqlite;

namespace AgMemory.Storage.LanceDb;

public sealed partial class KnowledgeJournalStore
{
    // A control character can never occur in an external profile accepted by DocumentPath.
    private const string LegacyAlias = "\u0001v1:";
    private const int ArchiveBatchSize = 8;

    /// <summary>Creates the durable revision/expiry index in the same transaction as the v3 schema fence.</summary>
    private static void InitializeTaskRegistry(SqliteConnection connection, SqliteTransaction transaction)
    {
        Execute(connection, """
            CREATE TABLE task_registry (
              digest TEXT PRIMARY KEY, profile TEXT NOT NULL UNIQUE, version INTEGER NOT NULL,
              revision INTEGER, expires_ticks INTEGER, archived INTEGER NOT NULL DEFAULT 0
            ) WITHOUT ROWID;
            CREATE INDEX task_live ON task_registry(expires_ticks) WHERE archived=0;
            CREATE TABLE task_archive (
              digest TEXT NOT NULL, version INTEGER NOT NULL, working TEXT NOT NULL,
              PRIMARY KEY(digest,version)
            ) WITHOUT ROWID;
            CREATE TABLE task_inventory (id INTEGER PRIMARY KEY CHECK(id=1), ready INTEGER NOT NULL, retained INTEGER NOT NULL);
            INSERT INTO task_inventory VALUES(1,0,0);
            CREATE TRIGGER task_added AFTER INSERT ON task_registry BEGIN
              UPDATE task_inventory SET retained=retained+1 WHERE id=1;
            END;
            CREATE TRIGGER task_removed AFTER DELETE ON task_registry BEGIN
              UPDATE task_inventory SET ready=0,retained=retained-1 WHERE id=1;
            END;
            """, transaction: transaction);
    }

    /// <summary>Requires validation of all fences after an operator rolls a profile back to file storage.</summary>
    private static void InvalidateTaskRegistry(SqliteConnection connection, SqliteTransaction? transaction = null) =>
        Execute(connection, "UPDATE task_inventory SET ready=0 WHERE id=1", transaction: transaction);

    /// <summary>
    /// Indexes an imported or updated task in the same transaction as its receipts.
    /// Empty tasks already present during migration consume a registry entry only.
    /// </summary>
    /// <param name="connection">Task journal held under the namespace lease.</param>
    /// <param name="transaction">Active import or mutation transaction.</param>
    /// <param name="profile">Exact profile or provisional legacy alias.</param>
    /// <param name="state">Generation whose expiry and working revision must be indexed.</param>
    /// <exception cref="InvalidDataException">The task identity or its archived generation is inconsistent.</exception>
    /// <exception cref="InvalidOperationException">A new identity exceeds the registry quota.</exception>
    private void IndexTaskState(SqliteConnection connection, SqliteTransaction transaction, string profile, KnowledgeState state)
    {
        var digest = TaskDigest(profile);
        var working = state.WorkingSet;
        var previous = RetainedTasks(connection, transaction);
        using var command = Command(connection, """
            INSERT INTO task_registry(digest,profile,version,revision,expires_ticks)
            VALUES($k,$p,$v,$revision,$expiry)
            ON CONFLICT(digest) DO UPDATE SET version=excluded.version,revision=excluded.revision,
                expires_ticks=excluded.expires_ticks,archived=0 WHERE profile=excluded.profile
            """, profile, state.Version, key: digest, transaction: transaction);
        command.Parameters.AddWithValue("$revision", (object?)working?.Revision ?? DBNull.Value);
        command.Parameters.AddWithValue("$expiry", (object?)working?.ExpiresAtUtc.UtcTicks ?? DBNull.Value);
        if (command.ExecuteNonQuery() != 1) throw new InvalidDataException("Task registry identity mismatch.");
        if (previous >= RegistryBudget && RetainedTasks(connection, transaction) > previous)
            throw KnowledgeQuotaException.Rejected(KnowledgeResource.RetainedTasks, previous, RegistryBudget);
        if (AutomaticMaintenance) ArchiveExpiredTasks(connection, transaction);
    }

    /// <summary>
    /// Moves expired bodies to keyed history in the writer's transaction. The aggregate retains
    /// only a non-live revision for existing CAS readers. Receipt rows are never removed.
    /// </summary>
    private void ArchiveExpiredTasks(SqliteConnection connection, SqliteTransaction transaction, string? digest = null)
    {
        var now = DateTimeOffset.UtcNow;
        var due = new List<(string Profile, string Digest, long Version, long Revision)>(ArchiveBatchSize);
        const string byTime = """
            SELECT profile,digest,version,revision FROM task_registry
            WHERE archived=0 AND expires_ticks<=$v ORDER BY expires_ticks LIMIT $limit
            """;
        const string byKey = """
            SELECT profile,digest,version,revision FROM task_registry
            WHERE digest=$k AND archived=0 AND expires_ticks<=$v LIMIT $limit
            """;
        using (var query = Command(connection, digest is null ? byTime : byKey,
            version: now.UtcTicks, key: digest, transaction: transaction))
        {
            query.Parameters.AddWithValue("$limit", ArchiveBatchSize);
            using var reader = query.ExecuteReader();
            while (reader.Read()) due.Add((reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3)));
        }

        foreach (var item in due)
        {
            var state = ReadState(connection, item.Profile, transaction);
            if (state.Version != item.Version || state.WorkingSet is not { } working ||
                working.Revision != item.Revision || working.ExpiresAtUtc > now)
                throw new InvalidDataException("The task expiry index disagrees with its working state.");

            PreserveTaskBody(connection, transaction, item.Digest, item.Version, working);
            // Expiry is irreversible even if the wall clock is subsequently adjusted backwards.
            state.WorkingSet = new(working.Revision, "", [], [], [], "", DateTimeOffset.MinValue);
            Execute(connection, """
                UPDATE states SET json=$j WHERE profile=$p AND version=$v;
                UPDATE task_registry SET archived=1 WHERE profile=$p AND version=$v;
                """, item.Profile, item.Version, SerializeState(state), transaction: transaction);
        }
    }

    /// <summary>Reimport may meet an existing historical body. Never overwrite a different body for that version.</summary>
    private static void PreserveTaskBody(SqliteConnection connection, SqliteTransaction transaction,
        string digest, long version, KnowledgeWorkingSet working)
    {
        var json = JsonSerializer.Serialize(working);
        using var existing = Command(connection, "SELECT working FROM task_archive WHERE digest=$k AND version=$v",
            version: version, key: digest, transaction: transaction);
        if (existing.ExecuteScalar() is string stored)
        {
            if (stored != json) throw new InvalidDataException("Task archive differs from the working generation.");
            return;
        }
        Execute(connection, "INSERT INTO task_archive(digest,version,working) VALUES($k,$v,$j)",
            version: version, json: json, key: digest, transaction: transaction);
    }

    /// <summary>Derives the same opaque name for known and not-yet-bound legacy task keys.</summary>
    private string TaskDigest(string profile) => profile.StartsWith(LegacyAlias, StringComparison.Ordinal)
        ? profile[LegacyAlias.Length..] : Path.GetFileNameWithoutExtension(_legacy.DocumentPath(profile));

    /// <summary>Completes a restartable import and binds a digest-only legacy row on first access.</summary>
    private async Task PrepareTaskRegistryAsync(SqliteConnection connection, string profile, string path, CancellationToken token)
    {
        using var ready = Command(connection, "SELECT ready FROM task_inventory WHERE id=1");
        var complete = ready.ExecuteScalar() is 1L;
        if (complete) _legacy.ProtectTaskRegistry(requireExisting: true, token);
        else await RebuildTaskInventoryAsync(connection, token).ConfigureAwait(false);
        BindTaskProfile(connection, profile, path);
    }

    /// <summary>Reads the same bounded total that insertions update transactionally.</summary>
    private static int RetainedTasks(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = Command(connection, "SELECT retained FROM task_inventory WHERE id=1", transaction: transaction);
        return checked((int)(command.ExecuteScalar() as long? ?? throw new InvalidDataException("Missing task inventory.")));
    }

    /// <summary>Internal test override avoids changing a process-wide limit while other stores are active.</summary>
    internal int? RegistryLimitOverride { get; init; }
    private int RegistryBudget => RegistryLimitOverride ?? TaskRegistryLimit;

    /// <summary>Operator control over the registry quota. The independent database and receipt limits still apply.</summary>
    public static int TaskRegistryLimit
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("AGMEMORY_TASK_REGISTRY_LIMIT");
            if (string.IsNullOrEmpty(configured)) return KnowledgeFileStoreOptions.DefaultMaximumRetainedTaskProfiles;
            if (!int.TryParse(configured, out var value) || value is < KnowledgeFileStoreOptions.DefaultMaximumProfiles or > 10_000_000)
                throw new InvalidOperationException("Invalid AGMEMORY_TASK_REGISTRY_LIMIT.");
            return value;
        }
    }
}
