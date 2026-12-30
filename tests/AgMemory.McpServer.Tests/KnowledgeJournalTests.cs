using AgMemory.Contracts;
using AgMemory.Core;
using AgMemory.Storage.LanceDb;
using Xunit;

namespace AgMemory.McpServer.Tests;

/// <summary>Real SQLite migration and replay tests use disposable roots; no installed memory is opened.</summary>
public sealed class KnowledgeJournalTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "agmemory-knowledge-journal-" + Guid.NewGuid().ToString("N"));
    private const string Profile = "isolated-journal-profile";

    /// <summary>More than4096 mutations survive restart; late identical and conflicting requests preserve exactly-once history.</summary>
    [Fact]
    public async Task MigratedLedgerRetainsLateReplayBeyondLegacyLimit()
    {
        var legacy = new KnowledgeService(new KnowledgeFileStore(_path), Profile);
        await legacy.RecordOccurrenceAsync(new("event", "family", "Fixture symptom", "test", ProblemOccurrenceStatus.Open, DateTimeOffset.UtcNow), "original_event");
        var journal = new KnowledgeJournalStore(_path);
        await journal.MigrateAsync(Profile);
        var service = new KnowledgeService(journal, Profile);
        for (var revision = 0; revision < 4100; revision++)
        {
            var result = await service.SetWorkingSetAsync(new(revision + 1, "Goal " + revision, [], [], [], "Continue", DateTimeOffset.UtcNow.AddHours(1)), revision, "working_" + revision);
            Assert.Equal(revision + 1, result.Revision);
        }
        var reopenedStore = new KnowledgeJournalStore(_path);
        var reopened = new KnowledgeService(reopenedStore, Profile);
        var replay = await reopened.SetWorkingSetAsync(new(1, "Goal 0", [], [], [], "Continue", DateTimeOffset.UtcNow.AddHours(1)), 0, "working_0");
        Assert.Equal("replayed", replay.Outcome);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.SetWorkingSetAsync(new(1, "Changed goal", [], [], [], "Continue", DateTimeOffset.UtcNow.AddHours(1)), 0, "working_0"));
        var state = await reopened.GetAsync();
        Assert.Equal(4100, state.WorkingSet!.Revision);
        Assert.Single(state.Occurrences);
        Assert.Empty(state.Requests);
        Assert.Equal(4101, await reopenedStore.CountRequestsAsync(Profile, default));
        Assert.NotNull(await reopenedStore.ReadRequestAsync(Profile, "original_event", default));
        // An old process reading the same profile must fail, rather than erase the journal or reapply a late key.
        await Assert.ThrowsAsync<InvalidDataException>(() => legacy.GetAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => journal.RollbackBeforeWritesAsync(Profile));
    }

    /// <summary>Exact legacy bytes and receipts can be restored before the first new write; repeat migration preserves subsequent legacy work.</summary>
    [Fact]
    public async Task RollbackAndRepeatMigrationPreserveLegacyGeneration()
    {
        var legacyStore = new KnowledgeFileStore(_path);
        var legacy = new KnowledgeService(legacyStore, Profile);
        await legacy.SetWorkingSetAsync(new(1, "Legacy goal", [], [], [], "Continue", DateTimeOffset.UtcNow.AddHours(1)), 0, "first");
        var before = await legacy.GetAsync();
        var journal = new KnowledgeJournalStore(_path);
        await journal.MigrateAsync(Profile);
        await journal.MigrateAsync(Profile);
        Assert.Equal(1, await journal.CountRequestsAsync(Profile, default));
        await journal.RollbackBeforeWritesAsync(Profile);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(before), System.Text.Json.JsonSerializer.Serialize(await legacy.GetAsync()));
        await legacy.SetWorkingSetAsync(new(2, "Updated legacy", [], [], [], "Continue", DateTimeOffset.UtcNow.AddHours(1)), 1, "second");
        await journal.MigrateAsync(Profile);
        await journal.RollbackBeforeWritesAsync(Profile);
        Assert.Equal(2, (await legacy.GetAsync()).WorkingSet!.Revision);
        Assert.Equal(2, (await legacy.GetAsync()).Requests.Count);
    }

    /// <summary>Separate instances serialize CAS and duplicate receipts through the existing cross-process namespace lease.</summary>
    [Fact]
    public async Task ConcurrentWritersAndCancelledMutationDoNotLoseOrDuplicateState()
    {
        var journal = new KnowledgeJournalStore(_path);
        await journal.MigrateAsync(Profile);
        var first = new KnowledgeService(journal, Profile);
        var second = new KnowledgeService(new KnowledgeJournalStore(_path), Profile);
        var when = DateTimeOffset.UtcNow;
        var attempts = await Task.WhenAll(first.RecordOccurrenceAsync(new("one", "family", "One symptom", "test", ProblemOccurrenceStatus.Open, when), "write_one"),
            second.RecordOccurrenceAsync(new("two", "family", "Two symptom", "test", ProblemOccurrenceStatus.Open, when), "write_two"));
        Assert.Equal(2, attempts.Length);
        Assert.Equal(2, (await first.GetAsync()).Occurrences.Count);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.RecordOccurrenceAsync(new("cancelled", "family", "Cancelled symptom", "test", ProblemOccurrenceStatus.Open, when), "cancelled", cancelled.Token));
        Assert.Equal(2, await journal.CountRequestsAsync(Profile, default));
    }

    /// <summary>Migration on first access preserves wire fingerprints, content, and exact legacy backup bytes.</summary>
    [Fact]
    public async Task FirstAccessImportsLegacyAndReplaysOldUnicodeFingerprint()
    {
        var legacy = new KnowledgeFileStore(_path);
        var state = new KnowledgeState { Version = 1 };
        const string goal = "Сохранить «старый» результат";
        var working = new KnowledgeWorkingSet(1, goal, ["Факт"], [], [], "Next", DateTimeOffset.UtcNow.AddHours(1));
        var operation = "working_set";
        var payload = new { working.Goal, working.Facts, working.Assumptions, working.Questions, working.NextAction, expectedRevision = 0L };
        var oldJson = System.Text.Json.JsonSerializer.Serialize(new { operation, payload }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(oldJson)));
        state.WorkingSet = working;
        state.Requests.Add("legacy_unicode", new("legacy_unicode", fingerprint, operation, "working", 1, DateTimeOffset.UtcNow));
        Assert.True(await legacy.CompareExchangeAsync(Profile, 0, state, default));
        var directory = Path.Combine(_path, ".agmemory-knowledge");
        var document = Assert.Single(Directory.GetFiles(directory, "*.json"));
        var bytes = File.ReadAllBytes(document);
        var journal = new KnowledgeJournalStore(_path);

        Assert.Null(await journal.ReadStatusAsync(Profile));
        Assert.Equal(bytes, File.ReadAllBytes(document));
        var service = new KnowledgeService(journal, Profile);
        Assert.Equal(goal, (await service.GetAsync()).WorkingSet!.Goal);
        Assert.Equal("replayed", (await service.SetWorkingSetAsync(working, 0, "legacy_unicode")).Outcome);
        Assert.Equal(bytes, File.ReadAllBytes(document + ".v1-backup"));
        Assert.Equal(1, (await journal.ReadStatusAsync(Profile))!.ProfileReceipts);
    }

    /// <summary>A missing fence with committed journal writes is corruption, so neither reads nor retries recreate it.</summary>
    [Fact]
    public async Task MissingFenceCannotHideOrDiscardCommittedChanges()
    {
        var journal = new KnowledgeJournalStore(_path);
        var service = new KnowledgeService(journal, Profile);
        await service.SetWorkingSetAsync(new(1, "Saved goal", [], [], [], "Next", DateTimeOffset.UtcNow.AddHours(1)), 0, "saved");
        var directory = Path.Combine(_path, ".agmemory-knowledge");
        var fence = Assert.Single(Directory.GetFiles(directory, "*.json"));
        var bytes = File.ReadAllBytes(fence);
        File.Delete(fence);

        await Assert.ThrowsAsync<InvalidDataException>(() => service.GetAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => journal.MigrateAsync(Profile));
        Assert.False(File.Exists(fence));
        await File.WriteAllBytesAsync(fence, bytes);
        Assert.Equal("Saved goal", (await service.GetAsync()).WorkingSet!.Goal);
        Assert.NotNull(await journal.ReadRequestAsync(Profile, "saved", default));
    }

    /// <summary>Unreadable v1 state fails closed and preserves the original file without creating an empty journal.</summary>
    [Fact]
    public async Task AccessDeniedDoesNotReplaceLegacyDocument()
    {
        if (!(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())) return;
        var legacy = new KnowledgeFileStore(_path);
        Assert.True(await legacy.CompareExchangeAsync(Profile, 0, new() { Version = 1 }, default));
        var directory = Path.Combine(_path, ".agmemory-knowledge");
        var document = Assert.Single(Directory.GetFiles(directory, "*.json"));
        var before = File.ReadAllBytes(document);
        var mode = File.GetUnixFileMode(document);
        File.SetUnixFileMode(document, UnixFileMode.UserWrite);
        try
        {
            var journal = new KnowledgeJournalStore(_path);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => journal.MigrateAsync(Profile));
            Assert.False(File.Exists(document + ".v1-backup"));
            Assert.Empty(Directory.GetFiles(directory, "*.sqlite"));
        }
        finally { File.SetUnixFileMode(document, mode); }
        Assert.Equal(before, File.ReadAllBytes(document));
    }

    /// <summary>Missing task labels stay at revision zero and consume no persisted partition or receipt capacity.</summary>
    [Fact]
    public async Task UnseenTaskReadDoesNotCreateJournalProfile()
    {
        var journal = new KnowledgeJournalStore(_path, taskWorking: true);
        Assert.Equal(0, (await journal.ReadAsync(Profile, default)).Version);
        Assert.Null(await journal.ReadRequestAsync(Profile, "absent", default));
        Assert.Empty(Directory.GetFiles(Path.Combine(_path, ".agmemory-working"), "*.json"));
        Assert.Empty(Directory.GetFiles(Path.Combine(_path, ".agmemory-working"), "*.sqlite"));
    }

    /// <summary>A rejected first write leaves retained capacity and the rejected profile absent.</summary>
    [Fact]
    public async Task RejectedFirstWriteDoesNotAllocateRetainedTask()
    {
        var store = new KnowledgeJournalStore(_path, true, null, maximumRequests: 1);
        var accepted = new KnowledgeService(store, Profile);
        await accepted.SetWorkingSetAsync(WorkingSet("Accepted"), 0, "accepted");
        var rejected = new KnowledgeService(store, "rejected");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rejected.SetWorkingSetAsync(WorkingSet("Rejected"), 0, "rejected"));

        Assert.Equal("knowledge_capacity_exceeded", error.Message);
        Assert.Null(await store.ReadStatusAsync("rejected"));
        Assert.Equal(0, (await rejected.GetAsync()).Version);
        var capacity = await store.ReadTaskWorkingCapacityAsync();
        Assert.Equal(1, capacity.Retained);
        Assert.Equal(1, capacity.Active);
    }

    /// <summary>Cancellation immediately before the first commit leaves no slot and permits a later retry.</summary>
    [Fact]
    public async Task CancelledFirstWriteDoesNotAllocateRetainedTask()
    {
        using var cancelled = new CancellationTokenSource();
        var store = new KnowledgeJournalStore(_path, true, stage =>
        {
            if (stage == "mutation_before_commit") cancelled.Cancel();
        });
        var original = WorkingSet("Retry");
        var operation = new KnowledgeService(store, Profile);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            operation.SetWorkingSetAsync(original, 0, "first", cancelled.Token));

        Assert.Null(await store.ReadStatusAsync(Profile));
        Assert.Equal(0, (await store.ReadTaskWorkingCapacityAsync()).Retained);
        var reopened = new KnowledgeJournalStore(_path, taskWorking: true);
        var retry = await new KnowledgeService(reopened, Profile).SetWorkingSetAsync(original, 0, "first");
        Assert.Equal(1, retry.Revision);
        Assert.Equal(1, (await reopened.ReadTaskWorkingCapacityAsync()).Retained);
    }

    /// <summary>Both sides of fence publication recover a durable first write and replay its receipt exactly once.</summary>
    [Theory]
    [InlineData("mutation_committed")]
    [InlineData("activation_fence_published")]
    public async Task CommittedFirstWriteRecoversAfterActivationInterrupted(string checkpoint)
    {
        var store = new KnowledgeJournalStore(_path, true, stage =>
        {
            if (stage == checkpoint) throw new IOException("Simulated interruption.");
        });
        var first = WorkingSet("Committed");
        await Assert.ThrowsAsync<IOException>(() =>
            new KnowledgeService(store, Profile).SetWorkingSetAsync(first, 0, "first"));

        var reopened = new KnowledgeJournalStore(_path, taskWorking: true);
        var capacity = await reopened.ReadTaskWorkingCapacityAsync();
        Assert.Equal(1, capacity.Retained);
        Assert.Equal(1, capacity.Active);
        var service = new KnowledgeService(reopened, Profile);
        Assert.Equal("replayed", (await service.SetWorkingSetAsync(first, 0, "first")).Outcome);
        Assert.Equal(1, (await service.GetAsync()).Version);
        Assert.Equal(1, (await reopened.ReadStatusAsync(Profile))!.ProfileReceipts);
    }

    /// <summary>An unfenced committed task counts toward the active limit and cannot be displaced by a new request.</summary>
    [Fact]
    public async Task PendingActivationStillOccupiesAnActiveSlot()
    {
        var legacy = KnowledgeFileStore.ForTaskWorking(_path);
        for (var i = 0; i < 127; i++)
        {
            var task = new KnowledgeState { Version = 1, WorkingSet = WorkingSet("Existing") };
            Assert.True(await legacy.CompareExchangeAsync($"existing-{i}", 0, task, default));
        }
        var interrupted = new KnowledgeJournalStore(_path, true, stage =>
        {
            if (stage == "mutation_committed") throw new IOException("Simulated interruption.");
        });
        await Assert.ThrowsAsync<IOException>(() =>
            new KnowledgeService(interrupted, Profile).SetWorkingSetAsync(WorkingSet("Committed"), 0, "first"));

        var reopened = new KnowledgeJournalStore(_path, taskWorking: true);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new KnowledgeService(reopened, "extra").SetWorkingSetAsync(WorkingSet("Extra"), 0, "extra"));
        Assert.Equal("knowledge_capacity_exceeded", error.Message);
        var capacity = await reopened.ReadTaskWorkingCapacityAsync();
        Assert.Equal(128, capacity.Active);
        Assert.Equal(128, capacity.Retained);
        Assert.Null(await reopened.ReadStatusAsync("extra"));
    }

    /// <summary>A database file left before schema commit contributes no tasks to the legacy capacity reading.</summary>
    [Fact]
    public async Task CapacityIgnoresEmptyDatabaseDuringFirstInitialization()
    {
        var legacy = KnowledgeFileStore.ForTaskWorking(_path);
        Assert.True(await legacy.CompareExchangeAsync(Profile, 0,
            new() { Version = 1, WorkingSet = WorkingSet("Legacy") }, default));
        var database = Path.Combine(_path, ".agmemory-working", "knowledge-v2.sqlite");
        await File.WriteAllBytesAsync(database, []);
        var journal = new KnowledgeJournalStore(_path, taskWorking: true);

        Assert.Equal(await legacy.ReadTaskWorkingCapacityAsync(), await journal.ReadTaskWorkingCapacityAsync());
        Assert.Equal(0, new FileInfo(database).Length);
        Assert.Equal(1, (await journal.ReadAsync(Profile, default)).Version);
    }

    /// <summary>An empty replacement database with an activated task fence reports damage rather than zero usage.</summary>
    [Fact]
    public async Task CapacityDoesNotMaskAnEmptyDatabaseBehindAnExistingFence()
    {
        var journal = new KnowledgeJournalStore(_path, taskWorking: true);
        await new KnowledgeService(journal, Profile).SetWorkingSetAsync(WorkingSet("Committed"), 0, "first");
        var database = Path.Combine(_path, ".agmemory-working", "knowledge-v2.sqlite");
        await File.WriteAllBytesAsync(database, []);

        await Assert.ThrowsAsync<InvalidDataException>(() => journal.ReadTaskWorkingCapacityAsync());
        await Assert.ThrowsAsync<InvalidDataException>(() => journal.ReadAsync(Profile, default));
    }

    /// <summary>A first write can replace the empty preparation left by interrupted explicit migration.</summary>
    [Fact]
    public async Task FirstWriteRecoversPreparedEmptyProfile()
    {
        var interrupted = new KnowledgeJournalStore(_path, true, stage =>
        {
            if (stage == "migration_import_committed") throw new IOException("Simulated interruption.");
        });
        await Assert.ThrowsAsync<IOException>(() => interrupted.MigrateAsync(Profile));

        var reopened = new KnowledgeJournalStore(_path, taskWorking: true);
        Assert.Equal(0, (await reopened.ReadTaskWorkingCapacityAsync()).Retained);
        var result = await new KnowledgeService(reopened, Profile).SetWorkingSetAsync(WorkingSet("First"), 0, "first");
        Assert.Equal(1, result.Revision);
        Assert.Equal(1, (await reopened.ReadStatusAsync(Profile))!.ProfileReceipts);
    }

    /// <summary>A competing v1 write cannot overwrite or be overwritten by a durable first journal transaction.</summary>
    [Fact]
    public async Task PendingActivationRejectsACompetingLegacyProfile()
    {
        var interrupted = new KnowledgeJournalStore(_path, true, stage =>
        {
            if (stage == "mutation_committed") throw new IOException("Simulated interruption.");
        });
        await Assert.ThrowsAsync<IOException>(() =>
            new KnowledgeService(interrupted, Profile).SetWorkingSetAsync(WorkingSet("Journal"), 0, "journal"));
        var legacy = new KnowledgeService(KnowledgeFileStore.ForTaskWorking(_path), Profile);
        // The v3 namespace marker stops an old writer before it can publish a competing task.
        await Assert.ThrowsAsync<InvalidDataException>(() => legacy.SetWorkingSetAsync(WorkingSet("Legacy"), 0, "legacy"));

        // Restoring an old file externally must still leave both generations intact.
        var restored = Path.Combine(_path, "restored");
        var source = new KnowledgeService(KnowledgeFileStore.ForTaskWorking(restored), Profile);
        await source.SetWorkingSetAsync(WorkingSet("Legacy"), 0, "legacy");
        var file = Assert.Single(Directory.GetFiles(Path.Combine(restored, ".agmemory-working"), "*.json"));
        File.Copy(file, Path.Combine(_path, ".agmemory-working", Path.GetFileName(file)));

        var reopened = new KnowledgeJournalStore(_path, taskWorking: true);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => reopened.ReadAsync(Profile, default));
        Assert.Contains("conflicts", error.Message, StringComparison.Ordinal);
        Assert.Equal("Legacy", (await legacy.GetAsync()).WorkingSet!.Goal);
        Assert.Equal(1, await reopened.CountNamespaceRequestsAsync("other", default));
    }

    /// <summary>Builds a valid active working set for the first-write scenarios.</summary>
    private static KnowledgeWorkingSet WorkingSet(string goal) =>
        new(1, goal, [], [], [], "Continue", DateTimeOffset.UtcNow.AddHours(1));

    public void Dispose() { if (Directory.Exists(_path)) Directory.Delete(_path, true); }

    /// <summary>Legacy documents with ambiguous receipt lookup keys fail migration before publishing a fence or renaming history.</summary>
    [Fact]
    public async Task MismatchedLegacyReceiptKeyCannotBeSilentlyRenamed()
    {
        var legacy = new KnowledgeFileStore(_path);
        var state = new KnowledgeState { Version = 1 };
        state.Requests.Add("original", new("different", "fingerprint", "fixture", "result", 1, DateTimeOffset.UtcNow));
        Assert.True(await legacy.CompareExchangeAsync(Profile, 0, state, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => new KnowledgeJournalStore(_path).MigrateAsync(Profile));
        Assert.Contains("original", (await legacy.ReadAsync(Profile, default)).Requests.Keys);
        Assert.DoesNotContain("different", (await legacy.ReadAsync(Profile, default)).Requests.Keys);
    }

    /// <summary>Namespace headroom uses every profile; profile counts remain separately available for diagnostics.</summary>
    [Fact]
    public async Task NamespaceCapacityIncludesOtherMigratedProfiles()
    {
        var store = new KnowledgeJournalStore(_path);
        foreach (var profile in new[] { Profile, "other-profile" })
        {
            await store.MigrateAsync(profile);
            var service = new KnowledgeService(store, profile);
            await service.SetWorkingSetAsync(new(1, "Goal", [], [], [], "Continue", DateTimeOffset.UtcNow.AddHours(1)), 0, "request");
        }
        Assert.Equal(1, await store.CountRequestsAsync(Profile, default));
        Assert.Equal(2, await store.CountNamespaceRequestsAsync(Profile, default));
    }

    /// <summary>Import obeys the same global quota as mutation; a rejected import keeps both ledger and authoritative legacy state unchanged.</summary>
    [Fact]
    public async Task MigrationCannotExceedNamespaceQuotaOrPublishPartialFence()
    {
        var journal = new KnowledgeJournalStore(_path, false, null, maximumRequests: 3);
        await journal.MigrateAsync("other");
        var other = new KnowledgeService(journal, "other");
        for (var revision = 0; revision < 2; revision++)
            await other.SetWorkingSetAsync(new(revision + 1, "Other", [], [], [], "Next", DateTimeOffset.UtcNow.AddHours(1)), revision, "other_" + revision);
        var legacy = new KnowledgeService(new KnowledgeFileStore(_path), Profile);
        for (var revision = 0; revision < 2; revision++)
            await legacy.SetWorkingSetAsync(new(revision + 1, "Legacy", [], [], [], "Next", DateTimeOffset.UtcNow.AddHours(1)), revision, "legacy_" + revision);
        var before = System.Text.Json.JsonSerializer.Serialize(await legacy.GetAsync());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => journal.MigrateAsync(Profile));
        Assert.Equal("knowledge_capacity_exceeded", error.Message);
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(await legacy.GetAsync()));
        Assert.Equal(2, await journal.CountNamespaceRequestsAsync("other", default));
        Assert.Equal(2, (await other.GetAsync()).WorkingSet!.Revision);
    }
}
