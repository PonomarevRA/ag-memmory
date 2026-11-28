using AgMemory.Contracts;

namespace AgMemory.Storage.LanceDb;

public sealed partial class KnowledgeFileStore
{
    /// <summary>Reuses the legacy structural/aggregate validator for journal snapshots; the journal owns receipt-table bounds separately.</summary>
    internal void ValidateJournalAggregate(KnowledgeState state) => ValidateState(state);

    /// <summary>Validates the profile and private paths before the migration caller opens the shared lease.</summary>
    internal string PrepareMigrationLease(string profile)
    {
        var path = DocumentPath(profile);
        PrepareDirectory();
        return path;
    }

    /// <summary>Opens the profile document after rechecking paths under the namespace lease.</summary>
    internal FileStream? OpenMigrationDocument(string path)
    {
        ValidatePaths(path);
        return OpenDocument(path);
    }

    /// <summary>Internal migration access only; caller must hold the same namespace lease before reading or fencing.</summary>
    internal Task<KnowledgeState> ReadForMigrationAsync(string path, CancellationToken token)
    {
        ValidatePaths(path);
        return ReadDocumentAsync(path, token);
    }

    /// <summary>Checks partition capacity under the namespace lease before importing any receipts.</summary>
    internal void CheckMigrationTarget(string path, bool hasDocument, CancellationToken token, int reserved)
    {
        ValidatePaths(path);
        if (hasDocument) return;
        if (!_taskWorking)
        {
            EnsureProfileCapacity(path, reserved);
            return;
        }

        if (ListTaskDocuments(token).Count + reserved >= _options.MaximumRetainedTaskProfiles)
            throw new InvalidOperationException("knowledge_capacity_exceeded");
    }

    /// <summary>Preserves the exact legacy bytes before atomically publishing a schema fence that old writers reject.</summary>
    internal void FenceForJournal(string path, long version, bool hadDocument, CancellationToken token)
    {
        ValidatePaths(path);
        var backup = path + ".v1-backup";
        RejectLink(backup);
        var temporary = backup + ".tmp";
        RejectLink(temporary);
        try
        {
            using var legacy = OpenDocument(path);
            if ((legacy is not null) != hadDocument)
                throw new IOException("Knowledge document changed during migration.");
            if (File.Exists(temporary)) File.Delete(temporary);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, options))
            {
                if (legacy is null) System.Text.Json.JsonSerializer.Serialize(file, new KnowledgeState());
                else legacy.CopyTo(file);
                file.Flush(true);
            }
            File.Move(temporary, backup, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        Publish(path, new() { SchemaVersion = 2, Version = version }, token);
    }

    /// <summary>Restores the preserved generation only when the journal caller has proved that no post-migration write exists.</summary>
    internal void RestoreBeforeJournalWrites(string path, CancellationToken token)
    {
        ValidatePaths(path);
        var backup = path + ".v1-backup";
        RejectLink(backup);
        RejectLink(path + ".rollback.tmp");
        token.ThrowIfCancellationRequested();
        File.Copy(backup, path + ".rollback.tmp", true);
        try { File.Move(path + ".rollback.tmp", path, true); }
        finally { if (File.Exists(path + ".rollback.tmp")) File.Delete(path + ".rollback.tmp"); }
    }
}
