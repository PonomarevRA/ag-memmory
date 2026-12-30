using System.Text.Json;
using AgMemory.Contracts;
using AgMemory.Core;
using AgMemory.Storage.LanceDb;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgMemory.McpServer.Tests;

/// <summary>End-to-end domain tests on isolated, on-disk SQLite profiles.</summary>
public sealed class IndexedKnowledgeJournalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "agmemory-index-" + Guid.NewGuid().ToString("N"));
    private const string Profile = "profile-a";
    private static KnowledgeMetadata Label(string id) =>
        new(id, 1, KnowledgeClass.Experience, FoundationStatus.None, "test", null);

    /// <summary>First classification, metadata index and receipt have the same durability boundary.</summary>
    [Theory]
    [InlineData("mutation_before_commit", false)]
    [InlineData("mutation_committed", true)]
    [InlineData("activation_fence_published", true)]
    public async Task FirstLabelRecoversExactlyOnce(string checkpoint, bool committed)
    {
        var faulting = new KnowledgeJournalStore(_root, false, point =>
        {
            if (point == checkpoint) throw new IOException(point);
        });
        var first = new KnowledgeService(faulting, Profile);
        var error = await Assert.ThrowsAsync<IOException>(() => first.SetMetadataAsync(Label("s"), 0, "classify"));
        Assert.Equal(checkpoint, error.Message);
        Assert.Equal(committed ? 1 : 0, Scalar("SELECT count(*) FROM metadata"));
        Assert.Equal(committed ? 1 : 0, Scalar("SELECT n FROM receipt_total"));

        var reopened = new KnowledgeService(new KnowledgeJournalStore(_root), Profile);
        var retry = await reopened.SetMetadataAsync(Label("s"), 0, "classify");
        Assert.Equal(committed ? "replayed" : "updated", retry.Outcome);
        Assert.Single((await reopened.GetAsync()).Metadata);
        Assert.Equal(1, Scalar("SELECT n FROM receipt_total"));
        Assert.Equal(0, Scalar("SELECT origin FROM states"));
    }

    /// <summary>Interrupt replacement of genuine aggregate rows, then verify activation on retry across profiles.</summary>
    [Fact]
    public async Task UpgradeRollsBackAllTablesAndRetainsReceipts()
    {
        var journal = new KnowledgeJournalStore(_root);
        var api = new KnowledgeService(journal, Profile);
        await api.SetMetadataAsync(Label("source"), 0, "remembered");
        var presentation = await api.PresentAsync("source", 1, "task1", "show");
        await api.FeedbackAsync(presentation.Receipt, KnowledgeFeedbackKind.Helpful, 0, "vote");
        var other = new KnowledgeService(journal, "profile-b");
        await other.SetMetadataAsync(Label("source") with { SourceRevision = 2 }, 0, "remembered");
        var before = await api.GetAsync();
        var second = await other.GetAsync();
        RecreateVersionTwo(before, second);
        Assert.NotNull(journal.TryRunScheduledMaintenance(Profile));
        Assert.Equal(3, (await journal.ReadStatusAsync(Profile))!.ProfileReceipts);
        Assert.Equal(2, Scalar("PRAGMA user_version"));

        var interrupted = new KnowledgeJournalStore(_root, false, stage =>
        {
            if (stage == "indexes_before_activation") throw new IOException("abort");
        });
        await Assert.ThrowsAsync<IOException>(() => interrupted.ReadAsync(Profile, default));
        Assert.Equal(2, Scalar("PRAGMA user_version"));
        Assert.Equal(0, Scalar("SELECT count(*) FROM sqlite_master WHERE name='metadata'"));
        Assert.Equal(2, Scalar("SELECT count(*) FROM states WHERE json_extract(json,'$.Metadata.source') IS NOT NULL"));

        var after = await api.GetAsync();
        Assert.Equal(before.Version, after.Version);
        Assert.Equal(before.Metadata, after.Metadata);
        Assert.Equal(before.Presentations, after.Presentations);
        Assert.Equal(before.Feedback, after.Feedback);
        Assert.Equal(second.Metadata, (await other.GetAsync()).Metadata);
        Assert.Equal(3, Scalar("PRAGMA user_version"));
        Assert.Equal("replayed", (await api.SetMetadataAsync(Label("source"), 0, "remembered")).Outcome);
        Assert.Equal(presentation, await api.PresentAsync("source", 1, "task1", "show"));
        Assert.Equal("replayed", (await api.FeedbackAsync(presentation.Receipt, KnowledgeFeedbackKind.Helpful, 0, "vote")).Outcome);
        Assert.Equal(4, await journal.CountNamespaceRequestsAsync(Profile, default));
    }

    /// <summary>At the former cap, conflict and capacity failures cannot remove or modify existing classifications.</summary>
    [Fact]
    public async Task BeyondOldCapConflictsAndReceiptQuotaLeaveNoPartialMutation()
    {
        var store = new KnowledgeJournalStore(_root, false, null, 3);
        var seed = new KnowledgeState { Version = 1 };
        for (var i = 0; i < 1024; i++) seed.Metadata.Add($"s{i:D4}", Label($"s{i:D4}"));
        seed.Requests.Add("seed", new("seed", "test", "metadata", "s0000", 1, DateTimeOffset.UtcNow));
        Assert.True(await store.CompareExchangeAsync(Profile, 0, seed, default));
        var service = new KnowledgeService(store, Profile);
        var newer = Label("s1024") with { SourceRevision = 2 };
        await service.SetMetadataAsync(Label("s1024"), 0, "add");
        Assert.Equal("s1024", Assert.Single((await store.ReadPageAsync(Profile, 1024, 50)).Metadata).Key);
        await service.SetMetadataAsync(newer, 1, "change");
        Assert.Equal("replayed", (await service.SetMetadataAsync(Label("s1024"), 0, "add")).Outcome);
        var stale = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetMetadataAsync(newer, 1, "stale"));
        Assert.Equal("revision_conflict", stale.Message);
        var full = await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetMetadataAsync(Label("limit"), 0, "full"));
        Assert.Equal("knowledge_capacity_exceeded", full.Message);
        var snapshot = await service.GetAsync();
        Assert.Equal(1025, snapshot.Metadata.Count);
        Assert.Equal(2, snapshot.Metadata["s1024"].MetadataRevision);
        Assert.Equal(3, snapshot.Version);
        Assert.Equal(1, Scalar("SELECT count(*) FROM metadata_history"));
        Assert.Null(await store.ReadRequestAsync(Profile, "full", default));
    }

    /// <summary>Same-task retries do not imply repeated demand. A controlled cold pass preserves utility and access.</summary>
    [Fact]
    public async Task ExpiryChangesOnlyResidencyAndFeedbackStillChecksReceiptExpiry()
    {
        var now = DateTimeOffset.UtcNow.AddDays(-45);
        var store = new KnowledgeJournalStore(_root) { AutomaticMaintenance = false };
        var service = new KnowledgeService(store, Profile, () => now);
        await service.SetMetadataAsync(Label("s"), 0, "add");
        await service.SetMetadataAsync(Label("protected") with { Foundation = FoundationStatus.PendingReview }, 0, "protect");
        var first = await service.PresentAsync("s", 1, "one", "show1");
        await service.PresentAsync("s", 1, "one", "show2");
        const string generation = "SELECT generation FROM metadata WHERE source='s'";
        Assert.Equal(0, Scalar(generation));
        await service.PresentAsync("s", 1, "two", "show3");
        Assert.Equal(1, Scalar(generation));
        now = DateTimeOffset.UtcNow;
        Assert.Equal(1, (await store.MaintainAsync(Profile, now)).Archived);
        Assert.Equal(1, Scalar(generation));
        Assert.Equal(1, (await store.MaintainAsync(Profile, now, dryRun:false)).Archived);
        Assert.Equal(2, Scalar(generation));
        Assert.Equal(0, (await store.MaintainAsync(Profile, now)).Examined);
        var snapshot = await store.ReadProjectionAsync(Profile, ["s"]);
        Assert.Single(snapshot.Metadata);
        Assert.Equal(3, snapshot.Presentations.Count);
        var expired = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.FeedbackAsync(first.Receipt, KnowledgeFeedbackKind.Applied, 0, "late"));
        Assert.Equal("presentation_unavailable", expired.Message);
        store.AutomaticRehydration = false;
        await service.PresentAsync("s", 1, "three", "show4");
        Assert.Equal(2, Scalar(generation));
        store.AutomaticRehydration = true;
        var recent = await service.PresentAsync("s", 1, "four", "show5");
        await service.FeedbackAsync(recent.Receipt, KnowledgeFeedbackKind.Applied, 0, "valid");
        Assert.Equal(1, Scalar(generation));
        var stats = KnowledgeService.GetUtility(await service.GetAsync(), "s", 1, now);
        Assert.Equal(5, stats.Presented);
        Assert.Equal(2, stats.Presented30Days);
        Assert.Equal(1, stats.Applied1Day);
    }

    /// <summary>A newly submitted vote must still be eligible when the namespace lease becomes available.</summary>
    [Fact]
    public async Task ReceiptMayExpireWhileWaitingForTheLease()
    {
        var now = DateTimeOffset.UtcNow.AddDays(-1);
        var service = new KnowledgeService(new KnowledgeJournalStore(_root), Profile, () => now);
        var exposure = await service.PresentAsync("item", 1, "task", "present");
        now = exposure.ExpiresAtUtc.AddSeconds(-1);
        Task<KnowledgeMutationResult> blocked;
        var leasePath = Path.Combine(_root, ".agmemory-knowledge", ".knowledge.lock");
        using (File.Open(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            blocked = service.FeedbackAsync(exposure.Receipt, KnowledgeFeedbackKind.Helpful, 0, "vote");
            Assert.False(blocked.IsCompleted);
            now = exposure.ExpiresAtUtc.AddSeconds(1);
        }
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => blocked);
        Assert.Equal("presentation_unavailable", failure.Message);
        var state = await service.GetAsync();
        Assert.Empty(state.Feedback);
        Assert.Equal(1, state.Version);
        Assert.Equal(1, Scalar("SELECT n FROM receipt_total"));
    }

    /// <summary>Scale receipt pressure down to ten slots and check both thresholds and the idle backoff.</summary>
    [Theory]
    [InlineData(7, true, 60)]
    [InlineData(8, true, 15)]
    [InlineData(9, true, 5)]
    [InlineData(9, false, 120)]
    public async Task SchedulerReactsToPressureOnlyIfWorkIsProductive(int requests, bool due, int delay)
    {
        var store = new KnowledgeJournalStore(_root, false, null, 10) { AutomaticMaintenance = false };
        var now = DateTimeOffset.UtcNow;
        var service = new KnowledgeService(store, Profile, () => due ? now.AddDays(-40) : now);
        for (var i = 1; i < requests; i++)
            await service.SetMetadataAsync(Label("source" + i), 0, "seed" + i);
        store.AutomaticMaintenance = true;
        await service.SetMetadataAsync(Label("trigger"), 0, "commit");
        Assert.Equal(0, Scalar("SELECT count(*) FROM maintenance"));
        Assert.Equal(TimeSpan.FromSeconds(delay), store.TryRunScheduledMaintenance(Profile));
        Assert.Equal(delay, Scalar("SELECT pause FROM maintenance"));
        Assert.Equal(due ? 64 : 16, Scalar("SELECT batch FROM maintenance"));
        var archived = Scalar("SELECT archived FROM maintenance");
        Assert.Equal(archived, Scalar("SELECT count(*) FROM metadata WHERE generation=2"));
        if (due)
        {
            // The 20 ms time budget may end the first pass early under contention. Check every remaining row.
            Assert.InRange(archived, 1, requests);
            while (archived < requests)
            {
                var pass = await store.MaintainAsync(Profile, now, dryRun: false);
                Assert.InRange(pass.Archived, 1, requests - archived);
                archived += pass.Archived;
            }
            Assert.Equal(requests, Scalar("SELECT count(*) FROM metadata WHERE generation=2"));
        }
        else Assert.Equal(0, archived);

        // A second profile must not inherit the first profile's next due time.
        var other = new KnowledgeService(store, "profile-b", () => now);
        await other.SetMetadataAsync(Label("other"), 0, "commit");
        Assert.NotNull(store.TryRunScheduledMaintenance("profile-b"));
        Assert.Equal(2, Scalar("SELECT count(*) FROM maintenance"));
        Assert.Equal(requests + 1, await store.CountNamespaceRequestsAsync(Profile, default));
    }

    /// <summary>Pending classifications prevent rollback even before a receipt can be allocated.</summary>
    [Fact]
    public async Task CannotRollBackAPendingIntent()
    {
        var store = new KnowledgeJournalStore(_root);
        var digest = new string('a', 64);
        var intent = new KnowledgeMetadataIntent(Label("s"), 0);
        Assert.True(await store.DeferMetadataAsync(Profile, digest, new string('b', 64), "key", intent, default));
        var conflict = await Assert.ThrowsAsync<InvalidOperationException>(() => store.RollbackBeforeWritesAsync(Profile));
        Assert.Equal("journal_rollback_has_new_writes", conflict.Message);
        Assert.Equal(intent, (await store.ReadIntentAsync(Profile, digest, default)).Intent);
    }

    /// <summary>Build the v2 layout with the original aggregate JSON, journal fences and untouched replay ledger.</summary>
    private void RecreateVersionTwo(KnowledgeState first, KnowledgeState second)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            DROP TRIGGER count_insert; DROP TRIGGER count_delete; DROP TABLE receipt_total;
            DROP TABLE feedback; DROP TABLE presentations; DROP TABLE metadata; DROP TABLE metadata_history;
            DROP TABLE maintenance;
            UPDATE states SET json=CASE profile WHEN 'profile-a' THEN $a ELSE $b END;
            PRAGMA user_version=2;
            """;
        command.Parameters.AddWithValue("$a", JsonSerializer.Serialize(first));
        command.Parameters.AddWithValue("$b", JsonSerializer.Serialize(second));
        command.ExecuteNonQuery();
    }

    /// <summary>Observe committed state through a fresh independent connection.</summary>
    private long Scalar(string sql)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    /// <summary>Open the isolated fixture without retaining a pooled file handle across test steps.</summary>
    private SqliteConnection Open()
    {
        var path = Path.Combine(_root, ".agmemory-knowledge", "knowledge-v2.sqlite");
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive:true);
    }
}
