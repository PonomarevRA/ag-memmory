using System.Text.Json;

namespace AgMemory.McpServer;

/// <summary>One MCP call template. Argument values name task inputs or fields of earlier results.</summary>
public sealed record McpChainStep(string Id, string Tool, Dictionary<string, string> Arguments);

/// <summary>Stores an ordered call template as versioned procedure text, keeping existing procedure storage readable.</summary>
internal static class McpChainTemplate
{
    private const string Prefix = "agmemory-mcp-chain/v1\n";
    private const int MaximumLength = 3000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Validates the template and serializes a stable argument order for idempotent retries.</summary>
    public static string Encode(McpChainStep[]? steps)
    {
        if (steps is not { Length: >= 1 and <= 10 })
            throw new ArgumentException("Chains require one to ten steps.", nameof(steps));

        var earlier = new HashSet<string>(StringComparer.Ordinal) { "input" };
        var normalized = new List<McpChainStep>(steps.Length);
        foreach (var step in steps)
        {
            if (step is null || !IsSymbol(step.Id) || earlier.Contains(step.Id) ||
                !IsSymbol(step.Tool, allowDot: true) || step.Arguments is not { Count: <= 12 })
                throw new ArgumentException("Invalid step ID, tool name or arguments.", nameof(steps));

            var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, reference) in step.Arguments.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                if (!IsSymbol(name) || !IsBinding(reference, earlier))
                    throw new ArgumentException("Arguments must reference a task input or an earlier step.", nameof(steps));
                arguments.Add(name, reference);
            }
            normalized.Add(step with { Arguments = arguments });
            earlier.Add(step.Id);
        }

        var text = Prefix + JsonSerializer.Serialize(normalized, Json);
        if (text.Length > MaximumLength)
            throw new ArgumentException("Chain template exceeds the procedure size limit.", nameof(steps));
        return text;
    }

    /// <summary>Reads a valid template from procedure text. Malformed or ordinary procedures remain usable as text.</summary>
    public static McpChainStep[]? Read(string text)
    {
        if (!text.StartsWith(Prefix, StringComparison.Ordinal) || text.Length > MaximumLength) return null;
        try
        {
            var steps = JsonSerializer.Deserialize<McpChainStep[]>(text[Prefix.Length..], Json);
            Encode(steps);
            return steps;
        }
        catch (JsonException) { return null; }
        catch (ArgumentException) { return null; }
    }

    /// <summary>Accepts one named task input or an earlier step followed by an optional field or array index path.</summary>
    private static bool IsBinding(string? value, HashSet<string> earlier)
    {
        if (value is not { Length: > 0 and <= 180 }) return false;
        var path = value.Split('.');
        if (path.Length > 10 || !earlier.Contains(path[0])) return false;
        if (path[0] == "input") return path.Length == 2 && IsSymbol(path[1]);
        for (var index = 1; index < path.Length; index++)
        {
            var segment = path[index];
            if (!IsSymbol(segment) && !(segment.Length is > 0 and <= 5 && segment.All(char.IsAsciiDigit)))
                return false;
        }
        return true;
    }

    /// <summary>Names are bounded ASCII identifiers, separate from actual argument values.</summary>
    private static bool IsSymbol(string? value, bool allowDot = false) =>
        value is { Length: > 0 and <= 100 } && (char.IsAsciiLetter(value[0]) || value[0] == '_') &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' || allowDot && character == '.');
}
