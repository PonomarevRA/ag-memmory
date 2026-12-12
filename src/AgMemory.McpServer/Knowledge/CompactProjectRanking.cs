using AgMemory.Contracts;

namespace AgMemory.McpServer;

/// <summary>Orders a bounded primary channel using query evidence only. Authorization and scoring stay with the provider.</summary>
internal static class CompactProjectRanking
{
    // Match the provider's token boundaries so words in unrelated paths never match by substring.
    private const string Separators = " \t\r\n.,;:!?()[]{}/\\-_";

    private sealed record Match(MemoryLexicalRecallItem Item, HashSet<string> Terms, int Position, bool ExactPhrase);

    /// <summary>
    /// Prefer joint coverage of named terms and identifiers. Keep numeric-only queries in provider order
    /// because neither a recent update nor a date alone identifies an experiment.
    /// </summary>
    public static (IReadOnlyList<MemoryLexicalRecallItem> Items, bool ReserveSecond) Prioritize(
        string query, IReadOnlyList<MemoryLexicalRecallItem> primary)
    {
        if (primary.Count < 2) return (primary, false);
        // A number alone cannot select one experiment. Preserve both leads for disambiguation.
        if (!query.Any(char.IsLetter)) return (primary, true);
        var terms = new HashSet<string>(query.Split(Separators.ToCharArray(), StringSplitOptions.RemoveEmptyEntries),
            StringComparer.OrdinalIgnoreCase);
        var matches = new List<Match>(primary.Count);
        for (var index = 0; index < primary.Count; index++)
        {
            var item = primary[index];
            var found = MatchingTerms(terms, item.Content);
            var phrase = found.Count == terms.Count && item.Content.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);
            matches.Add(new(item, found, index, phrase));
        }

        matches.Sort(CompareEvidence);
        // Equally complete candidates may describe different variants despite different BM25 scores.
        var ambiguous = terms.Count > 0 && matches[1].Terms.Count == terms.Count;
        var reserveSecond = ambiguous || PromoteComplement(matches);
        return (matches.ConvertAll(match => match.Item), reserveSecond);
    }

    /// <summary>Collects distinct original terms without allocating a token string per candidate word.</summary>
    private static HashSet<string> MatchingTerms(HashSet<string> terms, string text)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lookup = terms.GetAlternateLookup<ReadOnlySpan<char>>();
        var content = text.AsSpan();
        foreach (var range in content.SplitAny(Separators))
        {
            if (lookup.TryGetValue(content[range].Trim(), out var term)) found.Add(term);
            if (found.Count == terms.Count) break;
        }
        return found;
    }

    /// <summary>Freshness resolves equal coverage, phrase and provider scores. Original position breaks any remaining tie.</summary>
    private static int CompareEvidence(Match left, Match right)
    {
        var coverage = right.Terms.Count.CompareTo(left.Terms.Count);
        if (coverage != 0) return coverage;
        var phrase = right.ExactPhrase.CompareTo(left.ExactPhrase);
        if (phrase != 0) return phrase;
        var score = right.Item.Score.CompareTo(left.Item.Score);
        if (score != 0) return score;
        var freshness = right.Item.UpdatedAt.CompareTo(left.Item.UpdatedAt);
        return freshness != 0 ? freshness : left.Position.CompareTo(right.Position);
    }

    /// <summary>Give a second project or variant a slot before redundant partial answers.</summary>
    private static bool PromoteComplement(List<Match> matches)
    {
        var covered = matches[0].Terms;
        var best = 1;
        var largestGain = 0;
        for (var i = 1; i < matches.Count; i++)
        {
            var gain = 0;
            foreach (var term in matches[i].Terms)
                if (!covered.Contains(term)) gain++;
            if (gain <= largestGain) continue;
            largestGain = gain;
            best = i;
        }
        if (best == 1) return largestGain > 0;
        var complement = matches[best];
        matches.RemoveAt(best);
        matches.Insert(1, complement);
        return true;
    }
}
