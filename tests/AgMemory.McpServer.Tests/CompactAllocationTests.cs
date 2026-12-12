using AgMemory.Contracts;
using Xunit;

namespace AgMemory.McpServer.Tests;

/// <summary>Bounded ranking must preserve all evidence while avoiding per-candidate garbage.</summary>
public sealed class CompactAllocationTests
{
    /// <summary>Measure only the synchronous, warmed common case, excluding fixture construction and xUnit.</summary>
    [Fact]
    public void AlreadyRankedChannelAllocatesNoManagedBytes()
    {
        var items = new MemoryLexicalRecallItem[64];
        for (var i = 0; i < items.Length; i++) items[i] = Item($"record{i}", "alpha beta note");
        for (var warm = 0; warm < 128; warm++) CompactProjectRanking.Prioritize("alpha beta", items);
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++) CompactProjectRanking.Prioritize("alpha beta", items);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(0L, bytes);
        var ranked = CompactProjectRanking.Prioritize("alpha beta", items);
        Assert.Same(items, ranked.Items);
        Assert.True(ranked.ReserveSecond);
    }

    /// <summary>The ninth, 65th and last query terms still count, including repeated mixed-case tokens.</summary>
    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(65)]
    [InlineData(129)]
    public void CoverageSpansAllTermsAndPreservesComplements(int count)
    {
        var words = Enumerable.Range(0, count).Select(i => $"word{i}").ToArray();
        var query = string.Join(" ", words) + " WORD0";
        var first = Item("allButLast", string.Join(" ", words[..^1]));
        var overlap = Item("partial", "WORD0 word0 word1");
        var missing = Item("last", words[^1]);
        var ranked = CompactProjectRanking.Prioritize(query, [overlap, missing, first]);
        Assert.Equal(new[] { first, missing, overlap }, ranked.Items);
        Assert.True(ranked.ReserveSecond);
    }

    /// <summary>Keep scores and timestamps identical to force deterministic tie breaking.</summary>
    private static MemoryLexicalRecallItem Item(string id, string content) =>
        new(new(id), MemoryRecordType.Fact, content, .5, .8, DateTimeOffset.UnixEpoch, 1);
}
