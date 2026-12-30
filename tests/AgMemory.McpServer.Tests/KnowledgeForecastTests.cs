using AgMemory.Contracts;
using AgMemory.Core;
using AgMemory.Storage.LanceDb;
using Xunit;

namespace AgMemory.McpServer.Tests;

/// <summary>Checks receipt diagnostics on a reduced, isolated namespace with controlled event times.</summary>
public sealed class KnowledgeForecastTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "agmemory-forecast-" + Guid.NewGuid().ToString("N"));
    private static readonly KnowledgeMetadata Label = new("id", 1, KnowledgeClass.Knowledge, FoundationStatus.None, "local", null);

    /// <summary>Idle traffic hides the forecast only while there is still room to write.</summary>
    [Fact]
    public async Task FullNamespaceWithNoRecentReceiptsReportsZeroDaysEvenForAnEmptyProfile()
    {
        var store = new KnowledgeJournalStore(_path, false, null, 1);
        var revisions = new Dictionary<string, long>();
        var empty = await store.ReadOverviewAsync("unallocated", revisions, 0, 0, default);
        Assert.Null(empty.Usage.EstimatedDaysToRequestLimit);
        var service = new KnowledgeService(store, "owner", () => DateTimeOffset.UtcNow.AddDays(-10));
        await service.SetMetadataAsync(Label, 0, "first");

        var full = await store.ReadOverviewAsync("unallocated", revisions, 0, 0, default);
        Assert.Equal(0, full.Usage.RequestsLast7Days);
        Assert.Equal(1, full.Usage.NamespaceRequests);
        Assert.Equal(0, full.Usage.EstimatedDaysToRequestLimit);
        Assert.Equal(0, full.Usage.ProfileRequests);
        Assert.Null(full.Usage.LastClassificationUtc);
    }

    /// <summary>Use all profiles for growth, only the selected profile for dates, and one receipt for a replay.</summary>
    [Fact]
    public async Task NamespaceGrowthExcludesOldAndFutureRequestsAndRoundsDaysUp()
    {
        var store = new KnowledgeJournalStore(_path, false, null, 11);
        var now = DateTimeOffset.UtcNow;
        var created = now.AddDays(-10);
        var own = new KnowledgeService(store, "owner", () => created);
        var other = new KnowledgeService(store, "other", () => created);
        await own.SetMetadataAsync(Label, 0, "first");
        created = now.AddHours(-9).ToOffset(TimeSpan.FromHours(11));
        await own.SetMetadataAsync(Label, 1, "second");
        var lastLabel = created = now.AddHours(-8);
        await own.SetMetadataAsync(Label, 2, "third");
        var presented = created = now.AddHours(-6);
        await own.PresentAsync(Label.SourceId, 1, "task", "show");
        Assert.Equal("replayed", (await own.SetMetadataAsync(Label, 2, "third")).Outcome);
        created = now.AddMinutes(-1);
        await other.SetMetadataAsync(Label, 0, "other");
        created = now.AddDays(1);
        await other.PresentAsync(Label.SourceId, 1, "task", "future");

        var overview = await store.ReadOverviewAsync("owner", new Dictionary<string, long>(), 0, 0, default);
        Assert.Equal(6, overview.Usage.NamespaceRequests);
        Assert.Equal(4, overview.Usage.ProfileRequests);
        Assert.Equal(4, overview.Usage.RequestsLast7Days);
        Assert.Equal(9, overview.Usage.EstimatedDaysToRequestLimit);
        Assert.Equal(lastLabel, overview.Usage.LastClassificationUtc);
        Assert.Equal(presented, overview.Usage.LastMutationUtc);
    }

    /// <summary>Remove only the fixture directory created for the current test.</summary>
    public void Dispose() { if (Directory.Exists(_path)) Directory.Delete(_path, true); }
}
