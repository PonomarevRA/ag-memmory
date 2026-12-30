using AgMemory.Contracts;
using Microsoft.Data.Sqlite;

namespace AgMemory.Storage.LanceDb;

public sealed partial class KnowledgeJournalStore
{
    /// <summary>Reports active slots and revision fences without migrating v1 or v2 on a diagnostic read.</summary>
    public async Task<TaskWorkingCapacity> ReadTaskWorkingCapacityAsync(CancellationToken token = default)
    {
        if (!_taskWorking) throw new InvalidOperationException("Task capacity requires the task working store.");
        token.ThrowIfCancellationRequested();
        if (!_legacy.PrepareExistingTaskNamespace()) return TaskCapacity(0, 0);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            using var connection = OpenTaskDatabase();
            return await CountTaskSlotsAsync(connection, null, DateTimeOffset.UtcNow, token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Inspects a fenced task without importing old files or binding an anonymous legacy key.</summary>
    private KnowledgeJournalStatus ReadTaskStatus(string profile, string path)
    {
        using var database = OpenTaskDatabase() ?? throw new InvalidDataException("The task journal database is missing.");
        using var schema = Command(database, "PRAGMA user_version");
        var version = Convert.ToInt32(schema.ExecuteScalar());
        if (version is not (2 or 3)) throw new InvalidDataException("Unsupported task journal schema.");
        if (version == 3)
        {
            var digest = Path.GetFileNameWithoutExtension(path);
            using var entry = Command(database, "SELECT profile FROM task_registry WHERE digest=$k", key: digest);
            if (entry.ExecuteScalar() is string stored && stored != profile)
            {
                if (stored != LegacyAlias + digest) throw new InvalidDataException("Unexpected task registry profile.");
                profile = stored;
            }
        }
        var state = ReadState(database, profile);
        using var count = Command(database, "SELECT count(*) FROM receipts WHERE profile=$p", profile);
        using var total = Command(database, version == 3 ? "SELECT n FROM receipt_total" : "SELECT count(*) FROM receipts");
        return new(state.Version, Convert.ToInt32(count.ExecuteScalar()), Convert.ToInt32(total.ExecuteScalar()));
    }

    /// <summary>Checks activation before allocating a new profile. Renewal never consumes a second active slot.</summary>
    private async Task EnsureTaskAdmissionAsync(string path, KnowledgeState current, KnowledgeState replacement,
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        if (replacement.WorkingSet is not { } working || working.ExpiresAtUtc <= now ||
            current.WorkingSet?.ExpiresAtUtc > now) return;
        // The registry trigger counts new identities in this transaction. IndexTaskState enforces its distinct budget.
        var slots = await CountTaskSlotsAsync(connection, transaction, now, token).ConfigureAwait(false);
        if (slots.Active >= slots.MaximumActive)
            throw KnowledgeQuotaException.Rejected(KnowledgeResource.ActiveTasks, slots.Active, slots.MaximumActive);

        // Even with background work disabled, resuming a task must not discard an unarchived body.
        if (current.WorkingSet is not null)
            ArchiveExpiredTasks(connection, transaction, Path.GetFileNameWithoutExtension(path));
    }

    /// <summary>Opens a diagnostic connection without advancing the schema or creating an empty journal.</summary>
    private SqliteConnection? OpenTaskDatabase()
    {
        if (!DatabaseExists()) return null;
        Prepare(requireExisting: true);
        var options = new SqliteConnectionStringBuilder(_connectionString) { Mode = SqliteOpenMode.ReadOnly };
        var connection = new SqliteConnection(options.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    /// <summary>Counts only the live expiry range. Cold rows and replay history are outside this scan.</summary>
    private async Task<TaskWorkingCapacity> CountTaskSlotsAsync(SqliteConnection? connection,
        SqliteTransaction? transaction, DateTimeOffset now, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (connection is not null)
        {
            using var schema = Command(connection, "PRAGMA user_version", transaction: transaction);
            var version = Convert.ToInt32(schema.ExecuteScalar());
            if (version is not (0 or 2 or 3)) throw new InvalidDataException("Unsupported task journal schema.");
            if (version == 3)
            {
                using var ready = Command(connection, "SELECT ready FROM task_inventory WHERE id=1", transaction: transaction);
                if (ready.ExecuteScalar() is 1L)
                {
                    _legacy.ProtectTaskRegistry(requireExisting: true, token);
                    using var count = Command(connection, """
                        SELECT count(*) FROM task_registry WHERE archived=0 AND expires_ticks>$v
                        """, version: now.UtcTicks, transaction: transaction);
                    return TaskCapacity(Convert.ToInt32(count.ExecuteScalar()), RetainedTasks(connection, transaction));
                }
            }

            if (version == 0)
            {
                using var objects = Command(connection, "SELECT count(*) FROM sqlite_master", transaction: transaction);
                if (Convert.ToInt64(objects.ExecuteScalar()) != 0) throw new InvalidDataException("Unrecognized journal database.");
                connection = null;
            }
        }

        return await CountMixedTaskSlotsAsync(connection, now, token).ConfigureAwait(false);
    }

    /// <summary>Uses file authority until the entire inventory is verified, including interrupted v1 imports.</summary>
    private async Task<TaskWorkingCapacity> CountMixedTaskSlotsAsync(SqliteConnection? connection,
        DateTimeOffset now, CancellationToken token)
    {
        var files = InspectTaskInventory(connection, token);
        var active = 0;
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            var state = file.IsLegacy
                ? await _legacy.ReadForMigrationAsync(file.Path, token).ConfigureAwait(false)
                : ReadState(connection!, file.Profile);
            if (state.WorkingSet?.ExpiresAtUtc > now) active++;
        }
        return TaskCapacity(active, files.Count);
    }

    private TaskWorkingCapacity TaskCapacity(int active, int retained) =>
        new(active, retained, KnowledgeFileStoreOptions.DefaultMaximumProfiles, RegistryBudget);
}
