using AgMemory.Contracts;

namespace AgMemory.Storage.LanceDb;

public sealed partial class KnowledgeFileStore
{
    /// <summary>Counts current active slots and retained documents under the same cross-process lease as publication.</summary>
    private async Task EnsureTaskAdmissionAsync(string path, KnowledgeState current, KnowledgeState replacement,
        CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var exists = File.Exists(path);
        var admitsActive = replacement.WorkingSet?.ExpiresAtUtc > now && !(current.WorkingSet?.ExpiresAtUtc > now);
        if (exists && !admitsActive) return;
        var files = ListTaskDocuments(cancellationToken);
        if (!exists && files.Count >= _options.MaximumRetainedTaskProfiles)
            throw new InvalidOperationException("knowledge_capacity_exceeded");

        // Below the active cap the number of files is sufficient to establish a free slot.
        var candidateCount = files.Count - (exists ? 1 : 0);
        if (!admitsActive || candidateCount < _options.MaximumProfiles) return;
        var active = await CountActiveTaskProfilesAsync(files, path, now, _options.MaximumProfiles,
            cancellationToken).ConfigureAwait(false);
        if (active >= _options.MaximumProfiles) throw new InvalidOperationException("knowledge_capacity_exceeded");
    }

    /// <summary>Reports store-wide task slots and retained documents without revealing other tasks or their labels.</summary>
    public async Task<TaskWorkingCapacity> ReadTaskWorkingCapacityAsync(CancellationToken cancellationToken = default)
    {
        if (!_taskWorking) throw new InvalidOperationException("Task capacity requires the task working store.");
        cancellationToken.ThrowIfCancellationRequested();
        if (!PrepareExistingTaskNamespace())
            return new(0, 0, _options.MaximumProfiles, _options.MaximumRetainedTaskProfiles);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ValidatePaths(_directory);
            ProtectLease();
            var files = ListTaskDocuments(cancellationToken);
            var active = await CountActiveTaskProfilesAsync(files, null, _clock.GetUtcNow(), int.MaxValue,
                cancellationToken).ConfigureAwait(false);
            return new(active, files.Count, _options.MaximumProfiles, _options.MaximumRetainedTaskProfiles);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Prepares an existing task directory without allocating a namespace for a capacity read.</summary>
    internal bool PrepareExistingTaskNamespace()
    {
        RejectLink(_storagePath);
        RejectLink(_directory);
        try { _ = File.GetAttributes(_directory); }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        PrepareDirectory();
        return true;
    }

    /// <summary>Enumerates only bounded task documents. Unexpected paths fail closed before they can affect admission.</summary>
    internal List<string> ListTaskDocuments(CancellationToken cancellationToken)
    {
        var files = new List<string>();
        foreach (var path in Directory.EnumerateFiles(_directory, "*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (files.Count >= _options.MaximumRetainedTaskProfiles)
                throw new InvalidOperationException("knowledge_capacity_exceeded");
            RejectLink(path);
            var name = Path.GetFileNameWithoutExtension(path);
            if (name.Length != 64 || !name.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Unexpected task working document name.");
            files.Add(path);
        }
        return files;
    }

    /// <summary>Counts unexpired working sets at one instant and stops when admission is already blocked.</summary>
    private async Task<int> CountActiveTaskProfilesAsync(List<string> files, string? exclude, DateTimeOffset now,
        int stopAt, CancellationToken cancellationToken)
    {
        var active = 0;
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (file == exclude) continue;
            var state = await ReadDocumentAsync(file, cancellationToken).ConfigureAwait(false);
            if (state.WorkingSet?.ExpiresAtUtc > now && ++active >= stopAt) break;
        }
        return active;
    }
}

/// <summary>Counts active slots and all retained task documents in the configured store.</summary>
public sealed record TaskWorkingCapacity(int Active, int Retained, int MaximumActive, int MaximumRetained);
