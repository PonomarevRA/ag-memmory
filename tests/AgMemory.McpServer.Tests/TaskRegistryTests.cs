using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgMemory.Contracts;
using AgMemory.Core;
using AgMemory.Storage.LanceDb;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgMemory.McpServer.Tests;

/// <summary>Exercises the mixed v1/v2 L2 transition with synthetic files only.</summary>
public sealed class TaskRegistryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "agmemory-registry-" + Guid.NewGuid().ToString("N"));
    private string Folder => Path.Combine(_root, ".agmemory-working");
    private string Database => Path.Combine(Folder, "knowledge-v2.sqlite");
    private KnowledgeJournalStore Journal() => new(_root, taskWorking: true);
    private KnowledgeFileStore Legacy() => KnowledgeFileStore.ForTaskWorking(_root);
    private static KnowledgeWorkingSet Live(string goal) => new(1, goal, [], [], [], "Next", DateTimeOffset.UtcNow.AddHours(1));

    /// <summary>At 1,024 expired profiles, a new key is admitted without exposing old bodies or losing replay.</summary>
    [Fact]
    public async Task ExpiredMixedInventoryAllowsNewTaskAndExactLegacyReplay()
    {
        await SeedReplayAsync();
        SeedVersionTwo();
        for (var i = 2; i < 1024; i++) WriteDocument("old-" + i, Expired(i));

        Assert.Equal(1024, (await Journal().ReadTaskWorkingCapacityAsync()).Retained);
        Assert.Equal(2, (await Journal().ReadStatusAsync("v2"))!.Version);
        Assert.Equal(2, Scalar("PRAGMA user_version"));
        Assert.False(File.Exists(Path.Combine(Folder, ".task-registry-v3.json")));

        var added = await new KnowledgeService(Journal(), "new").SetWorkingSetAsync(Live("New task"), 0, "create");
        Assert.Equal(1, added.Revision);
        var reopened = Journal();
        var capacity = await reopened.ReadTaskWorkingCapacityAsync();
        Assert.Equal(1, capacity.Active);
        Assert.Equal(1025, capacity.Retained);
        Assert.Equal(1024, capacity.Expired);
        Assert.Equal(3, Scalar("PRAGMA user_version"));
        Assert.Equal(1024, Scalar("SELECT count(*) FROM task_archive"));
        Assert.Equal(1025, await reopened.CountNamespaceRequestsAsync("new", default));

        var v2 = await reopened.ReadAsync("v2", default);
        Assert.Equal(2, v2.Version);
        Assert.Equal(7, v2.WorkingSet!.Revision);
        Assert.Empty(v2.WorkingSet.Goal);
        Assert.Equal(7, (await reopened.ReadRequestAsync("v2", "old", default))!.ResultRevision);
        var resumed = await new KnowledgeService(reopened, "v2").SetWorkingSetAsync(Live("Resume"), 7, "resume");
        Assert.Equal(8, resumed.Revision);

        var v1 = new KnowledgeService(reopened, "v1");
        var replay = await v1.SetWorkingSetAsync(Live("Original"), 0, "first");
        Assert.Equal("replayed", replay.Outcome);
        Assert.Equal(1, replay.Revision);
        Assert.Empty((await v1.GetAsync()).WorkingSet!.Goal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => v1.SetWorkingSetAsync(Live("Conflict"), 0, "first"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => v1.SetWorkingSetAsync(Live("Stale"), 0, "other"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Legacy().ReadAsync("v1", default));
        await Assert.ThrowsAsync<InvalidDataException>(() => Legacy().CompareExchangeAsync("late-file", 0,
            new() { Version = 1, WorkingSet = Live("Bypass") }, default));
        Assert.Equal(2, (await reopened.ReadTaskWorkingCapacityAsync()).Active);
        Assert.Equal(1026, await reopened.CountNamespaceRequestsAsync("new", default));
    }

    /// <summary>
    /// The last active L2 slot and label 1,025 use independent journals, even for the same profile and request key.
    /// After reopening, both operations replay without consuming more slots or receipts.
    /// </summary>
    [Fact]
    public async Task LastActiveSlotAndFirstLabelBeyondOldLimitRemainIndependent()
    {
        await SeedFormerLimitsAsync();
        var before = await Journal().ReadTaskWorkingCapacityAsync();
        Assert.Equal(1024, before.Retained);
        Assert.Equal(127, before.Active);

        var current = new KnowledgeService(Journal(), "new");
        Assert.Equal("updated", (await current.SetWorkingSetAsync(Live("New"), 0, "shared")).Outcome);
        var old = new KnowledgeService(Journal(), "v1");
        var full = await Assert.ThrowsAsync<InvalidOperationException>(() => old.SetWorkingSetAsync(Live("Resume"), 1, "resume"));
        Assert.Equal("active", full.Data["capacity"]);
        var label = new KnowledgeMetadata("s1024", 3, KnowledgeClass.Procedure, FoundationStatus.None, "Fixture", null);
        var classification = new KnowledgeService(new KnowledgeJournalStore(_root), "new");
        Assert.Equal("updated", (await classification.SetMetadataAsync(label, 0, "shared")).Outcome);

        var reopened = new KnowledgeJournalStore(_root);
        var metadata = new KnowledgeService(reopened, "new");
        Assert.Equal("replayed", (await metadata.SetMetadataAsync(label, 0, "shared")).Outcome);
        Assert.Equal(label, Assert.Single((await reopened.ReadPageAsync("new", 1024, 1)).Metadata).Value);
        Assert.Equal(1025, (await metadata.GetAsync()).Metadata.Count);
        Assert.Equal(new KnowledgeJournalStatus(2, 1, 1), await reopened.ReadStatusAsync("new"));

        var tasks = Journal();
        var retry = new KnowledgeService(tasks, "new");
        Assert.Equal("replayed", (await retry.SetWorkingSetAsync(Live("New"), 0, "shared")).Outcome);
        Assert.Equal("replayed", (await old.SetWorkingSetAsync(Live("Original"), 0, "first")).Outcome);
        Assert.Equal(1, (await old.GetAsync()).WorkingSet!.Revision);
        Assert.Null(await tasks.ReadRequestAsync("v1", "resume", default));
        Assert.Equal(new KnowledgeJournalStatus(1, 1, 1025), await tasks.ReadStatusAsync("new"));
        var after = await tasks.ReadTaskWorkingCapacityAsync();
        Assert.Equal(128, after.Active);
        Assert.Equal(1025, after.Retained);
        Assert.Equal(1024 - 127, Scalar("SELECT count(*) FROM task_archive"));
    }

    /// <summary>
    /// An old document copied over an activated task fence cannot discard its history or restart revision one.
    /// A legitimate rollback invalidates the inventory first and is covered separately.
    /// </summary>
    /// <param name="rebuild">Trigger a legitimate rollback of an unrelated profile before recovery.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaleFileCannotResetAnImportedRevision(bool rebuild)
    {
        await SeedReplayAsync();
        await Journal().MigrateAsync("v1");
        if (rebuild)
        {
            await Journal().MigrateAsync("other");
            await Journal().RollbackBeforeWritesAsync("other");
        }
        var fence = File.ReadAllBytes(DocumentPath("v1"));
        WriteDocument("v1", new KnowledgeState());

        var stale = new KnowledgeService(Journal(), "v1");
        await Assert.ThrowsAsync<InvalidDataException>(() => stale.SetWorkingSetAsync(Live("Reset"), 0, "reset"));
        Assert.Equal(1, Scalar("SELECT revision FROM task_registry WHERE profile='v1'"));
        Assert.Equal(1, Scalar("SELECT count(*) FROM receipts WHERE profile='v1' AND key='first'"));
        Assert.Equal(0, Scalar("SELECT count(*) FROM receipts WHERE key='reset'"));

        File.WriteAllBytes(DocumentPath("v1"), fence);
        var recovered = new KnowledgeService(Journal(), "v1");
        Assert.Equal("replayed", (await recovered.SetWorkingSetAsync(Live("Original"), 0, "first")).Outcome);
        Assert.Equal(2, (await recovered.SetWorkingSetAsync(Live("Resume"), 1, "resume")).Revision);
        Assert.Equal(1, Scalar("SELECT count(*) FROM task_archive"));
    }

    /// <summary>
    /// A matching document version alone cannot prove continuity of the L2 revision or its exact replay keys.
    /// </summary>
    /// <param name="alterReceipt">Change a stored fingerprint instead of removing the working revision.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReimportRequiresBothWorkingRevisionAndOriginalReceipts(bool alterReceipt)
    {
        await SeedReplayAsync();
        var original = await Legacy().ReadAsync("v1", default);
        await Journal().MigrateAsync("v1");
        await Journal().RollbackBeforeWritesAsync("v1");
        if (alterReceipt)
            original.Requests["first"] = original.Requests["first"] with { Fingerprint = "changed" };
        else
            original.WorkingSet = null;
        WriteDocument("v1", original);

        await Assert.ThrowsAsync<InvalidDataException>(() => Journal().MigrateAsync("v1"));
        Assert.Equal(1, Scalar("SELECT revision FROM task_registry WHERE profile='v1'"));
        Assert.Equal(1, Scalar("SELECT count(*) FROM receipts WHERE key='first' AND json_extract(json,'$.Fingerprint')<>'changed'"));
        Assert.Equal(0, Scalar("SELECT ready FROM task_inventory"));
    }

    /// <summary>
    /// Reopening a rolled-back task cannot renew or edit an archived body under the same revision.
    /// The original backup must still resolve to the compact expired state with automatic sweeps disabled.
    /// </summary>
    /// <param name="change">Field changed in the v1 document, or null for the exact original file.</param>
    [Theory]
    [InlineData("goal")]
    [InlineData("expiry")]
    [InlineData(null)]
    public async Task ArchivedRevisionSurvivesRollbackWithoutReactivation(string? change)
    {
        await SeedReplayAsync();
        var store = Journal();
        await store.MigrateAsync("v1");
        await store.RollbackBeforeWritesAsync("v1");
        var backup = File.ReadAllBytes(DocumentPath("v1"));
        var reopened = new KnowledgeJournalStore(_root, true) { AutomaticMaintenance = false };
        if (change is not null)
        {
            var candidate = await Legacy().ReadAsync("v1", default);
            var body = candidate.WorkingSet!;
            candidate.WorkingSet = change == "goal"
                ? body with { Goal = "Replaced" }
                : body with { ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1) };
            WriteDocument("v1", candidate);
            await Assert.ThrowsAsync<InvalidDataException>(() => reopened.MigrateAsync("v1"));
            Assert.Equal(0, Scalar("SELECT ready FROM task_inventory"));
            File.WriteAllBytes(DocumentPath("v1"), backup);
        }

        var service = new KnowledgeService(reopened, "v1");
        var restored = (await service.GetAsync()).WorkingSet!;
        Assert.Equal(1, restored.Revision);
        Assert.Empty(restored.Goal);
        Assert.Equal(DateTimeOffset.MinValue, restored.ExpiresAtUtc);
        Assert.Equal(0, (await reopened.ReadTaskWorkingCapacityAsync()).Active);
        Assert.Equal(1, Scalar("SELECT archived FROM task_registry WHERE profile='v1'"));
        Assert.Equal(1, Scalar("SELECT count(*) FROM task_archive WHERE json_extract(working,'$.Goal')='Original'"));
        Assert.Equal("replayed", (await service.SetWorkingSetAsync(Live("Original"), 0, "first")).Outcome);
        Assert.Equal(2, (await service.SetWorkingSetAsync(Live("New"), 1, "next")).Revision);
    }

    /// <summary>
    /// A committed import without its file fence still permits an existing live v1 writer to advance.
    /// Recovery must keep the newer generation and both original receipts.
    /// </summary>
    [Fact]
    public async Task UnfencedLiveTaskCanAdvanceBeforeImportResumes()
    {
        var legacy = new KnowledgeService(Legacy(), "v1");
        await legacy.SetWorkingSetAsync(Live("First"), 0, "first");
        var interrupted = new KnowledgeJournalStore(_root, true, checkpoint =>
        {
            if (checkpoint == "task_import_committed") throw new IOException(checkpoint);
        });
        var fault = await Assert.ThrowsAsync<IOException>(() => interrupted.MigrateAsync("v1"));
        Assert.Equal("task_import_committed", fault.Message);
        Assert.Equal(2, (await legacy.SetWorkingSetAsync(Live("Second"), 1, "second")).Revision);

        var recovered = new KnowledgeService(Journal(), "v1");
        Assert.Equal("Second", (await recovered.GetAsync()).WorkingSet!.Goal);
        Assert.Equal("replayed", (await recovered.SetWorkingSetAsync(Live("First"), 0, "first")).Outcome);
        Assert.Equal("replayed", (await recovered.SetWorkingSetAsync(Live("Second"), 1, "second")).Outcome);
        Assert.Equal(new KnowledgeJournalStatus(2, 2, 2), await Journal().ReadStatusAsync("v1"));
    }

    /// <summary>
    /// A full receipt ledger permits rebuilding an existing empty task alongside a replayable expired task.
    /// Only publishing a new operation requires another receipt.
    /// </summary>
    /// <param name="rollback">The task restored to v1 before reopening the mixed inventory.</param>
    [Theory]
    [InlineData("empty")]
    [InlineData("v1")]
    public async Task FullReceiptLedgerStillAllowsMixedInventoryReplay(string rollback)
    {
        await SeedReplayAsync();
        var store = Journal();
        await store.MigrateAsync("empty");
        await store.RollbackBeforeWritesAsync(rollback);

        var limited = new KnowledgeJournalStore(_root, true, null, maximumRequests: 1);
        var old = new KnowledgeService(limited, "v1");
        var replay = await old.SetWorkingSetAsync(Live("Original"), 0, "first");
        Assert.Equal("replayed", replay.Outcome);
        Assert.Equal(1, replay.Revision);
        Assert.Empty((await old.GetAsync()).WorkingSet!.Goal);
        Assert.Equal(2, (await limited.ReadTaskWorkingCapacityAsync()).Retained);
        Assert.Equal(1, Scalar("SELECT count(*) FROM task_archive"));

        var empty = new KnowledgeService(limited, "empty");
        var rejection = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            empty.SetWorkingSetAsync(Live("New"), 0, "new"));
        Assert.Equal(KnowledgeResource.TaskRequests, Assert.IsType<KnowledgeQuotaException>(rejection.InnerException).Resource);
        Assert.Equal(new KnowledgeJournalStatus(0, 0, 1), await limited.ReadStatusAsync("empty"));
        Assert.Equal(new KnowledgeJournalStatus(1, 1, 1), await limited.ReadStatusAsync("v1"));

        var expanded = new KnowledgeService(Journal(), "empty");
        Assert.Equal(1, (await expanded.SetWorkingSetAsync(Live("New"), 0, "new")).Revision);
        Assert.Equal(new KnowledgeJournalStatus(1, 1, 2), await Journal().ReadStatusAsync("empty"));
    }

    /// <summary>A single durable winner survives interruptions during migration or a later resume.</summary>
    [Theory]
    [InlineData("indexes_before_activation")]
    [InlineData("task_import_committed")]
    [InlineData("task_fence_published")]
    [InlineData("mutation_before_commit")]
    [InlineData("mutation_committed")]
    public async Task RestartReconcilesEveryCommitBoundary(string checkpoint)
    {
        await SeedReplayAsync();
        var faulting = new KnowledgeJournalStore(_root, true, point =>
        {
            if (point == checkpoint) throw new IOException(point);
        });
        var attempt = new KnowledgeService(faulting, "v1");
        var fault = await Assert.ThrowsAsync<IOException>(() => attempt.SetWorkingSetAsync(Live("Recovered"), 1, "second"));
        Assert.Equal(checkpoint, fault.Message);
        var recovered = new KnowledgeService(Journal(), "v1");
        var retry = await recovered.SetWorkingSetAsync(Live("Recovered"), 1, "second");
        Assert.Equal(checkpoint == "mutation_committed" ? "replayed" : "updated", retry.Outcome);
        Assert.Equal(2, retry.Revision);
        Assert.Equal("Recovered", (await recovered.GetAsync()).WorkingSet!.Goal);
        Assert.Equal("replayed", (await recovered.SetWorkingSetAsync(Live("Original"), 0, "first")).Outcome);
        Assert.Equal(2, await Journal().CountRequestsAsync("v1", default));
        Assert.Equal(1, (await Journal().ReadTaskWorkingCapacityAsync()).Retained);
    }

    /// <summary>Under a one-slot limit, only committed writes and published migrations retain an identity.</summary>
    [Theory]
    [InlineData("migration_import_committed", true, false, false)]
    [InlineData("migration_fence_published", true, true, false)]
    [InlineData("mutation_before_commit", false, false, false)]
    [InlineData("mutation_committed", false, false, true)]
    [InlineData("activation_fence_published", false, true, true)]
    public async Task FirstWriteRetryReusesTheLastReservedSlot(string checkpoint, bool migration, bool fenced, bool committed)
    {
        var faulting = new KnowledgeJournalStore(_root, true, point =>
        {
            if (point == checkpoint) throw new IOException(point);
        }) { RegistryLimitOverride = 1 };
        var first = new KnowledgeService(faulting, "task");
        var working = Live("First");
        var failure = migration
            ? await Assert.ThrowsAsync<IOException>(() => faulting.MigrateAsync("task"))
            : await Assert.ThrowsAsync<IOException>(() => first.SetWorkingSetAsync(working, 0, "request"));
        Assert.Equal(checkpoint, failure.Message);

        var restarted = new KnowledgeJournalStore(_root, true) { RegistryLimitOverride = 1 };
        var reserved = committed || fenced;
        Assert.Equal(fenced, File.Exists(DocumentPath("task")));
        Assert.Equal(reserved ? 1 : 0, (await restarted.ReadTaskWorkingCapacityAsync()).Retained);
        Assert.Equal(committed ? 1 : 0, await restarted.CountNamespaceRequestsAsync("other", default));
        if (reserved)
        {
            var other = new KnowledgeService(restarted, "other");
            var rejection = await Assert.ThrowsAsync<InvalidOperationException>(() => other.SetWorkingSetAsync(working, 0, "request"));
            Assert.Equal("retained", rejection.Data["capacity"]);
            Assert.False(File.Exists(DocumentPath("other")));
        }

        var recovered = new KnowledgeService(restarted, "task");
        var retry = await recovered.SetWorkingSetAsync(working, 0, "request");
        Assert.Equal(committed ? "replayed" : "updated", retry.Outcome);
        Assert.Equal(1, retry.Revision);
        Assert.Equal("replayed", (await recovered.SetWorkingSetAsync(working, 0, "request")).Outcome);
        Assert.Equal(new KnowledgeJournalStatus(1, 1, 1), await restarted.ReadStatusAsync("task"));
        Assert.Equal(1, (await recovered.GetAsync()).WorkingSet!.Revision);
        var capacity = await restarted.ReadTaskWorkingCapacityAsync();
        Assert.Equal(1, capacity.Active);
        Assert.Equal(1, capacity.Retained);
    }

    /// <summary>Upgrading through another task must index an unfenced v2 commit without losing its receipt.</summary>
    [Fact]
    public async Task PendingVersionTwoActivationSurvivesAnUnrelatedUpgrade()
    {
        Directory.CreateDirectory(Folder);
        SeedVersionTwo();
        File.Delete(DocumentPath("v2"));
        using (var database = Open())
        using (var command = database.CreateCommand())
        {
            command.CommandText = "UPDATE states SET version=1,origin=-1,json=$json WHERE profile='v2'";
            command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(new KnowledgeState { Version = 1, WorkingSet = Live("Kept") }));
            command.ExecuteNonQuery();
        }

        var store = Journal();
        var before = await store.ReadTaskWorkingCapacityAsync();
        Assert.Equal(1, before.Active);
        Assert.Equal(1, before.Retained);
        Assert.False(File.Exists(DocumentPath("v2")));
        Assert.Equal(2, Scalar("PRAGMA user_version"));
        await new KnowledgeService(store, "new").SetWorkingSetAsync(Live("Other"), 0, "first");
        Assert.Equal(3, Scalar("PRAGMA user_version"));
        Assert.Equal(2, (await store.ReadTaskWorkingCapacityAsync()).Active);
        Assert.False(File.Exists(DocumentPath("v2")));
        var reopened = Journal();
        Assert.Equal("Kept", (await reopened.ReadAsync("v2", default)).WorkingSet!.Goal);
        Assert.True(File.Exists(DocumentPath("v2")));
        Assert.Equal(new KnowledgeJournalStatus(1, 1, 2), await reopened.ReadStatusAsync("v2"));
        Assert.Equal(0, Scalar("SELECT origin FROM states WHERE profile='v2'"));
    }

    /// <summary>Only one concurrent resume may advance a cold task's revision.</summary>
    [Fact]
    public async Task ConcurrentResumePreservesSingleWinnerAndColdReplay()
    {
        await SeedReplayAsync();
        await Journal().MigrateAsync("v1");
        var results = await Task.WhenAll(Task.Run(() => TryResumeAsync("first-writer")),
            Task.Run(() => TryResumeAsync("second-writer")));
        Assert.Single(results, accepted => accepted);
        Assert.Equal(2, (await Journal().ReadAsync("v1", default)).WorkingSet!.Revision);
        Assert.Equal(2, await Journal().CountRequestsAsync("v1", default));
        Assert.Equal(1, (await Journal().ReadTaskWorkingCapacityAsync()).Active);
    }

    /// <summary>Before post-import writes, rollback and reimport preserve the original generation and receipt.</summary>
    [Fact]
    public async Task RollbackRevalidatesInventoryAndMissingFenceFailsClosed()
    {
        await SeedReplayAsync();
        var file = DocumentPath("v1");
        var before = File.ReadAllBytes(file);
        await Journal().MigrateAsync("v1");
        await Journal().RollbackBeforeWritesAsync("v1");
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal(1, (await Journal().ReadTaskWorkingCapacityAsync()).Retained);
        Assert.Equal(1, (await Journal().ReadAsync("v1", default)).WorkingSet!.Revision);
        File.Delete(file);
        await Assert.ThrowsAsync<InvalidDataException>(() => Journal().ReadAsync("v1", default));
        Assert.False(File.Exists(file));
    }

    /// <summary>A full registry refuses a new identity and still permits a known revision to resume.</summary>
    [Fact]
    public async Task RegistryBudgetBlocksOnlyNewIdentitiesAndCanBeExpanded()
    {
        await SeedReplayAsync();
        var limited = new KnowledgeJournalStore(_root, true) { RegistryLimitOverride = 1 };
        await limited.MigrateAsync("v1");
        var second = new KnowledgeService(limited, "second");
        var rejection = await Assert.ThrowsAsync<InvalidOperationException>(
            () => second.SetWorkingSetAsync(Live("New"), 0, "fresh"));
        Assert.Equal("knowledge_capacity_exceeded", rejection.Message);
        Assert.Equal("retained", rejection.Data["capacity"]);
        Assert.Equal(0, (await second.GetAsync()).Version);
        Assert.False(File.Exists(DocumentPath("second")));
        Assert.Equal(1, (await limited.ReadTaskWorkingCapacityAsync()).Retained);
        Assert.Equal(1, await limited.CountNamespaceRequestsAsync("v1", default));
        await new KnowledgeService(limited, "v1").SetWorkingSetAsync(Live("Continue"), 1, "resume");
        await new KnowledgeService(Journal(), "second").SetWorkingSetAsync(Live("New"), 0, "fresh");
        Assert.Equal(2, (await Journal().ReadTaskWorkingCapacityAsync()).Active);
    }

    /// <summary>When the receipt namespace is full, a failed first write cannot strand a new revision fence.</summary>
    [Fact]
    public async Task ReceiptBudgetRejectsWithoutAllocatingAnEmptyProfile()
    {
        await SeedReplayAsync();
        var store = new KnowledgeJournalStore(_root, true, null, maximumRequests: 1);
        await store.MigrateAsync("v1");
        var newTask = new KnowledgeService(store, "second");
        await Assert.ThrowsAsync<InvalidOperationException>(() => newTask.SetWorkingSetAsync(Live("New"), 0, "fresh"));
        Assert.False(File.Exists(DocumentPath("second")));
        Assert.Equal(1, (await store.ReadTaskWorkingCapacityAsync()).Retained);
        Assert.Equal(1, await store.CountNamespaceRequestsAsync("v1", default));
    }

    /// <summary>Switching off opportunistic sweeps preserves capacity, exact replay and archived history on resume.</summary>
    [Fact]
    public async Task ResumeStillPreservesHistoryWithAutomaticSweepsOff()
    {
        await SeedReplayAsync();
        var store = new KnowledgeJournalStore(_root, true) { AutomaticMaintenance = false };
        await store.MigrateAsync("v1");
        Assert.Equal(0, Scalar("SELECT count(*) FROM task_archive"));
        Assert.Equal(0, (await store.ReadTaskWorkingCapacityAsync()).Active);
        var service = new KnowledgeService(store, "v1");
        Assert.Equal("replayed", (await service.SetWorkingSetAsync(Live("Original"), 0, "first")).Outcome);
        var fresh = await service.SetWorkingSetAsync(Live("Resume"), 1, "second");
        Assert.Equal(2, fresh.Revision);
        Assert.Equal(1, Scalar("SELECT count(*) FROM task_archive WHERE json_extract(working,'$.Goal')='Original'"));
        Assert.Equal("Resume", (await service.GetAsync()).WorkingSet!.Goal);
    }

    /// <summary>Missing fences in an old v2 directory must stop migration before a new task is admitted.</summary>
    [Fact]
    public async Task BrokenLegacyInventoryPreventsAdmission()
    {
        await SeedReplayAsync();
        SeedVersionTwo();
        File.Delete(DocumentPath("v2"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Journal().MigrateAsync("another"));
        Assert.False(File.Exists(DocumentPath("another")));
        Assert.Equal(1, (await Legacy().ReadAsync("v1", default)).Version);
    }

    /// <summary>A partial batch with a mix of published and pending fences resumes without duplicate receipts.</summary>
    [Fact]
    public async Task PendingBatchIsResumableAfterFirstFence()
    {
        await SeedReplayAsync();
        for (var index = 1; index < 70; index++) WriteDocument("seed-" + index, Expired(index));
        var faulting = new KnowledgeJournalStore(_root, true, point =>
        {
            if (point == "task_fence_published") throw new IOException("simulated");
        });
        await Assert.ThrowsAsync<IOException>(() => faulting.MigrateAsync("v1"));
        var restarted = Journal();
        Assert.Equal(70, (await restarted.ReadTaskWorkingCapacityAsync()).Retained);
        Assert.Equal(70, await restarted.CountNamespaceRequestsAsync("v1", default));
        Assert.Equal(70, Scalar("SELECT count(*) FROM task_archive"));
        Assert.Equal(69, (await restarted.ReadStatusAsync("seed-69"))!.Version);
        Assert.Equal(69, (await restarted.ReadRequestAsync("seed-69", "old", default))!.ResultRevision);
        Assert.Equal(70, Scalar("SELECT count(*) FROM task_registry WHERE archived=1"));
    }

    /// <summary>
    /// Builds 1,024 legacy labels and 1,024 mixed task files with one active slot remaining.
    /// </summary>
    private async Task SeedFormerLimitsAsync()
    {
        const int active = 127;
        await SeedReplayAsync();
        SeedVersionTwo();
        for (var i = 2; i < 1024 - active; i++) WriteDocument("old-" + i, Expired(i));
        for (var i = 0; i < active; i++) WriteDocument("live-" + i, Expired(1) with { WorkingSet = Live("Active") });

        var seed = new KnowledgeState { Version = 1 };
        for (var i = 0; i < 1024; i++)
        {
            var source = $"s{i:D4}";
            seed.Metadata.Add(source, new(source, 1, KnowledgeClass.Experience, FoundationStatus.None, "Fixture", null));
        }
        Assert.True(await new KnowledgeFileStore(_root).CompareExchangeAsync("new", 0, seed, default));
    }

    /// <summary>Allows only a real revision conflict to lose a concurrent compare-and-swap.</summary>
    private async Task<bool> TryResumeAsync(string key)
    {
        try
        {
            await new KnowledgeService(Journal(), "v1").SetWorkingSetAsync(Live(key), 1, key);
            return true;
        }
        catch (InvalidOperationException error) when (error.Message == "revision_conflict") { return false; }
    }

    /// <summary>Uses the real legacy service so the original fingerprint can be replayed with a new expiry.</summary>
    private async Task SeedReplayAsync()
    {
        var past = DateTimeOffset.UtcNow.AddDays(-2);
        var service = new KnowledgeService(Legacy(), "v1", () => past);
        await service.SetWorkingSetAsync(Live("Original") with { ExpiresAtUtc = past.AddHours(1) }, 0, "first");
    }

    /// <summary>Writes one genuine v2 layout where state and working revisions deliberately differ.</summary>
    private void SeedVersionTwo()
    {
        var state = Expired(7) with { Version = 2 };
        WriteDocument("v2", new() { SchemaVersion = 2, Version = 1 });
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE states(profile TEXT PRIMARY KEY,version INTEGER NOT NULL,origin INTEGER NOT NULL,json TEXT NOT NULL);
            CREATE TABLE receipts(profile TEXT NOT NULL,key TEXT NOT NULL,json TEXT NOT NULL,PRIMARY KEY(profile,key)) WITHOUT ROWID;
            INSERT INTO states VALUES('v2',2,1,$state);
            INSERT INTO receipts VALUES('v2','old',$receipt);
            PRAGMA user_version=2;
            """;
        command.Parameters.AddWithValue("$state", JsonSerializer.Serialize(state with { Requests = new() }));
        command.Parameters.AddWithValue("$receipt", JsonSerializer.Serialize(state.Requests["old"]));
        command.ExecuteNonQuery();
    }

    /// <summary>Generates independent synthetic fences without running legacy quadratic admission on the fixture.</summary>
    private static KnowledgeState Expired(long revision)
    {
        var last = DateTimeOffset.UtcNow.AddDays(-3);
        return new()
        {
            Version = revision,
            WorkingSet = new(revision, "Old " + revision, [], [], [], "Next", last),
            Requests = new() { ["old"] = new("old", "fixture", "working_set", "working", revision, last.AddHours(-1)) }
        };
    }

    private void WriteDocument(string profile, KnowledgeState state) =>
        File.WriteAllBytes(DocumentPath(profile), JsonSerializer.SerializeToUtf8Bytes(state));

    private string DocumentPath(string profile) =>
        Path.Combine(Folder, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(profile))) + ".json");

    /// <summary>Uses a disposable, non-pooled SQLite connection to inspect the fixture after each commit.</summary>
    private SqliteConnection Open()
    {
        var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        database.Open();
        return database;
    }

    /// <summary>Reads a scalar invariant directly from the isolated journal.</summary>
    private long Scalar(string sql)
    {
        using var database = Open();
        using var command = database.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    /// <summary>Removes only this test's synthetic storage root.</summary>
    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
