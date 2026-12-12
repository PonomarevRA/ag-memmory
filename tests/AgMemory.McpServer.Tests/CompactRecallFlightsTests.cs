using System.Text.Json;
using AgMemory.Contracts;
using AgMemory.Storage.LanceDb;
using Xunit;

namespace AgMemory.McpServer.Tests;

/// <summary>Holds the real storage lease to create deterministic overlap without sleeping between tool calls.</summary>
public sealed class CompactRecallFlightsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "compact-flights-" + Guid.NewGuid().ToString("N"));
    private LocalAgMemoryMcpConfiguration Config => LocalAgMemoryMcpConfiguration.Create(_path, "tester", "fixture", "alpha")
        with { UseProjectCompactRanking = true, UseQueryAliases = false };
    private MemorySearchEligibility Eligible => new(new([new ScopeSelector(Config.Scope)]), null, DateTimeOffset.UtcNow)
        { RequireStableRecallRevision = true };

    /// <summary>One read per runtime, with independent task envelopes, audit attempts and same-path scope separation.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task OverlappingCompactCallsShareOnlyProviderWork(bool index, bool forceFallback)
    {
        const int count = 16;
        var audit = new AuditCounter();
        var config = Config with { UseRecallIndex = index, UsageAudit = LocalMcpUsageAuditConfiguration.Create(true,
            Convert.ToBase64String(new byte[32])) };
        await using var runtime = new LocalAgMemoryMcpRuntime(config, audit);
        await using var other = new LocalAgMemoryMcpRuntime(config with { Scope = new(new("fixture"), new("other")) }, audit);
        await runtime.RememberAsync("signal first", "Fact", .6, .7, null, default);
        await other.RememberAsync("signal second", "Fact", .6, .7, null, default);
        if (forceFallback) File.WriteAllText(Path.Combine(_path, ".agmemory-recall-index"), "obstruct index");
        var initialAudit = audit.Count;
        var tools = new KnowledgeMemoryTools(runtime);
        var lease = new StorageLeaseGate(_path);
        var requests = new Task<string>[count];
        Task<AgentResponse<KnowledgeContextView>> separate;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await lease.WaitAsync(timeout.Token);
        try
        {
            for (var i = 0; i < count; i++)
                requests[i] = tools.TaskContextCompactAsync($"task-{i}", "signal", cancellationToken: timeout.Token);
            separate = other.TaskContextCompactAsync("task-0", "signal", cancellationToken: timeout.Token);
            while (runtime.CompactReads.Statistics.Joined < count - 1 || other.CompactReads.Statistics.Pending == 0)
                await Task.Delay(5, timeout.Token);
            Assert.Equal((1L, count - 1L, 1), runtime.CompactReads.Statistics);
        }
        finally { lease.Release(); }

        var responses = await Task.WhenAll(requests);
        for (var i = 0; i < count; i++)
        {
            using var json = JsonDocument.Parse(responses[i]);
            var data = json.RootElement.GetProperty("Data");
            Assert.Equal($"task-{i}", data.GetProperty("TaskKey").GetString());
            var item = Assert.Single(data.GetProperty("Items").EnumerateArray());
            Assert.Equal("signal first", item.GetProperty("Memory").GetProperty("Content").GetString());
        }
        Assert.Equal("signal second", Assert.Single((await separate).Data!.Items).Memory.Content);
        Assert.Equal(count + 1, audit.Count - initialAudit);
        Assert.Equal((1L, count - 1L, 0), runtime.CompactReads.Statistics);
        await runtime.TaskContextCompactAsync("task-0", "signal");
        Assert.Equal((2L, count - 1L, 0), runtime.CompactReads.Statistics);
    }

    /// <summary>Same key shares one failure. A new lease, changed casing or limit always starts a separate read.</summary>
    [Fact]
    public async Task LeaseAndQueryChangesSeparateFlightsAndFaultsNeverStick()
    {
        var flights = new CompactRecallFlights();
        var key = new CompactRecallFlights.Key("Alpha", 64, 1);
        var result = new TaskCompletionSource<MemoryLexicalRecallPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<MemoryLexicalRecallPage> Start(CompactRecallFlights.Key k) =>
            flights.ReadAsync(k, Eligible, (_, _, _, _) => result.Task, default);
        var requests = new[] { Start(key), Start(key), Start(key with { LeaseSequence = 2 }),
            Start(key with { Query = "alpha" }), Start(key with { Limit = 1 }) };
        Assert.Equal((4L, 1L, 4), flights.Statistics);
        result.SetException(new IOException("read failed"));
        foreach (var request in requests) await Assert.ThrowsAsync<IOException>(() => request);
        Assert.Equal(0, flights.Statistics.Pending);
        var page = new MemoryLexicalRecallPage([], new(0, 0, 0, 0, 0));
        Assert.Same(page, await flights.ReadAsync(key, Eligible, (_, _, _, _) => Task.FromResult(page), default));
        Assert.Equal((5L, 1L, 0), flights.Statistics);
    }

    /// <summary>Cancelling the first waiter leaves the next alive. Cancelling both releases the provider and allows a retry.</summary>
    [Fact]
    public async Task OnlyLastDepartureCancelsTheProvider()
    {
        var flights = new CompactRecallFlights();
        var key = new CompactRecallFlights.Key("signal", 64, 0);
        using var first = new CancellationTokenSource();
        using var second = new CancellationTokenSource();
        var pending = new TaskCompletionSource<MemoryLexicalRecallPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken provider = default;
        var leader = flights.ReadAsync(key, Eligible, (_, _, _, token) =>
        {
            provider = token;
            return pending.Task.WaitAsync(token);
        }, first.Token);
        var follower = flights.ReadAsync(key, Eligible, (_, _, _, _) => throw new InvalidOperationException(), second.Token);
        first.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leader);
        Assert.False(provider.IsCancellationRequested);
        Assert.False(follower.IsCompleted);
        second.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => follower);
        Assert.True(provider.IsCancellationRequested);
        Assert.Equal((1L, 1L, 0), flights.Statistics);
        var retry = flights.ReadAsync(key, Eligible, (_, _, _, _) => pending.Task, default);
        Assert.Equal((2L, 1L, 1), flights.Statistics);
        pending.SetResult(new([], new(0, 0, 0, 0, 0)));
        await retry;
        Assert.Equal(0, flights.Statistics.Pending);
    }

    /// <summary>A provider that completes inline cannot overtake the caller's prior cancellation.</summary>
    [Fact]
    public async Task InlineCompletionHonorsCancelledWait()
    {
        var flights = new CompactRecallFlights();
        using var caller = new CancellationTokenSource();
        var key = new CompactRecallFlights.Key("signal", 64, 0);
        var wait = flights.ReadAsync(key, Eligible, (_, _, _, _) =>
        {
            caller.Cancel();
            return Task.FromResult(new MemoryLexicalRecallPage([], new(0, 0, 0, 0, 0)));
        }, caller.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.Equal(0, flights.Statistics.Pending);
    }

    /// <summary>Even an earlier search snapshot cannot return a card whose lifetime ended before hydration.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HydrationRechecksTimeAndEachUnlockAdvancesAdmission(bool index)
    {
        await using var store = new LanceDbMemoryStore(new(_path));
        var old = Eligible with { AsOfUtc = DateTimeOffset.UtcNow.AddHours(-2) };
        var at = old.AsOfUtc;
        var record = new MemoryRecord(new("item"), Config.Scope, MemoryRecordType.Fact, MemoryLifecycleStatus.Active,
            "signal", null, .5, .8, 5, at, at, 1, [], new("fixture", null, null, null, null, null, null, []),
            null, at.AddMinutes(2), "stable-key");
        await using (var transaction = await store.BeginTransactionAsync(default))
        {
            await transaction.WriteRecordsAsync(old.AuthorizedScopes, [new ConditionalRecordWrite(record, 0)], default);
            await transaction.CommitAsync(default);
        }

        var sequence = store.RecallLeaseSequence;
        var page = index
            ? await store.SearchIndexedRecallCandidatesAsync(old, "signal", 64, false, default)
            : await store.SearchRecallCandidatesAsync(old, "signal", 64, false, default);
        Assert.Single(page.Items);
        Assert.True(store.RecallLeaseSequence > sequence);
        Assert.Empty(await store.ReadCurrentRecallSourcesAsync(old, page.Items, default));
    }

    /// <summary>Counts per-invocation appends only. No raw requests are retained.</summary>
    private sealed class AuditCounter : IUsageAuditStore
    {
        public int Count;
        /// <summary>Report one successful append for each invocation, even when candidate work is shared.</summary>
        public Task<UsageAuditAppendResult> AppendAsync(UsageAuditEvent usageEvent, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Count);
            return Task.FromResult(UsageAuditAppendResult.Appended);
        }
        public Task<int> DeleteExpiredAsync(DateTimeOffset cutoffExclusiveUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    /// <summary>Deletes only this test's temporary profile after disposal of all native handles.</summary>
    public void Dispose()
    {
        if (Directory.Exists(_path)) Directory.Delete(_path, recursive: true);
    }
}
