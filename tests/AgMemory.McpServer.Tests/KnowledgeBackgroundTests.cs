using AgMemory.Contracts;
using AgMemory.Core;
using AgMemory.Hosting;
using AgMemory.Storage.LanceDb;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AgMemory.McpServer.Tests;

/// <summary>Hosted scheduling runs against independent, temporary v3 journals, never the installed profile.</summary>
public sealed class KnowledgeBackgroundTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("agmemory-host-").FullName;
    private readonly ActorId _actor = new("worker");
    private readonly MemoryScope _scope = new(new("test"));
    private string Folder => Path.Combine(_root, ".agmemory-knowledge");

    /// <summary>No agent identity, migration or scope should be generated just by starting either host.</summary>
    [Fact]
    public void IdleHostCannotInitializeOrUpgradeAStore()
    {
        var store = new KnowledgeJournalStore(_root);
        Assert.Null(KnowledgeProfileIdentity.GetExistingKnowledge(_root, _actor, _scope, null));
        Assert.NotNull(store.TryRunScheduledMaintenance("unused"));
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    /// <summary>Run the hosted service without a foreground request. Two hosts share exactly one schedule.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("team")]
    public async Task IdleHostsAdvanceOnlyTheirOwnGenerationOnce(string? team)
    {
        var profile = KnowledgeProfileIdentity.GetKnowledge(_root, _actor, _scope, team);
        var store = new KnowledgeJournalStore(_root);
        await SeedAsync(store, profile);
        await SeedAsync(store, "other");
        Assert.Equal(0, Scalar("SELECT count(*) FROM maintenance"));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKnowledgeMaintenance(_root, _actor, _scope, team);
        await using var first = services.BuildServiceProvider();
        await using var second = services.BuildServiceProvider();
        var a = first.GetRequiredService<IHostedService>();
        var b = second.GetRequiredService<IHostedService>();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Task.WhenAll(a.StartAsync(limit.Token), b.StartAsync(limit.Token));
        try
        {
            while (Scalar("SELECT count(*) FROM maintenance") == 0)
                await Task.Delay(15, limit.Token);
        }
        finally
        {
            await Task.WhenAll(a.StopAsync(limit.Token), b.StopAsync(limit.Token));
        }

        Assert.NotNull(store.TryRunScheduledMaintenance(profile));
        Assert.Equal(1, Scalar("SELECT count(*) FROM maintenance"));
        Assert.Equal(1, Scalar("SELECT archived FROM maintenance"));
        Assert.Equal(60, Scalar("SELECT pause FROM maintenance"));
        Assert.Equal(1, Scalar("SELECT count(*) FROM metadata WHERE generation=2"));
        Assert.Equal(0, Scalar("SELECT generation FROM metadata WHERE profile='other'"));
        var state = await store.ReadAsync(profile, default);
        Assert.Equal(1, state.Version);
        Assert.Equal(KnowledgeClass.Experience, Assert.Single(state.Metadata).Value.Class);
        Assert.Equal(1, await store.CountRequestsAsync(profile, default));
    }

    /// <summary>Skip the lease on contention. Cancellation and the disabled switch must leave the next pass eligible.</summary>
    [Fact]
    public async Task BusyOrDisabledMaintenanceDoesNotQueueOrConsumeADeadline()
    {
        var store = new KnowledgeJournalStore(_root);
        await SeedAsync(store, "test");
        using (File.Open(Path.Combine(Folder, ".knowledge.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Null(store.TryRunScheduledMaintenance("test"));
        Assert.Throws<OperationCanceledException>(() => store.TryRunScheduledMaintenance("test", new(true)));
        store.AutomaticMaintenance = false;
        Assert.NotNull(store.TryRunScheduledMaintenance("test"));
        Assert.Equal(0, Scalar("SELECT count(*) FROM maintenance"));
        store.AutomaticMaintenance = true;
        Assert.Equal(TimeSpan.FromSeconds(60), store.TryRunScheduledMaintenance("test"));
        Assert.Equal(1, Scalar("SELECT archived FROM maintenance"));
    }

    /// <summary>Stopping between schedule publication and commit cannot consume the pass or its rows.</summary>
    [Fact]
    public async Task InterruptedBatchRollsBackWithItsDeadline()
    {
        using var stop = new CancellationTokenSource();
        var store = new KnowledgeJournalStore(_root, false, step =>
        {
            if (step == "maintenance_before_commit") stop.Cancel();
        });
        await SeedAsync(store, "test");
        Assert.Throws<OperationCanceledException>(() => store.TryRunScheduledMaintenance("test", stop.Token));
        Assert.Equal(0, Scalar("SELECT count(*) FROM maintenance"));
        Assert.Equal(0, Scalar("SELECT generation FROM metadata"));
        var reopened = new KnowledgeJournalStore(_root);
        Assert.NotNull(reopened.TryRunScheduledMaintenance("test"));
        Assert.Equal(1, Scalar("SELECT archived FROM maintenance"));
        Assert.Equal(2, Scalar("SELECT generation FROM metadata"));
    }

    /// <summary>Optional failures and long waits must not stop the host or prevent cancellation.</summary>
    [Fact]
    public async Task OwnerFailureIsIsolatedAndShutdownInterruptsBackoff()
    {
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker = new KnowledgeMaintenanceWorker(new KnowledgeJournalStore(_root), () =>
        {
            attempted.SetResult();
            throw new IOException("fixture");
        }, NullLogger<KnowledgeMaintenanceWorker>.Instance);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await worker.StartAsync(limit.Token);
        await attempted.Task.WaitAsync(limit.Token);
        await worker.StopAsync(limit.Token);
        Assert.True(worker.ExecuteTask!.IsCompleted);
        Assert.False(worker.ExecuteTask.IsFaulted);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
    }

    /// <summary>Start with a classification whose inactive period already exceeds the cold threshold.</summary>
    private static async Task SeedAsync(KnowledgeJournalStore store, string profile)
    {
        var service = new KnowledgeService(store, profile, () => DateTimeOffset.UtcNow.AddDays(-40));
        await service.SetMetadataAsync(new("source", 1, KnowledgeClass.Experience, FoundationStatus.None,
            "fixture", null), 0, "seed");
    }

    /// <summary>Read scheduling evidence without opening a second foreground journal.</summary>
    private long Scalar(string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Folder, "knowledge-v2.sqlite"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    public void Dispose() => Directory.Delete(_root, true);
}
