using AgMemory.Contracts;
using AgMemory.Core;
using AgMemory.Storage.LanceDb;
using Xunit;

namespace AgMemory.McpServer.Tests;

/// <summary>Task labels partition working summaries within the same configured authority; they do not authenticate callers.</summary>
public sealed class TaskWorkingTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "agmemory-task-working-" + Guid.NewGuid().ToString("N"));
    private LocalAgMemoryMcpConfiguration Configuration => LocalAgMemoryMcpConfiguration.Create(_path, "task-actor", "task-tenant");

    /// <summary>Interleaved task writers have independent CAS fences and replay receipts; old shared writers retain their original state.</summary>
    [Fact]
    public async Task IndependentTasksAndLegacySharedWorkingSurviveRestart()
    {
        await using (var first = new LocalAgMemoryMcpRuntime(Configuration))
        await using (var second = new LocalAgMemoryMcpRuntime(Configuration))
        {
            Assert.Null((await first.KnowledgeWorkingAsync("Legacy goal", [], [], [], "Continue legacy", 0, "legacy_one")).Error);
            Assert.Null((await first.TaskWorkingAsync("MEM-27", "Retrieval goal", ["Alias rules are bounded"], [], [], "Run pilot", 0, "task_one")).Error);
            Assert.Null((await second.TaskWorkingAsync("MEM-28", "Capacity goal", [], [], [], "Measure load", 0, "task_one")).Error);
            Assert.Equal("replayed", (await first.TaskWorkingAsync("MEM-27", "Retrieval goal", ["Alias rules are bounded"], [], [], "Run pilot", 0, "task_one")).Data!.Outcome);
            Assert.Equal("revision_conflict", (await second.TaskWorkingAsync("MEM-27", "Stale write", [], [], [], "Retry", 0, "task_two")).Error!.Code);
            Assert.Null((await second.TaskWorkingAsync("MEM-27", "Updated retrieval", [], [], [], "Check rank", 1, "task_two")).Error);
            Assert.Null((await first.KnowledgeWorkingAsync("Updated legacy", [], [], [], "Legacy next", 1, "legacy_two")).Error);
        }
        await using var reopened = new LocalAgMemoryMcpRuntime(Configuration);
        var retrieval = (await reopened.TaskContextAsync("MEM-27")).Data!;
        var capacity = (await reopened.TaskContextAsync("MEM-28")).Data!;
        Assert.Equal("Updated retrieval", retrieval.WorkingSet!.Goal);
        Assert.Equal(2, retrieval.WorkingSetRevision);
        Assert.Equal("MEM-27", retrieval.TaskKey);
        Assert.Equal("Capacity goal", capacity.WorkingSet!.Goal);
        Assert.Equal(1, capacity.WorkingSetRevision);
        Assert.Equal("Updated legacy", (await reopened.WorkingContextAsync("")).Data!.WorkingSet!.Goal);
        Assert.Null((await reopened.TaskContextAsync("MEM-29")).Data!.WorkingSet);
        Assert.Null((await reopened.TaskContextAsync("MEM-27", "unmatched", mode: "search")).Data!.WorkingSet);
        var resume = (await reopened.TaskResumeAsync("MEM-27")).Data!;
        Assert.Equal("active", resume.State);
        Assert.Equal("Check rank", resume.NextAction);
        Assert.Equal(2, resume.WorkingSetRevision);
        var missing = (await reopened.TaskResumeAsync("MEM-29")).Data!;
        Assert.Equal("missing", missing.State);
        Assert.Null(missing.NextAction);
    }

    /// <summary>An expired task hides content but retains its revision, so an old writer cannot recreate revision one.</summary>
    [Fact]
    public async Task ExpiryRetainsFenceAndForeignScopeDoesNotReadTask()
    {
        var config = Configuration;
        var profile = KnowledgeProfileIdentity.GetTaskWorking(_path, config.Actor, config.Scope, null, "MEM-28");
        var service = new KnowledgeService(KnowledgeFileStore.ForTaskWorking(_path), profile,
            () => DateTimeOffset.UtcNow.AddDays(-2));
        await service.SetWorkingSetAsync(new(1, "Expired goal", [], [], [], "Old next", DateTimeOffset.UtcNow.AddDays(-1)), 0, "expired");
        await using var runtime = new LocalAgMemoryMcpRuntime(config);
        var expired = (await runtime.TaskContextAsync("MEM-28")).Data!;
        Assert.Null(expired.WorkingSet);
        Assert.Equal(1, expired.WorkingSetRevision);
        var resume = (await runtime.TaskResumeAsync("MEM-28")).Data!;
        Assert.Equal("expired", resume.State);
        Assert.Equal(1, resume.WorkingSetRevision);
        Assert.Null(resume.Goal);
        Assert.Null(resume.NextAction);
        var replay = await runtime.TaskWorkingAsync("MEM-28", "Expired goal", [], [], [], "Old next", 0, "expired");
        Assert.Equal("replayed", replay.Data!.Outcome);
        Assert.Equal(1, replay.Data.Revision);
        Assert.Null((await runtime.TaskContextAsync("MEM-28")).Data!.WorkingSet);
        Assert.Equal("revision_conflict", (await runtime.TaskWorkingAsync("MEM-28", "Stale", [], [], [], "Next", 0, "stale")).Error!.Code);
        await using var foreign = new LocalAgMemoryMcpRuntime(config with { Scope = config.Scope with { WorkspaceId = new("foreign") } });
        Assert.Equal(0, (await foreign.TaskContextAsync("MEM-28")).Data!.WorkingSetRevision);
    }

    /// <summary>Invalid labels are rejected before key or state I/O, including a null label passed by a non-MCP caller.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("../other")]
    [InlineData("задача")]
    [InlineData(null)]
    public async Task InvalidTaskKeyCannotSelectLegacyOrCreateStorage(string? taskKey)
    {
        await using var runtime = new LocalAgMemoryMcpRuntime(Configuration);
        Assert.Equal("invalid_argument", (await runtime.TaskContextAsync(taskKey!)).Error!.Code);
        Assert.Equal("invalid_argument", (await runtime.TaskResumeAsync(taskKey!)).Error!.Code);
        Assert.False(Directory.Exists(_path));
    }

    /// <summary>Valid per-field inputs can exceed the complete JSON envelope. A rejected request leaves no revision or receipt.</summary>
    [Theory]
    [InlineData(true, 'x', 12)]
    [InlineData(true, 'я', 2)]
    [InlineData(true, '\\', 6)]
    [InlineData(false, 'я', 2)]
    public async Task OversizedWorkingUpdateRejectsBeforeWriting(bool task, char character, int linesPerList)
    {
        var lines = Enumerable.Repeat(new string(character, 1000), linesPerList).ToArray();
        await using var runtime = new LocalAgMemoryMcpRuntime(Configuration);
        var rejected = await WriteAsync(runtime, task, lines, 0, "attempt");
        Assert.Equal("required_context_exceeds_budget", rejected.Error!.Code);

        var empty = await ReadAsync(runtime, task);
        Assert.Null(empty.Error);
        Assert.Equal(0, empty.Data!.WorkingSetRevision);
        Assert.Null(empty.Data.WorkingSet);
        var accepted = await WriteAsync(runtime, task, ["A short fact"], 0, "attempt");
        Assert.Null(accepted.Error);
        Assert.Equal(1, (await ReadAsync(runtime, task)).Data!.WorkingSetRevision);
    }

    /// <summary>An oversized summary from an older writer still replays and can be replaced using the revision from search.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyOversizedStatePreservesReplayAndCanBeReplaced(bool task)
    {
        var configuration = Configuration;
        var store = task ? KnowledgeFileStore.ForTaskWorking(_path) : new KnowledgeFileStore(_path);
        var profile = task
            ? KnowledgeProfileIdentity.GetTaskWorking(_path, configuration.Actor, configuration.Scope, null, "budget-task")
            : KnowledgeProfileIdentity.GetKnowledge(_path, configuration.Actor, configuration.Scope, null);
        var lines = Enumerable.Repeat(new string('я', 1000), 2).ToArray();
        var legacy = new KnowledgeService(store, profile);
        await legacy.SetWorkingSetAsync(new(1, "Goal", lines, lines, lines, "Continue", DateTimeOffset.UtcNow.AddHours(1)), 0, "legacy");

        await using var runtime = new LocalAgMemoryMcpRuntime(configuration);
        Assert.Equal("required_context_exceeds_budget", (await ReadAsync(runtime, task)).Error!.Code);
        Assert.Equal("replayed", (await WriteAsync(runtime, task, lines, 0, "legacy")).Data!.Outcome);
        Assert.Equal("revision_conflict", (await WriteAsync(runtime, task, lines, 0, "stale")).Error!.Code);
        var search = await ReadAsync(runtime, task, "budget fixture", "search");
        Assert.Null(search.Error);
        Assert.Null(search.Data!.WorkingSet);
        Assert.Equal(1, search.Data.WorkingSetRevision);

        var replaced = await WriteAsync(runtime, task, ["A short fact"], search.Data.WorkingSetRevision, "replace");
        Assert.Null(replaced.Error);
        var recovered = await ReadAsync(runtime, task);
        Assert.Null(recovered.Error);
        Assert.Equal(2, recovered.Data!.WorkingSetRevision);
        Assert.Equal("A short fact", Assert.Single(recovered.Data.WorkingSet!.Facts));
    }

    /// <summary>The MCP runtime exposes task capacity rather than a generic retryable dependency error.</summary>
    [Fact]
    public async Task FullActiveTaskNamespaceReportsCapacity()
    {
        var store = KnowledgeFileStore.ForTaskWorking(_path);
        var expiry = DateTimeOffset.UtcNow.AddHours(1);
        for (var index = 0; index < 128; index++)
        {
            var occupied = new KnowledgeState { Version = 1, WorkingSet = new(1, "Occupied", [], [], [], "Continue", expiry) };
            Assert.True(await store.CompareExchangeAsync($"occupied-{index}", 0, occupied, default));
        }

        var journal = new KnowledgeJournalStore(_path, taskWorking: true);
        await journal.MigrateAsync("occupied-0");

        await using var runtime = new LocalAgMemoryMcpRuntime(Configuration);
        var rejected = await WriteAsync(runtime, true, ["A short fact"], 0, "attempt");
        Assert.Equal("capacity_exceeded", rejected.Error!.Code);
        Assert.False(rejected.Error.Retryable);
        Assert.Equal(0, (await ReadAsync(runtime, true)).Data!.WorkingSetRevision);
        var capacity = (await runtime.KnowledgeCapabilitiesAsync(includeUsage: true)).Data!.TaskWorkingCapacity!;
        Assert.Equal(128, capacity.Active);
        Assert.Equal(128, capacity.Retained);
        Assert.Equal(KnowledgeJournalStore.TaskRegistryLimit, capacity.MaximumRetained);
        Assert.Equal("wait_for_task_expiry", rejected.Error.Action);
        Assert.Equal(new CapacityFailure("active_tasks", "task_namespace", 128, 128), rejected.Error.Capacity);
    }

    /// <summary>Uses equivalent inputs for the shared and task-specific MCP write paths.</summary>
    private static Task<AgentResponse<KnowledgeMutationResult>> WriteAsync(
        LocalAgMemoryMcpRuntime runtime, bool task, string[] lines, long revision, string requestKey) =>
        task ? runtime.TaskWorkingAsync("budget-task", "Goal", lines, lines, lines, "Continue", revision, requestKey)
             : runtime.KnowledgeWorkingAsync("Goal", lines, lines, lines, "Continue", revision, requestKey);

    /// <summary>Requests the largest supported budget so failure proves that no working request can read the summary.</summary>
    private static Task<AgentResponse<KnowledgeContextView>> ReadAsync(
        LocalAgMemoryMcpRuntime runtime, bool task, string query = "", string mode = "working") =>
        task ? runtime.TaskContextAsync("budget-task", query, budget: 8192, mode: mode)
             : runtime.WorkingContextAsync(query, budget: 8192, mode: mode);

    public void Dispose() { if (Directory.Exists(_path)) Directory.Delete(_path, true); }
}
