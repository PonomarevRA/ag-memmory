using System.Globalization;
using AgMemory.Contracts;
using Microsoft.Data.Sqlite;

namespace AgMemory.Storage.LanceDb;

public sealed partial class KnowledgeJournalStore
{
    /// <summary>Counts task slots at one instant without importing any of the remaining v1 task profiles.</summary>
    public async Task<TaskWorkingCapacity> ReadTaskWorkingCapacityAsync(CancellationToken token = default)
    {
        if (!_taskWorking) throw new InvalidOperationException("Task capacity requires the task working store.");
        token.ThrowIfCancellationRequested();
        if (!_legacy.PrepareExistingTaskNamespace())
            return new(0, 0, KnowledgeFileStoreOptions.DefaultMaximumProfiles,
                KnowledgeFileStoreOptions.DefaultMaximumRetainedTaskProfiles);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var files = _legacy.ListTaskDocuments(token);
            using var connection = OpenTaskDatabase();
            var (active, retained) = await CountTaskProfilesAsync(files, null, DateTimeOffset.UtcNow,
                connection, null, token).ConfigureAwait(false);
            return new(active, retained, KnowledgeFileStoreOptions.DefaultMaximumProfiles,
                KnowledgeFileStoreOptions.DefaultMaximumRetainedTaskProfiles);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Reserves space under the namespace lease. A rejected activation leaves a new profile unallocated.</summary>
    private async Task EnsureTaskAdmissionAsync(string path, KnowledgeState current, KnowledgeState replacement,
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        if (replacement.WorkingSet is not { } working || working.ExpiresAtUtc <= now ||
            current.WorkingSet?.ExpiresAtUtc > now) return;
        var files = _legacy.ListTaskDocuments(token);
        var otherFiles = files.Count - (files.Contains(path, StringComparer.Ordinal) ? 1 : 0);
        if (otherFiles < KnowledgeFileStoreOptions.DefaultMaximumProfiles &&
            !HasPendingActivation(connection, transaction: transaction)) return;

        var (active, _) = await CountTaskProfilesAsync(files, path, now, connection,
            transaction, token).ConfigureAwait(false);
        if (active >= KnowledgeFileStoreOptions.DefaultMaximumProfiles)
            throw new InvalidOperationException("knowledge_capacity_exceeded");
    }

    /// <summary>An interrupted first database open leaves only legacy tasks to count until a schema is committed.</summary>
    private SqliteConnection? OpenTaskDatabase()
    {
        if (!DatabaseExists()) return null;
        Prepare(requireExisting: true);
        return OpenDatabase(initialize: false, allowEmpty: true);
    }

    /// <summary>Counts legacy, fenced and committed first writes once each, even when activation was interrupted.</summary>
    private async Task<(int Active, int Retained)> CountTaskProfilesAsync(List<string> files, string? exclude, DateTimeOffset now,
        SqliteConnection? connection, SqliteTransaction? transaction, CancellationToken token)
    {
        var journalTasks = ReadTaskExpirations(connection, transaction, token);
        var active = 0;
        foreach (var path in files)
        {
            token.ThrowIfCancellationRequested();
            var imported = journalTasks.Remove(path, out var entry);
            if (path == exclude) continue;
            if (imported && ReadDocumentSchema(path) == 2)
            {
                if (entry.ExpiresAt > now) active++;
                continue;
            }

            if (imported && entry.HasWrites)
                throw new InvalidDataException("A task has journal writes without an active fence.");
            var legacyState = await _legacy.ReadForMigrationAsync(path, token).ConfigureAwait(false);
            if (legacyState.WorkingSet?.ExpiresAtUtc > now) active++;
        }

        var retained = files.Count;
        foreach (var entry in journalTasks.Values)
        {
            if (entry.Origin == PendingActivation)
            {
                retained++;
                if (entry.ExpiresAt > now) active++;
            }
            else if (entry.Version != 0)
                throw new InvalidDataException("A task journal profile is missing its fence.");
        }
        return (active, retained);
    }

    /// <summary>Projects expiry and generation for each bounded task profile without deserializing the full aggregate.</summary>
    private Dictionary<string, TaskJournalEntry> ReadTaskExpirations(SqliteConnection? connection,
        SqliteTransaction? transaction, CancellationToken token)
    {
        var result = new Dictionary<string, TaskJournalEntry>(StringComparer.Ordinal);
        if (connection is null) return result;
        using var command = Command(connection, """
            SELECT profile, version, origin, json_extract(json, '$.WorkingSet.ExpiresAtUtc')
            FROM states
            """, transaction: transaction);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (result.Count >= KnowledgeFileStoreOptions.DefaultMaximumRetainedTaskProfiles)
                throw new InvalidOperationException("knowledge_capacity_exceeded");
            DateTimeOffset? expiry = reader.IsDBNull(3) ? null : DateTimeOffset.Parse(reader.GetString(3), CultureInfo.InvariantCulture);
            var version = reader.GetInt64(1);
            result.Add(_legacy.DocumentPath(reader.GetString(0)), new(expiry, version, reader.GetInt64(2)));
        }
        return result;
    }

    private readonly record struct TaskJournalEntry(DateTimeOffset? ExpiresAt, long Version, long Origin)
    {
        public bool HasWrites => Version != Origin;
    }
}
