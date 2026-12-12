using System.Numerics;
using AgMemory.Contracts;

namespace AgMemory.McpServer;

/// <summary>Orders a bounded primary channel using query evidence only. Authorization and scoring stay with the provider.</summary>
internal static class CompactProjectRanking
{
    private const string Separators = " \t\r\n.,;:!?()[]{}/\\-_";
    private const int ShortQueryTerms = 8;

    /// <summary>Sort by coverage, phrase, provider score, freshness and finally the original stable position.</summary>
    private readonly record struct Match(int Index, int Count, bool Phrase, double Score, long Ticks) : IComparable<Match>
    {
        public int CompareTo(Match other)
        {
            var order = other.Count.CompareTo(Count);
            if (order == 0) order = other.Phrase.CompareTo(Phrase);
            if (order == 0) order = other.Score.CompareTo(Score);
            if (order == 0) order = other.Ticks.CompareTo(Ticks);
            return order != 0 ? order : Index.CompareTo(other.Index);
        }
    }

    /// <summary>Keep numeric-only queries in provider order. Reuse an already ordered result without copying it.</summary>
    public static (IReadOnlyList<MemoryLexicalRecallItem> Items, bool ReserveSecond) Prioritize(
        string query, IReadOnlyList<MemoryLexicalRecallItem> primary)
    {
        if (primary.Count < 2) return (primary, false);
        if (!HasLetter(query)) return (primary, true);

        Span<Range> ranges = stackalloc Range[ShortQueryTerms];
        var terms = new QueryTerms(query, ranges);
        var width = (terms.Count + 63) / 64;
        var size = checked(width * primary.Count);
        Span<ulong> coverage = size <= 512 ? stackalloc ulong[size] : new ulong[size];
        coverage.Clear();
        Span<Match> matches = primary.Count <= 64 ? stackalloc Match[primary.Count] : new Match[primary.Count];
        var phrase = query.AsSpan().Trim();
        for (var i = 0; i < primary.Count; i++)
        {
            var item = primary[i];
            var count = terms.MatchCount(item.Content, coverage.Slice(i * width, width));
            var exact = count == terms.Count && item.Content.AsSpan().Contains(phrase, StringComparison.OrdinalIgnoreCase);
            matches[i] = new(i, count, exact, item.Score, item.UpdatedAt.UtcTicks);
        }

        matches.Sort();
        var reserve = matches[1].Count == terms.Count || PromoteComplement(matches, coverage, width);
        for (var i = 0; i < matches.Length; i++)
        {
            if (matches[i].Index == i) continue;
            var ordered = new MemoryLexicalRecallItem[matches.Length];
            for (var k = 0; k < matches.Length; k++) ordered[k] = primary[matches[k].Index];
            return (ordered, reserve);
        }
        return (primary, reserve);
    }

    /// <summary>Numbers alone cannot identify a particular experiment.</summary>
    private static bool HasLetter(string query)
    {
        foreach (var c in query)
            if (char.IsLetter(c)) return true;
        return false;
    }

    /// <summary>Short queries use slices. Longer queries switch to one lookup shared by all candidates.</summary>
    private readonly ref struct QueryTerms
    {
        private readonly ReadOnlySpan<char> _query;
        private readonly ReadOnlySpan<Range> _ranges;
        private readonly Dictionary<string, int>? _index;
        public int Count => _index?.Count ?? _ranges.Length;

        /// <summary>Number distinct case-insensitive terms. Never discard terms past a machine word.</summary>
        public QueryTerms(ReadOnlySpan<char> query, Span<Range> buffer)
        {
            _query = query;
            var count = 0;
            foreach (var range in query.SplitAny(Separators))
            {
                var token = query[range];
                if (token.IsEmpty) continue;
                if (_index is null)
                {
                    if (Find(query, buffer[..count], token) >= 0) continue;
                    if (count < buffer.Length)
                    {
                        buffer[count++] = range;
                        continue;
                    }
                    _index = new(StringComparer.OrdinalIgnoreCase);
                    for (var i = 0; i < count; i++) _index.Add(query[buffer[i]].ToString(), i);
                }
                _index.TryAdd(token.ToString(), _index.Count);
            }
            _ranges = buffer[..count];
        }

        /// <summary>Set one bit per distinct matched term without retaining candidate strings or slices.</summary>
        public int MatchCount(ReadOnlySpan<char> content, Span<ulong> bits)
        {
            var found = 0;
            var lookup = _index?.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (var range in content.SplitAny(Separators))
            {
                var token = content[range].Trim();
                int index;
                if (lookup is { } dictionary)
                {
                    if (!dictionary.TryGetValue(token, out index)) continue;
                }
                else
                {
                    index = Find(_query, _ranges, token);
                    if (index < 0) continue;
                }
                ref var word = ref bits[index / 64];
                var mask = 1UL << (index % 64);
                if ((word & mask) != 0) continue;
                word |= mask;
                if (++found == Count) break;
            }
            return found;
        }

        /// <summary>Scan a small bounded set of slices directly, avoiding hashing on short queries.</summary>
        private static int Find(ReadOnlySpan<char> query, ReadOnlySpan<Range> ranges, ReadOnlySpan<char> token)
        {
            for (var i = 0; i < ranges.Length; i++)
                if (token.Equals(query[ranges[i]], StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }
    }

    /// <summary>Promote the first candidate with the largest additional coverage. Preserve all remaining ties.</summary>
    private static bool PromoteComplement(Span<Match> matches, ReadOnlySpan<ulong> bits, int width)
    {
        var first = matches[0].Index * width;
        var best = 1;
        var largestGain = 0;
        for (var i = 1; i < matches.Length; i++)
        {
            var offset = matches[i].Index * width;
            var gain = 0;
            for (var w = 0; w < width; w++)
                gain += BitOperations.PopCount(bits[offset + w] & ~bits[first + w]);
            if (gain <= largestGain) continue;
            largestGain = gain;
            best = i;
        }
        if (best == 1) return largestGain > 0;
        var complement = matches[best];
        matches[1..best].CopyTo(matches[2..]);
        matches[1] = complement;
        return true;
    }
}
