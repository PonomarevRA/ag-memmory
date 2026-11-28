using AgMemory.Contracts;
using Xunit;

namespace AgMemory.Storage.LanceDb.Tests;

/// <summary>Checks active and retained task capacity under the real file store lease.</summary>
public sealed class TaskWorkingAdmissionTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "agmemory-task-admission-" + Guid.NewGuid().ToString("N"));
    private readonly TestClock _clock = new();
    private readonly KnowledgeFileStoreOptions _limits = new()
    {
        MaximumProfiles = 1,
        MaximumRetainedTaskProfiles = 2
    };

    /// <summary>Expiry frees an active slot exactly at its deadline and preserves the old document across a reopen.</summary>
    [Fact]
    public async Task ExpiryReleasesSlotAndRetainsFenceAndReceipt()
    {
        var store = OpenTasks();
        var first = State(1, _clock.GetUtcNow().AddHours(1));
        first.Requests.Add("first", new("first", "fingerprint", "working_set", "working", 1, _clock.GetUtcNow()));
        Assert.True(await store.CompareExchangeAsync("first", 0, first, default));

        await AssertCapacityExceededAsync(store, "second", 0, State(1, _clock.GetUtcNow().AddHours(2)));
        Assert.Equal(0, (await store.ReadAsync("second", default)).Version);

        _clock.Advance(TimeSpan.FromHours(1));
        var reopened = OpenTasks();
        Assert.True(await reopened.CompareExchangeAsync("second", 0, State(1, _clock.GetUtcNow().AddHours(1)), default));
        Assert.False(await reopened.CompareExchangeAsync("first", 0, State(1, _clock.GetUtcNow().AddHours(1)), default));
        await AssertCapacityExceededAsync(reopened, "first", 1, State(2, _clock.GetUtcNow().AddHours(1)));

        var retained = await reopened.ReadAsync("first", default);
        Assert.Equal(1, retained.Version);
        Assert.Equal(1, retained.WorkingSet!.Revision);
        Assert.Equal(first.WorkingSet!.ExpiresAtUtc, retained.WorkingSet.ExpiresAtUtc);
        Assert.Equal(first.Requests["first"], Assert.Single(retained.Requests).Value);
    }

    /// <summary>The retained limit stops new files while allowing existing tasks to update and to regain an available slot.</summary>
    [Fact]
    public async Task RetainedLimitAppliesOnlyToNewDocuments()
    {
        var store = OpenTasks();
        Assert.True(await store.CompareExchangeAsync("first", 0, State(1, _clock.GetUtcNow().AddHours(1)), default));
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.True(await store.CompareExchangeAsync("second", 0, State(1, _clock.GetUtcNow().AddHours(1)), default));
        Assert.True(await store.CompareExchangeAsync("second", 1, State(2, _clock.GetUtcNow().AddHours(2)), default));
        _clock.Advance(TimeSpan.FromHours(2));

        await AssertCapacityExceededAsync(store, "third", 0, State(1, _clock.GetUtcNow().AddHours(1)));
        Assert.Equal(0, (await store.ReadAsync("third", default)).Version);
        Assert.True(await store.CompareExchangeAsync("first", 1, State(2, _clock.GetUtcNow().AddHours(1)), default));
        Assert.Equal(2, (await store.ReadAsync("second", default)).Version);
    }

    /// <summary>Two callers targeting different documents share the same final active slot.</summary>
    [Fact]
    public async Task ConcurrentAdmissionsAllowOneWriter()
    {
        var first = OpenTasks();
        var second = OpenTasks();
        var expiresAt = _clock.GetUtcNow().AddHours(1);
        var attempts = await Task.WhenAll(
            Task.Run(() => TryAdmitAsync(first, "first", expiresAt)),
            Task.Run(() => TryAdmitAsync(second, "second", expiresAt)));

        Assert.Single(attempts, admitted => admitted);
        var firstState = await first.ReadAsync("first", default);
        var secondState = await second.ReadAsync("second", default);
        Assert.Equal(1, firstState.Version + secondState.Version);
    }

    /// <summary>Ordinary knowledge still uses its original file limit independent of task expiry.</summary>
    [Fact]
    public async Task OrdinaryKnowledgeKeepsItsOriginalProfileLimit()
    {
        var ordinary = new KnowledgeFileStore(_path, _limits);
        var expired = _clock.GetUtcNow().AddHours(-1);
        Assert.True(await ordinary.CompareExchangeAsync("first", 0, State(1, expired), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => ordinary.CompareExchangeAsync("second", 0, State(1, expired), default));
        Assert.True(await ordinary.CompareExchangeAsync("first", 1, State(2, expired), default));
        Assert.True(await OpenTasks().CompareExchangeAsync("second", 0, State(1, _clock.GetUtcNow().AddHours(1)), default));
        Assert.Equal(0, (await ordinary.ReadAsync("second", default)).Version);
    }

    /// <summary>Converts only a capacity rejection into a failed contender; other failures propagate to the test.</summary>
    private static async Task<bool> TryAdmitAsync(KnowledgeFileStore store, string profile, DateTimeOffset expiresAt)
    {
        try
        {
            return await store.CompareExchangeAsync(profile, 0, State(1, expiresAt), default);
        }
        catch (InvalidOperationException error) when (error.Message == "knowledge_capacity_exceeded")
        {
            return false;
        }
    }

    /// <summary>Checks that a rejected replacement is identified as task capacity exhaustion.</summary>
    private static async Task AssertCapacityExceededAsync(KnowledgeFileStore store, string profile, long version, KnowledgeState replacement)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => store.CompareExchangeAsync(profile, version, replacement, default));
        Assert.Equal("knowledge_capacity_exceeded", error.Message);
    }

    private KnowledgeFileStore OpenTasks() => KnowledgeFileStore.ForTaskWorking(_path, _limits, _clock);

    private static KnowledgeState State(long version, DateTimeOffset expiresAt) => new()
    {
        Version = version,
        WorkingSet = new(version, "Goal", [], [], [], "Continue", expiresAt)
    };

    /// <summary>Removes the isolated store after readers and writers finish.</summary>
    public void Dispose()
    {
        if (Directory.Exists(_path)) Directory.Delete(_path, recursive: true);
    }

    /// <summary>Sets an exact UTC deadline without real waits.</summary>
    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan elapsed) => _now += elapsed;
    }
}
