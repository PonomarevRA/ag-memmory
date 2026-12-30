using System.Text.Json;
using AgMemory.Contracts;
using AgMemory.Storage.LanceDb;
using Xunit;
using Microsoft.Data.Sqlite;

namespace AgMemory.McpServer.Tests;

/// <summary>Exercises reduced quotas, restart recovery and ranked warm selection on disposable canonical records.</summary>
public sealed class KnowledgeDiagnosticsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "agmemory-mem67-" + Guid.NewGuid().ToString("N"));

    private LocalAgMemoryMcpConfiguration Config(string actor = "actor-a", string tenant = "tenant-a") =>
        LocalAgMemoryMcpConfiguration.Create(_path, actor, tenant, knowledgeTeamId: "fixture-team");

    /// <summary>Use an actual namespace quota with a smaller ceiling. No production-only error is simulated.</summary>
    private async Task<LocalAgMemoryMcpRuntime> FullNamespaceAsync()
    {
        var runtime = new LocalAgMemoryMcpRuntime(Config(), null, new KnowledgeJournalStore(_path, false, null, 1));
        Assert.Null((await runtime.KnowledgeOccurrenceAsync("fixture", "family", "fixture", "local", "Open", "first")).Error);
        return runtime;
    }

    /// <summary>The retry only commits metadata, even after restart, and never grants another actor the private locator.</summary>
    [Fact]
    public async Task DeferredMetadataRequiresOriginalAuthorityAndReplaysOnceWithoutRemember()
    {
        const string text = "Synthetic retained source with one durable revision.";
        const string key = "private_operation";
        await using (var full = await FullNamespaceAsync())
        {
            var receipt = await full.RememberAsync(text, "Outcome", .6, .8, null, true, default);
            Assert.Equal(1, receipt.Revision);
            var failed = await full.KnowledgeMetadataAsync(receipt.CitationRef!, "Experience", "local", key);
            Assert.Equal("capacity_exceeded", failed.Error!.Code);
            Assert.Equal("restore_capacity_then_memory_metadata_retry", failed.Error.Action);
            Assert.Equal(new CapacityFailure("requests", "knowledge_namespace", 1, 1, true), failed.Error.Capacity);
            Assert.DoesNotContain(key, JsonSerializer.Serialize(failed));
            Assert.Null(failed.Data);
            Assert.Equal("request_conflict", (await full.KnowledgeMetadataAsync(receipt.CitationRef!, "Procedure", "local", key)).Error!.Code);
            Assert.True((await full.KnowledgeMetadataRetryAsync(key)).Error!.Capacity!.Deferred);
            var usage = (await full.KnowledgeCapabilitiesAsync(true)).Data!.Usage!;
            Assert.Equal(1, usage.PendingClassifications);
            Assert.Equal(1, usage.NamespaceRequests);
            Assert.Equal(0, usage.StoredMetadata);
        }
        await using var otherActor = new LocalAgMemoryMcpRuntime(Config("actor-b"));
        await using var otherScope = new LocalAgMemoryMcpRuntime(Config(tenant: "tenant-b"));
        Assert.Equal("reference_unavailable", (await otherActor.KnowledgeMetadataRetryAsync(key)).Error!.Code);
        Assert.Equal("reference_unavailable", (await otherScope.KnowledgeMetadataRetryAsync(key)).Error!.Code);

        await using var restored = new LocalAgMemoryMcpRuntime(Config());
        var accepted = await restored.KnowledgeMetadataRetryAsync(key);
        Assert.Null(accepted.Error);
        Assert.Equal(1, accepted.Data!.Revision);
        Assert.Equal("replayed", (await restored.KnowledgeMetadataRetryAsync(key)).Data!.Outcome);
        var item = Assert.Single((await restored.WorkingContextAsync("retained", 8192, "search")).Data!.Items);
        Assert.Equal("L13", item.Level);
        Assert.Equal(1, item.Memory.Revision);
        var now = (await restored.KnowledgeCapabilitiesAsync(true)).Data!;
        Assert.Contains("memory_metadata_retry", now.Operations);
        Assert.DoesNotContain(now.Capacity!.Collections, row => row.Collection == "metadata");
        Assert.Equal(0, now.Usage!.PendingClassifications);
        Assert.Equal(1, now.Usage.CurrentClassified);
        Assert.Equal(2, now.Usage.NamespaceRequests);
        Assert.NotNull(now.Usage.LastClassificationUtc);
    }

    /// <summary>Changing or withdrawing L10 invalidates the stored operation. A new citation cannot transfer the old decision.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeferredMetadataDoesNotFollowCanonicalRevision(bool retract)
    {
        const string text = "Synthetic source removed after quota rejection.";
        await using (var full = await FullNamespaceAsync())
        {
            var receipt = await full.RememberAsync(text, "Outcome", .6, .8, null, true, default);
            var blocked = await full.KnowledgeMetadataAsync(receipt.CitationRef!, "Knowledge", "local", "later");
            Assert.True(blocked.Error!.Capacity!.Deferred);
            if (retract)
                Assert.Null((await full.AgentCorrectAsync(receipt.CitationRef!, 1, "withdraw", null, default)).Error);
            else
                Assert.Equal(2, (await full.RememberAsync(text, "Outcome", .7, .8, null, true, default)).Revision);
        }
        await using var restored = new LocalAgMemoryMcpRuntime(Config());
        Assert.Equal("reference_unavailable", (await restored.KnowledgeMetadataRetryAsync("later")).Error!.Code);
        Assert.Equal(0, (await restored.KnowledgeCapabilitiesAsync(true)).Data!.Usage!.StoredMetadata);
    }

    /// <summary>Only a successful new write by the original owner can consume one pending operation. Reads leave the queue alone.</summary>
    [Fact]
    public async Task NewClassificationResumesOnlyOneConfirmedIntentForItsOwner()
    {
        await using (var full = await FullNamespaceAsync())
        {
            for (var i = 0; i < 2; i++)
            {
                var saved = await full.RememberAsync($"Synthetic pending item {i}.", "Outcome", .6, .8, null, true, default);
                var error = (await full.KnowledgeMetadataAsync(saved.CitationRef!, "Procedure", "test", $"pending{i}")).Error;
                Assert.True(error!.Capacity!.Deferred);
            }
        }
        await using var teammate = new LocalAgMemoryMcpRuntime(Config("actor-b"));
        var other = await teammate.RememberAsync("Synthetic shared source.", "Outcome", .6, .8, null, true, default);
        Assert.Null((await teammate.KnowledgeMetadataAsync(other.CitationRef!, "Knowledge", "test", "other")).Error);

        await using var owner = new LocalAgMemoryMcpRuntime(Config());
        var observed = (await owner.KnowledgeCapabilitiesAsync(true)).Data!.Usage!;
        Assert.Equal(2, observed.PendingClassifications);
        Assert.NotNull(observed.LastDeferredUtc);
        Assert.Equal(1, observed.StoredMetadata);
        var fresh = await owner.RememberAsync("Synthetic new source.", "Outcome", .6, .8, null, true, default);
        Assert.Null((await owner.KnowledgeMetadataAsync(fresh.CitationRef!, "Knowledge", "test", "new")).Error);
        var after = (await owner.KnowledgeCapabilitiesAsync(true)).Data!.Usage!;
        Assert.Equal(1, after.PendingClassifications);
        Assert.Equal(0, after.AwaitingReview);
        Assert.Equal(3, after.StoredMetadata);
        var items = (await owner.WorkingContextAsync("pending", 8192, "search")).Data!.Items;
        Assert.Single(items, item => item.Level == "L12");
        Assert.Single(items, item => item.Level == "L10");
        Assert.Equal("replayed", (await owner.KnowledgeMetadataAsync(fresh.CitationRef!, "Knowledge", "test", "new")).Data!.Outcome);
        Assert.Equal(1, (await owner.KnowledgeCapabilitiesAsync(true)).Data!.Usage!.PendingClassifications);
    }

    /// <summary>Moving a canonical record to another scope blocks the old locator even if the numeric revision is unchanged.</summary>
    [Fact]
    public async Task MovingSourceToAnotherScopeBlocksAutomaticAndManualRecovery()
    {
        await using (var full = await FullNamespaceAsync())
        {
            var saved = await full.RememberAsync("Synthetic relocated item.", "Outcome", .6, .8, null, true, default);
            Assert.True((await full.KnowledgeMetadataAsync(saved.CitationRef!, "Procedure", "local", "moved")).Error!.Capacity!.Deferred);
        }
        await using (var store = new LanceDbMemoryStore(new(_path)))
        {
            var scope = Config().Scope;
            var target = scope with { ProjectId = new("another") };
            var scopes = new AuthorizedScopeSet([new(scope), new(target)]);
            var source = Assert.Single(await store.ListAsync(scopes, default));
            await using var writer = await store.BeginTransactionAsync(default);
            Assert.True((await writer.WriteRecordAsync(scopes, source with { Scope = target }, source.Version, default)).Applied);
            await writer.CommitAsync(default);
        }
        await using var owner = new LocalAgMemoryMcpRuntime(Config());
        var fresh = await owner.RememberAsync("Synthetic next classification.", "Outcome", .6, .8, null, true, default);
        Assert.Null((await owner.KnowledgeMetadataAsync(fresh.CitationRef!, "Experience", "test", "another")).Error);
        var usage = (await owner.KnowledgeCapabilitiesAsync(true)).Data!.Usage!;
        Assert.Equal(1, usage.AwaitingReview);
        Assert.Equal(1, usage.PendingClassifications);
        Assert.Equal(1, usage.StoredMetadata);
        Assert.Equal("reference_unavailable", (await owner.KnowledgeMetadataRetryAsync("moved")).Error!.Code);
    }

    /// <summary>An injected SQLITE_FULL before commit is visible and rolls back both metadata and receipt.</summary>
    [Fact]
    public async Task FullDeviceReportsAnExplicitFailureWithoutAFalsePendingReceipt()
    {
        var store = new KnowledgeJournalStore(_path, false, stage =>
        {
            if (stage == "mutation_before_commit") throw new SqliteException("private device detail", 13);
        });
        await using var runtime = new LocalAgMemoryMcpRuntime(Config(), null, store);
        var source = await runtime.RememberAsync("Synthetic disk-limit item.", "Outcome", .6, .8, null, true, default);
        var response = await runtime.KnowledgeMetadataAsync(source.CitationRef!, "Knowledge", "test", "no_space");
        Assert.Null(response.Data);
        Assert.Equal("capacity_exceeded", response.Error!.Code);
        Assert.Equal("database_or_device_full", response.Error.Capacity!.Reason);
        Assert.False(response.Error.Capacity.Deferred);
        Assert.DoesNotContain("private device detail", JsonSerializer.Serialize(response));
        var usage = (await runtime.KnowledgeCapabilitiesAsync(true)).Data!.Usage!;
        Assert.Equal(0, usage.PendingClassifications);
        Assert.Equal(0, usage.StoredMetadata);
        Assert.Equal(0, usage.NamespaceRequests);
    }

    /// <summary>The common error mapper must not mislabel temporary note limits as exhausted knowledge receipts.</summary>
    [Fact]
    public async Task TemporaryNotesKeepTheirIndependentQuota()
    {
        await using var runtime = new LocalAgMemoryMcpRuntime(Config());
        for (var i = 0; i < 64; i++)
            Assert.Null((await runtime.TemporaryNoteCreateAsync($"Note {i}", "fixture", $"note{i}", null, default)).Error);
        var error = (await runtime.TemporaryNoteCreateAsync("Next", "fixture", "overflow", null, default)).Error!;
        Assert.Equal("capacity_exceeded", error.Code);
        Assert.Equal(new CapacityFailure("active_notes", "temporary_notes", 64, 64), error.Capacity);
    }

    /// <summary>A useful source outside the first ten outranks more recent single-task presentations. Stale revisions are excluded.</summary>
    [Fact]
    public async Task EmptyWorkingRanksWholeValidPoolBeforeTakingTen()
    {
        await using var runtime = new LocalAgMemoryMcpRuntime(Config());
        const string selected = "Warm candidate number 10.";
        for (var i = 0; i < 12; i++)
        {
            var source = await runtime.RememberAsync($"Warm candidate number {i}.", "Outcome", .6, .8, null, true, default);
            var shown = await runtime.KnowledgePresentAsync(source.CitationRef!, "task", $"show{i}");
            Assert.Null(shown.Error);
            if (i == 10)
                Assert.Null((await runtime.KnowledgeFeedbackAsync(shown.Data!.ReceiptRef, "Applied", 0, "applied")).Error);
            if (i == 9)
                Assert.Null((await runtime.KnowledgePresentAsync(source.CitationRef!, "other", "show_again")).Error);
        }
        var items = (await runtime.WorkingContextAsync("", 8192)).Data!.Items;
        Assert.Equal(10, items.Count);
        Assert.Equal(selected, items[0].Memory.Content);
        Assert.Equal("Warm candidate number 9.", items[1].Memory.Content);
        Assert.Equal(2, (await runtime.RememberAsync(selected, "Outcome", .7, .8, null, true, default)).Revision);
        var current = (await runtime.WorkingContextAsync("", 8192)).Data!.Items;
        Assert.Equal(10, current.Count);
        Assert.DoesNotContain(current, item => item.Memory.Content == selected);
        var usage = (await runtime.KnowledgeCapabilitiesAsync(true)).Data!.Usage!;
        Assert.Equal(12, usage.StoredWarm);
        Assert.Equal(11, usage.CurrentWarm);
    }

    public void Dispose() { if (Directory.Exists(_path)) Directory.Delete(_path, true); }
}
