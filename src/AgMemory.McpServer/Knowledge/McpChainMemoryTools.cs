using System.ComponentModel;
using System.Text.Json;
using AgMemory.Contracts;
using AgMemory.Core;
using ModelContextProtocol.Server;

namespace AgMemory.McpServer;

/// <summary>Stores and discovers reusable MCP call templates in the existing procedure libraries.</summary>
[McpServerToolType]
public sealed class McpChainMemoryTools(LocalAgMemoryMcpRuntime memory)
{
    /// <summary>Saves a template with explicit argument bindings and the usual procedure revision rules.</summary>
    [McpServerTool(Name = "memory_mcp_chain_save", Idempotent = true, OpenWorld = false)]
    [Description("Save an ordered MCP call template. Bind every argument to input.name or to an earlier step ID and optional field path. Local updates require a current procedureRef and expectedRevision. Shared publication is create-only in the same local store and tenant. No calls are executed.")]
    public async Task<string> SaveAsync(string goal, string[] aliases, string applicability, string preconditions,
        McpChainStep[] steps, string verification, string requestKey, string library = "local",
        string? procedureRef = null, long expectedRevision = 0, CancellationToken cancellationToken = default) =>
        JsonSerializer.Serialize(await memory.SaveMcpChainAsync(goal, aliases, applicability, preconditions,
            steps, verification, requestKey, library, procedureRef, expectedRevision, cancellationToken).ConfigureAwait(false));

    /// <summary>Finds applicable templates in one explicitly selected library.</summary>
    [McpServerTool(Name = "memory_mcp_chains", ReadOnly = true, OpenWorld = false)]
    [Description("Find ordered MCP call templates by goal or alias and exact applicability label. Select local or shared. Review each tool's current schema and authority before use. Templates are caller-reported advice.")]
    public async Task<string> FindAsync(string query, string environment, string library = "local", int limit = 5,
        CancellationToken cancellationToken = default) =>
        JsonSerializer.Serialize(await memory.FindMcpChainsAsync(query, environment, library, limit, cancellationToken).ConfigureAwait(false));
}

/// <summary>Returns ordered symbolic steps and the metadata needed to review and reuse a template.</summary>
public sealed record McpChainView(string ProcedureRef, long Revision, string Goal, string[] Aliases,
    string Applicability, string Preconditions, McpChainStep[] Steps, string Verification, string Library,
    string EvidenceTrust = "caller_reported_unverified");

public sealed partial class LocalAgMemoryMcpRuntime
{
    /// <summary>Reuses the selected procedure store, including its authorization, history and replay receipts.</summary>
    internal Task<AgentResponse<McpChainView>> SaveMcpChainAsync(string goal, string[] aliases, string applicability,
        string preconditions, McpChainStep[] steps, string verification, string requestKey, string library,
        string? procedureRef, long expectedRevision, CancellationToken token) => SafeKnowledgeAsync(async () =>
    {
        var owner = McpChainLibrary(library);
        ValidateRequestKey(requestKey);
        if (library == "shared")
        {
            if (procedureRef is not null || expectedRevision != 0)
                throw new AgentRequestException("invalid_argument");
            ValidateAgentText(applicability, 500);
            requestKey = SharedProcedureRequestKey(requestKey);
        }

        var template = McpChainTemplate.Encode(steps);
        var saved = await owner.SaveProcedureAsync(procedureRef, expectedRevision, goal, aliases, applicability,
            preconditions, template, verification, null, requestKey, token).ConfigureAwait(false);
        var savedSteps = McpChainTemplate.Read(saved.Steps) ?? throw new AgentRequestException("reference_unavailable");
        return ToMcpChain(saved, savedSteps, library);
    }, UsageAuditOperation.Remember, shared: library == "shared");

    /// <summary>Filters malformed and ordinary procedures before applying the result limit.</summary>
    internal Task<AgentResponse<IReadOnlyList<McpChainView>>> FindMcpChainsAsync(string query, string environment,
        string library, int limit, CancellationToken token) => SafeKnowledgeAsync(async () =>
    {
        ValidateAgentText(query, 1000);
        ValidateAgentText(environment, 500);
        if (limit is < 1 or > 10) throw new AgentRequestException("invalid_argument");

        var owner = McpChainLibrary(library);
        var state = await owner.KnowledgeBaseAsync(token).ConfigureAwait(false);
        var templates = new Dictionary<string, McpChainStep[]>(StringComparer.Ordinal);
        var selected = KnowledgeService.FindProcedures(state, query, environment, limit, procedure =>
        {
            if (McpChainTemplate.Read(procedure.Steps) is not { } steps) return false;
            templates.Add(procedure.Key, steps);
            return true;
        });

        var result = new List<McpChainView>(selected.Count);
        foreach (var procedure in selected)
            result.Add(ToMcpChain(owner.ToKnowledgeProcedure(procedure), templates[procedure.Key], library));
        return (IReadOnlyList<McpChainView>)result;
    }, shared: library == "shared");

    /// <summary>Resolves a fixed library within the configured scope or tenant.</summary>
    private LocalAgMemoryMcpRuntime McpChainLibrary(string library) => library switch
    {
        "local" => this,
        "shared" => _sharedProcedureLibrary.Value,
        _ => throw new AgentRequestException("invalid_argument")
    };

    /// <summary>Projects a validated chain without returning its encoded storage form.</summary>
    private static McpChainView ToMcpChain(KnowledgeProcedureView procedure, McpChainStep[] steps, string library) =>
        new(procedure.ProcedureRef, procedure.Revision, procedure.Goal, procedure.Aliases, procedure.Applicability,
            procedure.Preconditions, steps, procedure.Verification, library);
}
