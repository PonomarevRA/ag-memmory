using AgMemory.Contracts;
using Microsoft.Data.Sqlite;

namespace AgMemory.Storage.LanceDb;

public sealed partial class KnowledgeJournalStore
{
    // Legacy origins are nonnegative. The first transaction can commit before its compatibility fence exists.
    private const long PendingActivation = -1;

    /// <summary>Commits the first state and receipt together before allocating a compatibility fence.</summary>
    private async Task CommitFirstMutationAsync(string profile, string path, KnowledgeState replacement, string stateJson,
        KnowledgeRequestReceipt receipt, CancellationToken token, bool indexed = false)
    {
        Prepare(requireExisting: false);
        using var connection = Open(initialize: true);
        if (_taskWorking)
            await PrepareTaskRegistryAsync(connection, profile, path, token).ConfigureAwait(false);
        else
            _legacy.CheckMigrationTarget(path, hasDocument: false, token, CountUnfencedActivations(connection, token));
        using (var transaction = connection.BeginTransaction())
        {
            EnsureReceiptCapacity(connection, transaction, 1);
            if (_taskWorking)
                await EnsureTaskAdmissionAsync(path, new KnowledgeState(), replacement, connection, transaction, token).ConfigureAwait(false);
            // An interrupted explicit migration may have staged an empty state without a fence.
            Execute(connection, """
                DELETE FROM states WHERE profile=$p AND version=0 AND origin=0
                AND NOT EXISTS (SELECT 1 FROM receipts WHERE profile=$p)
                """, profile, transaction: transaction);
            Execute(connection, "INSERT INTO states(profile,version,origin,json) VALUES($p,1,$v,$j)",
                profile, PendingActivation, stateJson, transaction: transaction);
            // The compatibility fence may be interrupted. All indexes must already describe the committed write.
            if (_taskWorking) IndexTaskState(connection, transaction, profile, replacement);
            else if (indexed) WriteDelta(connection, transaction, profile, replacement, receipt);
            else ReplaceCollections(connection, transaction, profile, replacement, token);
            InsertReceipt(connection, profile, receipt, transaction);
            CommitMutation(transaction, token);
        }

        // Cancellation before commit leaves no profile. After commit, a retry must see the stored receipt.
        CompleteActivation(connection, profile, path, schema: 0);
    }

    /// <summary>Commits the write at the cancellation boundary and exposes the post-commit checkpoint for fault tests.</summary>
    private void CommitMutation(SqliteTransaction transaction, CancellationToken token)
    {
        _checkpoint?.Invoke("mutation_before_commit");
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        _checkpoint?.Invoke("mutation_committed");
    }

    /// <summary>Checks whether a committed first write still needs its fence to be published or confirmed.</summary>
    private static bool HasPendingActivation(SqliteConnection connection, string profile)
    {
        using var command = Command(connection, "SELECT 1 FROM states WHERE profile=$p AND origin=$v", profile, PendingActivation);
        return command.ExecuteScalar() is not null;
    }

    /// <summary>Repairs a post-commit interruption without replacing a competing legacy document or reapplying the write.</summary>
    private void CompleteActivation(SqliteConnection connection, string profile, string path, int schema)
    {
        if (schema == 1)
            throw new InvalidDataException("A legacy document conflicts with a committed first journal write.");
        if (schema == 0)
        {
            _legacy.FenceForJournal(path, version: 0, hadDocument: false, CancellationToken.None);
            _checkpoint?.Invoke("activation_fence_published");
        }

        // Once this flag clears, a later missing fence indicates damage rather than pending activation.
        Execute(connection, "UPDATE states SET origin=0 WHERE profile=$p AND origin=$v", profile, PendingActivation);
    }

    /// <summary>Accounts for committed new profiles before admitting another profile under the namespace lease.</summary>
    private int CountUnfencedActivations(SqliteConnection connection, CancellationToken token)
    {
        using var command = Command(connection, "SELECT profile FROM states WHERE origin=$v", version: PendingActivation);
        using var reader = command.ExecuteReader();
        var count = 0;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var schema = ReadDocumentSchema(_legacy.DocumentPath(reader.GetString(0)));
            if (schema == 1)
                throw new InvalidDataException("A legacy document conflicts with a committed first journal write.");
            if (schema == 0) count++;
        }
        return count;
    }
}
