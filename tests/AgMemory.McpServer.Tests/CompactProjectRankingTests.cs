using AgMemory.Contracts;
using AgMemory.Storage.LanceDb;
using Xunit;

namespace AgMemory.McpServer.Tests;

/// <summary>Exercises the optional primary channel on isolated canonical stores, including legacy rollback.</summary>
public sealed class CompactProjectRankingTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "compact-project-" + Guid.NewGuid().ToString("N"));
    private LocalAgMemoryMcpConfiguration Config => LocalAgMemoryMcpConfiguration.Create(_path, "tester", "fixture", "rank");

    /// <summary>Only the explicit experiment name can activate this policy.</summary>
    [Fact]
    public void FlagNeedsExplicitSelection()
    {
        Assert.False(Config.UseProjectCompactRanking);
        Assert.False(LocalAgMemoryMcpConfiguration.ParseCompactRanking(null));
        Assert.False(LocalAgMemoryMcpConfiguration.ParseCompactRanking("off"));
        Assert.True(LocalAgMemoryMcpConfiguration.ParseCompactRanking("project-v1"));
        Assert.Throws<ArgumentException>(() => LocalAgMemoryMcpConfiguration.ParseCompactRanking("project-v2"));
    }

    /// <summary>Three competing facets cannot displace primary evidence. Rollback restores the original channel order.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrimaryBeforeCompetingFacetsWithIndexParity(bool bm25)
    {
        const string answer = "Meridian snapshot compression";
        string[] facets = ["zircon", "cobalt", "quartz"];
        var config = Config with { UseBm25Recall = bm25 };
        await using (var baseline = new LocalAgMemoryMcpRuntime(config))
        {
            foreach (var text in facets.Append(answer)) await SeedAsync(baseline, text);
            var original = await baseline.TaskContextCompactAsync("fixture", answer, queryFacets: facets);
            Assert.Equal(facets, original.Data!.Items.Select(i => i.Memory.Content));
            Assert.Null((await baseline.TaskWorkingAsync("fixture", "Keep this goal", [], [], [], "continue", 0, "test_goal")).Error);
        }
        foreach (var indexed in new[] { false, true })
        {
            await using var runtime = new LocalAgMemoryMcpRuntime(config with
            {
                UseProjectCompactRanking = true, UseRecallIndex = indexed
            });
            for (var repetition = 0; repetition < 2; repetition++)
            {
                var response = await runtime.TaskContextCompactAsync("fixture", answer, queryFacets: facets);
                Assert.Null(response.Error);
                var view = response.Data!;
                Assert.Equal(new[] { answer, "zircon", "cobalt" }, view.Items.Select(i => i.Memory.Content));
                Assert.Equal("Keep this goal", view.WorkingSet!.Goal);
                Assert.InRange(view.EstimatedTokenCost, 1, 2048);
            }
            var deduped = await runtime.TaskContextCompactAsync("fixture", answer, queryFacets: ["snapshot", "Meridian"]);
            Assert.Single(deduped.Data!.Items);
            var unchanged = await runtime.TaskContextAsync("fixture", answer);
            Assert.Equal(answer, Assert.Single(unchanged.Data!.Items).Memory.Content);
        }
    }

    /// <summary>Independent query terms, versions and alternative projects remain visible despite newer distractors.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProjectVariantAndHistoricalEvidenceSurviveShortPacking(bool bm25)
    {
        await using var runtime = new LocalAgMemoryMcpRuntime(Config with
        {
            UseProjectCompactRanking = true, UseBm25Recall = bm25
        });
        string[] targets = ["Meridian сжатие", "Cobalt 55 router", "Canvas завершить ход", "Meridian 2026-10-01"];
        foreach (var goal in targets) await SeedAsync(runtime, goal + " confirmed");
        string[] distractors = ["Cedar cache", "Cobalt 55 baseline", "Canvas walls", "Meridian 2026-12-01",
            "Cedar bulk release 1", "Cedar bulk release 2", "Cedar bulk release 3", "Pine handling of bulk amounts"];
        foreach (var text in distractors) await SeedAsync(runtime, text);
        foreach (var goal in targets)
        {
            var response = await runtime.TaskContextCompactAsync("fixture", goal);
            Assert.Equal(goal + " confirmed", response.Data!.Items[0].Memory.Content);
        }
        foreach (var query in new[] { "55", "Cobalt 55" })
        {
            var ambiguous = await runtime.TaskContextCompactAsync("fixture", query, budget: 2048, maxCards: 3,
                queryFacets: ["walls", "release", "Meridian"]);
            Assert.Null(ambiguous.Error);
            var cards = ambiguous.Data!.Items;
            Assert.Equal(3, cards.Count);
            Assert.Contains(cards, item => item.Memory.Content == "Cobalt 55 baseline");
            Assert.Contains(cards, item => item.Memory.Content == "Cobalt 55 router confirmed");
        }
        var comparison = await runtime.TaskContextCompactAsync("fixture", "Cedar Pine bulk",
            queryFacets: ["Meridian", "baseline", "walls"]);
        Assert.Contains(comparison.Data!.Items, item => item.Memory.Content.StartsWith("Cedar ", StringComparison.Ordinal));
        Assert.Contains(comparison.Data.Items, item => item.Memory.Content.StartsWith("Pine ", StringComparison.Ordinal));
    }

    /// <summary>Oversized and retracted hits cannot consume a slot or alter the required L2.</summary>
    [Fact]
    public async Task PackingRejectsStaleAndOversizedEntries()
    {
        await using var runtime = new LocalAgMemoryMcpRuntime(Config with { UseProjectCompactRanking = true });
        await SeedAsync(runtime, "release archived");
        var first = await runtime.TaskContextCompactAsync("fixture", "archived");
        var archived = Assert.Single(first.Data!.Items).Memory;
        Assert.Null((await runtime.AgentCorrectAsync(archived.CitationRef, archived.Revision, "withdraw", null, default)).Error);
        await SeedAsync(runtime, "release primary " + new string('x', 5800));
        await SeedAsync(runtime, "release concise");
        Assert.Null((await runtime.TaskWorkingAsync("fixture", "Retain the task", [], [], [], "continue", 0, "test_l2")).Error);
        var result = await runtime.TaskContextCompactAsync("fixture", "release primary", 500);
        Assert.Null(result.Error);
        Assert.Equal("Retain the task", result.Data!.WorkingSet!.Goal);
        Assert.Equal("release concise", Assert.Single(result.Data.Items).Memory.Content);
        Assert.Equal(1, result.Data.OmittedCandidateCount);
        Assert.InRange(result.Data.EstimatedTokenCost, 1, 500);
    }

    /// <summary>Even a same-text, same-timestamp rewrite must invalidate a revision-fenced hit, including on the indexed path.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsSameTextRevisionRace(bool indexed)
    {
        await using var store = new LanceDbMemoryStore(new(_path));
        var now = DateTimeOffset.UtcNow;
        var scope = new AuthorizedScopeSet([new ScopeSelector(Config.Scope)]);
        var first = new MemoryRecord(new("item"), Config.Scope, MemoryRecordType.Fact, MemoryLifecycleStatus.Active,
            "stable text", null, .5, .8, 5, now, now, 1, [], new("fixture", null, null, null, null, null, null, []),
            null, null, "stable-key");
        var eligibility = new MemorySearchEligibility(scope, null, now) { RequireStableRecallRevision = true };
        await PersistAsync(store, scope, first);
        var ranked = indexed
            ? await store.SearchIndexedRecallCandidatesAsync(eligibility, "stable", 64, false, default)
            : await store.SearchRecallCandidatesAsync(eligibility, "stable", 64, false, default);
        Assert.Equal(1, Assert.Single(ranked.Items).RankedRevision);
        Assert.Single(await store.ReadCurrentRecallSourcesAsync(eligibility, ranked.Items, default));
        await PersistAsync(store, scope, first with { Version = 2 });
        Assert.Empty(await store.ReadCurrentRecallSourcesAsync(eligibility, ranked.Items, default));
        var legacy = eligibility with { RequireStableRecallRevision = false };
        Assert.Equal(2, Assert.Single(await store.ReadCurrentRecallSourcesAsync(legacy, ranked.Items, default)).Revision);
    }

    /// <summary>Commits the next canonical revision under a fixed test scope.</summary>
    private static async Task PersistAsync(LanceDbMemoryStore store, AuthorizedScopeSet scope, MemoryRecord record)
    {
        await using var transaction = await store.BeginTransactionAsync(default);
        var written = await transaction.WriteRecordsAsync(scope, [new ConditionalRecordWrite(record, record.Version - 1)], default);
        Assert.True(Assert.Single(written).Applied);
        await transaction.CommitAsync(default);
    }

    /// <summary>Creates one fact in the disposable fixture store.</summary>
    private static async Task SeedAsync(LocalAgMemoryMcpRuntime runtime, string text) =>
        await runtime.RememberAsync(text, "Fact", .6, .7, null, default);

    /// <summary>Deletes only this fixture's temporary directory after the native handles close.</summary>
    public void Dispose()
    {
        if (Directory.Exists(_path)) Directory.Delete(_path, true);
    }
}
