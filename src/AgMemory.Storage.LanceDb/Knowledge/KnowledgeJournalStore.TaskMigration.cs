using System.Text.Json;
using AgMemory.Contracts;
using Microsoft.Data.Sqlite;

namespace AgMemory.Storage.LanceDb;

public sealed partial class KnowledgeJournalStore
{
    private sealed record TaskFile(string Path, string Profile, bool IsLegacy, bool HasJournalState);
    private sealed record JournalProfile(string Profile, long Version, long Origin)
    {
        public bool HasWrites => Version != Origin;
    }

    /// <summary>
    /// Reconciles the pre-v3 mixed directory once under the namespace lease. A v1 file remains
    /// authoritative until its receipt import commits and its individual schema fence is durable.
    /// Reopening before the final inventory checkpoint safely resumes from those fences.
    /// </summary>
    /// <param name="connection">Journal held under the task namespace lease.</param>
    /// <param name="token">Cancels the import between profiles and before publishing each fence.</param>
    /// <exception cref="InvalidDataException">A file does not preserve the journal's known task history.</exception>
    private async Task RebuildTaskInventoryAsync(SqliteConnection connection, CancellationToken token)
    {
        var files = InspectTaskInventory(connection, token);
        if (files.Count > RegistryBudget)
            throw KnowledgeQuotaException.Rejected(KnowledgeResource.RetainedTasks, files.Count, RegistryBudget);
        _legacy.ProtectTaskRegistry(requireExisting: false, token);
        foreach (var batch in files.Chunk(64))
        {
            var pending = new List<(string Path, long Version)>();
            using (var transaction = connection.BeginTransaction())
            {
                foreach (var file in batch)
                {
                    token.ThrowIfCancellationRequested();
                    if (file.IsLegacy)
                    {
                        var legacy = await _legacy.ReadForMigrationAsync(file.Path, token).ConfigureAwait(false);
                        // Reimporting an archived body would make expiry reversible if sweeps are off.
                        var keepArchive = file.HasJournalState &&
                            ValidateTaskContinuation(connection, transaction, file.Profile, legacy);
                        if (!keepArchive) ReplaceImportedProfile(connection, transaction, file.Profile, legacy, token);
                        pending.Add((file.Path, legacy.Version));
                    }
                    else
                    {
                        var state = ReadState(connection, file.Profile, transaction);
                        // A previously committed batch can already contain the compact placeholder.
                        // Its original expiry and archived body must survive a restart unchanged.
                        if (!IsArchivedGeneration(connection, transaction, file.Profile, state.Version))
                            IndexTaskState(connection, transaction, file.Profile, state);
                    }
                }
                transaction.Commit();
            }

            if (pending.Count > 0) _checkpoint?.Invoke("task_import_committed");
            foreach (var (path, version) in pending)
            {
                _legacy.FenceForJournal(path, version, hadDocument: true, token);
                _checkpoint?.Invoke("task_fence_published");
            }
        }
        token.ThrowIfCancellationRequested();
        Execute(connection, "UPDATE task_inventory SET ready=1 WHERE id=1");
    }

    /// <summary>
    /// A rollback or interrupted import may leave both a v1 file and an imported snapshot.
    /// Before replacing the snapshot, preserve both independent revision counters and all prior receipts.
    /// </summary>
    /// <param name="connection">Task journal containing the previous import.</param>
    /// <param name="transaction">Current migration batch.</param>
    /// <param name="profile">Journal identity resolved from the file digest.</param>
    /// <param name="legacy">Candidate v1 generation, possibly advanced before its fence was published.</param>
    /// <returns>True when the current archived generation must remain in place under its original fence.</returns>
    /// <exception cref="InvalidDataException">The candidate changes a known revision or its replay ledger.</exception>
    private bool ValidateTaskContinuation(SqliteConnection connection, SqliteTransaction transaction,
        string profile, KnowledgeState legacy)
    {
        var prior = ReadState(connection, profile, transaction);
        if (legacy.Version < prior.Version)
            throw new InvalidDataException("A legacy task document predates its imported revision.");
        var sameVersion = legacy.Version == prior.Version;
        ValidateImportedReceipts(connection, transaction, profile, legacy, sameVersion);
        if (!sameVersion)
        {
            // An old writer may have advanced L2 while the first file fence was still pending.
            if ((legacy.WorkingSet?.Revision ?? 0) <= (prior.WorkingSet?.Revision ?? 0))
                throw new InvalidDataException("The legacy task did not advance its working revision.");
            return false;
        }

        if (IsArchivedGeneration(connection, transaction, profile, prior.Version))
        {
            // The archive row was verified above. PreserveTaskBody compares the entire original,
            // including its deadline, under this same transaction without rewriting the row.
            var body = legacy.WorkingSet ?? throw new InvalidDataException("Missing archived task body.");
            PreserveTaskBody(connection, transaction, TaskDigest(profile), prior.Version, body);
            return true;
        }

        // Record equality alone compares the array fields by reference.
        if (JsonSerializer.Serialize(legacy.WorkingSet) != JsonSerializer.Serialize(prior.WorkingSet))
            throw new InvalidDataException("A legacy task changed its working set without advancing its version.");
        return false;
    }

    /// <summary>
    /// Requires every previously imported receipt to remain identical before a task file can replace the ledger.
    /// </summary>
    /// <param name="connection">Task journal containing the previous import.</param>
    /// <param name="transaction">Current migration batch.</param>
    /// <param name="profile">Journal identity resolved from the file digest.</param>
    /// <param name="legacy">Candidate file containing the full replay ledger.</param>
    /// <param name="sameVersion">Disallow new receipts when the imported version has not advanced.</param>
    /// <exception cref="InvalidDataException">A receipt was lost, changed or added under the same version.</exception>
    private static void ValidateImportedReceipts(SqliteConnection connection, SqliteTransaction transaction,
        string profile, KnowledgeState legacy, bool sameVersion)
    {
        using var command = Command(connection, "SELECT key,json FROM receipts WHERE profile=$p", profile, transaction: transaction);
        using var reader = command.ExecuteReader();
        var count = 0;
        while (reader.Read())
        {
            if (!legacy.Requests.TryGetValue(reader.GetString(0), out var receipt) ||
                receipt != Decode<KnowledgeRequestReceipt>(reader.GetString(1)))
                throw new InvalidDataException("A legacy task document does not preserve its imported receipts.");
            count++;
        }

        if (sameVersion && count != legacy.Requests.Count)
            throw new InvalidDataException("A legacy task added receipts without advancing its version.");
    }

    /// <summary>Checks that the archived body exists before trusting an already indexed cold generation.</summary>
    private static bool IsArchivedGeneration(SqliteConnection connection, SqliteTransaction transaction,
        string profile, long version)
    {
        using var lookup = Command(connection, """
            SELECT a.version IS NOT NULL FROM task_registry r
            LEFT JOIN task_archive a ON a.digest=r.digest AND a.version=r.version
            WHERE r.profile=$p AND r.version=$v AND r.archived=1
            """, profile, version, transaction: transaction);
        return lookup.ExecuteScalar() switch
        {
            1L => true,
            null => false,
            _ => throw new InvalidDataException("Missing archived task generation.")
        };
    }

    /// <summary>
    /// Matches files with journal identities before activation or a mixed snapshot.
    /// </summary>
    /// <param name="connection">Existing journal, or null for a file-only inventory.</param>
    /// <param name="token">Cancels inspection between files.</param>
    /// <returns>Files with their resolved identity and any prior journal state to verify during import.</returns>
    /// <exception cref="InvalidDataException">A committed journal profile or file fence has no matching counterpart.</exception>
    private List<TaskFile> InspectTaskInventory(SqliteConnection? connection, CancellationToken token)
    {
        var files = new List<TaskFile>();
        var states = connection is null ? new Dictionary<string, JournalProfile>() : TaskJournalProfiles(connection, token);
        foreach (var path in _legacy.ListTaskDocuments(token, journal: true))
        {
            token.ThrowIfCancellationRequested();
            var digest = Path.GetFileNameWithoutExtension(path);
            states.Remove(digest, out var entry);
            var schema = ReadDocumentSchema(path);
            if (schema == 0 || (schema == 2 && entry is null))
                throw new InvalidDataException("A task fence is missing its journal profile.");
            if (schema == 1 && entry is { HasWrites: true })
                throw new InvalidDataException("A task has journal writes without an active fence.");
            files.Add(new(path, entry?.Profile ?? LegacyAlias + digest, schema == 1, entry is not null));
        }

        // A first write from v2 can still be between the durable commit and its file fence.
        // Count and index it now, but only the exact profile open may complete activation.
        foreach (var state in states.Values)
        {
            if (state.Origin == PendingActivation)
                files.Add(new(_legacy.DocumentPath(state.Profile), state.Profile, false, true));
            else if (state.Version != 0)
                throw new InvalidDataException("A task journal profile is missing its fence.");
        }
        return files;
    }

    /// <summary>Matches opaque v1 file names to imported state without guessing user labels.</summary>
    private Dictionary<string, JournalProfile> TaskJournalProfiles(SqliteConnection connection, CancellationToken token)
    {
        var result = new Dictionary<string, JournalProfile>(StringComparer.Ordinal);
        using var command = Command(connection, "SELECT profile,version,origin FROM states");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var profile = reader.GetString(0);
            var version = reader.GetInt64(1);
            var digest = TaskDigest(profile);
            if (!result.TryAdd(digest, new(profile, version, reader.GetInt64(2))))
                throw new InvalidDataException("Duplicate task inventory identity.");
        }
        return result;
    }

    /// <summary>Moves both state and replay rows from the digest alias to the verified exact profile atomically.</summary>
    private void BindTaskProfile(SqliteConnection connection, string profile, string path)
    {
        var digest = Path.GetFileNameWithoutExtension(path);
        string stored;
        bool expired;
        using (var lookup = Command(connection, """
            SELECT profile, archived=0 AND expires_ticks IS NOT NULL AND expires_ticks<=$v
            FROM task_registry WHERE digest=$k
            """, version: DateTimeOffset.UtcNow.UtcTicks, key: digest))
        using (var reader = lookup.ExecuteReader())
        {
            if (!reader.Read())
            {
                if (File.Exists(path)) throw new InvalidDataException("The task is missing from the completed registry.");
                return;
            }
            stored = reader.GetString(0);
            expired = AutomaticMaintenance && reader.GetBoolean(1);
        }

        if (stored == profile && !expired) return;
        if (stored != profile && stored != LegacyAlias + digest) throw new InvalidDataException("Unexpected task registry profile.");
        using var transaction = connection.BeginTransaction();
        if (expired) ArchiveExpiredTasks(connection, transaction, digest);
        if (stored != profile)
        {
            Execute(connection, """
                UPDATE states SET profile=$p WHERE profile=$k;
                UPDATE receipts SET profile=$p WHERE profile=$k;
                UPDATE task_registry SET profile=$p WHERE profile=$k;
                """, profile, key: stored, transaction: transaction);
        }
        transaction.Commit();
    }
}
