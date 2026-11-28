using System.Text.Json;
using AgMemory.Core;
using AgMemory.Storage.LanceDb;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AgMemory.McpServer.Tests;

/// <summary>Checks the shared procedure boundary through real stdio MCP connections.</summary>
public sealed class SharedProcedureTransportTests
{
    /// <summary>Projects publish and discover in the existing local library while private notes and L2 remain scoped.</summary>
    [Fact]
    public async Task OrdinaryProjectsPublishAndDiscoverWithoutGrantingUpdates()
    {
        var path = Path.Combine(Path.GetTempPath(), "agmemory-shared-wire-" + Guid.NewGuid().ToString("N"));
        try
        {
            var partition = LocalAgMemoryMcpRuntime.SharedProcedurePartition;
            var legacy = LocalAgMemoryMcpConfiguration.Create(path, "maintainer", "tenant", partition, knowledgeTeamId: partition);
            var legacyProfile = KnowledgeProfileIdentity.GetKnowledge(path, legacy.Actor, legacy.Scope, partition);
            var legacyStore = new KnowledgeService(new KnowledgeFileStore(path), legacyProfile);
            await legacyStore.UpsertProcedureAsync(new("legacy-procedure", 1, "Legacy broker procedure", [], "dev",
                "Read access", "Read the queue", "Check queue units", null, DateTimeOffset.UtcNow), 0, "legacy_broker");

            var first = LocalAgMemoryMcpConfiguration.Create(path, "agent-a", "tenant", "repo-a", knowledgeTeamId: "same-team");
            var second = LocalAgMemoryMcpConfiguration.Create(path, "agent-b", "tenant", "repo-b", knowledgeTeamId: "same-team");
            await using var repoA = new LocalAgMemoryMcpRuntime(first);
            await using var repoB = new LocalAgMemoryMcpRuntime(second);
            Assert.Null((await repoA.KnowledgeProcedureAsync(null, 0, "Kafka private procedure", [], "dev",
                "Read access", "Use local fixture", "Check result", null, "private_kafka")).Error);
            Assert.Null((await repoA.TaskWorkingAsync("same-task", "Private L2", [], [], [], "Continue", 0, "private_l2")).Error);
            Assert.Null((await repoB.TaskContextCompactAsync("same-task")).Data!.WorkingSet);
            Assert.Empty((await repoB.KnowledgeProcedureDiscoveryAsync("Kafka", "dev", [])).Data!);

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var token = deadline.Token;
            await using var a = await ConnectAsync(first, token);
            await using var b = await ConnectAsync(second with { KnowledgeTeamId = null }, token);
            await using var foreign = await ConnectAsync(
                LocalAgMemoryMcpConfiguration.Create(path, "agent-c", "other-tenant", "repo-c", knowledgeTeamId: "same-team"), token);

            var tools = await a.ListToolsAsync(cancellationToken: token);
            var publish = Assert.Single(tools, tool => tool.Name == "memory_shared_procedure_publish");
            var schema = publish.JsonSchema.GetProperty("properties");
            Assert.DoesNotContain(schema.EnumerateObject(), property =>
                property.Name is "procedureRef" or "expectedRevision" or "runbookRef" or "tenantId" or "projectId");
            var capabilities = Data(await CallAsync(a, "knowledge_capabilities", [], token));
            Assert.Contains(capabilities.GetProperty("Operations").EnumerateArray(), operation => operation.GetString() == publish.Name);
            Assert.Equal("journal_v2", capabilities.GetProperty("KnowledgeStorage").GetString());

            var publication = Procedure("Kafka lag triage");
            var created = Data(await CallAsync(a, publish.Name, publication, token));
            var replayed = Data(await CallAsync(a, publish.Name, publication, token));
            Assert.Equal(1, created.GetProperty("Revision").GetInt64());
            Assert.Equal(created.GetProperty("UpdatedAtUtc").GetString(), replayed.GetProperty("UpdatedAtUtc").GetString());

            var changed = new Dictionary<string, object?>(publication) { ["steps"] = "Try a different procedure" };
            AssertError(await CallAsync(a, publish.Name, changed, token), "request_conflict");
            var unsafePublication = new Dictionary<string, object?>(publication)
                { ["steps"] = "Read token=placeholder-private-value", ["requestKey"] = "unsafe_kafka" };
            AssertError(await CallAsync(a, publish.Name, unsafePublication, token), "unsafe_content");
            var invalidEnvironment = new Dictionary<string, object?>(publication)
                { ["applicability"] = new string('x', 501), ["requestKey"] = "invalid_environment" };
            AssertError(await CallAsync(a, publish.Name, invalidEnvironment, token), "invalid_argument");

            // A caller in another project can use the same symbolic request key without taking over A's card.
            Assert.Equal(1, Data(await CallAsync(b, publish.Name, Procedure("Redis eviction triage"), token))
                .GetProperty("Revision").GetInt64());
            var found = Assert.Single((await DiscoverAsync(b, "Kafka", token)).EnumerateArray());
            var discovered = found.GetProperty("Procedure");
            Assert.Equal("Kafka lag triage", discovered.GetProperty("Goal").GetString());
            Assert.Equal("caller_reported_unverified", found.GetProperty("EvidenceTrust").GetString());
            Assert.Empty((await DiscoverAsync(foreign, "Kafka", token)).EnumerateArray());
            Assert.Single((await DiscoverAsync(a, "Redis", token)).EnumerateArray());
            Assert.Single((await DiscoverAsync(b, "Legacy broker", token)).EnumerateArray());

            var update = Procedure("Invalid overwrite");
            update["procedureRef"] = discovered.GetProperty("ProcedureRef").GetString();
            update["expectedRevision"] = 1;
            update["runbookRef"] = null;
            AssertError(await CallAsync(b, "memory_procedure", update, token), "reference_unavailable");
            Assert.Single((await DiscoverAsync(b, "Kafka", token)).EnumerateArray());
            Assert.Empty((await repoB.KnowledgeProcedureDiscoveryAsync("Kafka", "dev", [])).Data!);
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }

    /// <summary>Publishes a real two-call recipe, resolves its bindings and checks both library boundaries.</summary>
    [Fact]
    public async Task RoundTripsAndReusesTypedMcpChain()
    {
        var path = Path.Combine(Path.GetTempPath(), "agmemory-chain-wire-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = LocalAgMemoryMcpConfiguration.Create(path, "agent-a", "tenant", "repo-a");
            var second = LocalAgMemoryMcpConfiguration.Create(path, "agent-b", "tenant", "repo-b");
            var otherTenant = LocalAgMemoryMcpConfiguration.Create(path, "agent-c", "other-tenant", "repo-c");
            var legacyProfile = KnowledgeProfileIdentity.GetKnowledge(path, first.Actor, first.Scope, first.KnowledgeTeamId);
            var legacy = new KnowledgeService(new KnowledgeFileStore(path), legacyProfile);
            McpChainStep[] legacySteps = [new("find", "memory_context", new() { ["query"] = "input.query" })];
            await legacy.UpsertProcedureAsync(new("legacy-template", 1, "Legacy archive lookup", [], "dev",
                "Read access", McpChainTemplate.Encode(legacySteps), "Check the result", null, DateTimeOffset.UtcNow), 0, "legacy_template");

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var token = deadline.Token;
            await using var a = await ConnectAsync(first, token);
            await using var b = await ConnectAsync(second, token);
            await using var foreign = await ConnectAsync(otherTenant, token);
            var capabilities = Data(await CallAsync(a, "knowledge_capabilities", [], token));
            var operations = capabilities.GetProperty("Operations").EnumerateArray().Select(item => item.GetString());
            Assert.Contains("memory_mcp_chain_save", operations);
            Assert.Contains("memory_mcp_chains", operations);

            var migrated = Assert.Single(Data(await CallAsync(a, "memory_mcp_chains",
                new() { ["query"] = "archive lookup", ["environment"] = "dev" }, token)).EnumerateArray());
            Assert.Equal(1, migrated.GetProperty("Revision").GetInt64());
            Assert.Equal("memory_context", migrated.GetProperty("Steps")[0].GetProperty("Tool").GetString());

            const string contextTool = "memory_context";
            const string resolveTool = "memory_resolve";
            const string sourceBinding = "find.Data.Items.0.CitationRef";
            McpChainStep[] steps =
            [
                new("find", contextTool, new() { ["query"] = "input.query" }),
                new("resolve", resolveTool, new() { ["citationRef"] = sourceBinding })
            ];
            var template = Procedure("Recheck a memory citation");
            template["steps"] = steps;
            template["library"] = "shared";
            var created = Data(await CallAsync(a, "memory_mcp_chain_save", template, token));
            var replay = Data(await CallAsync(a, "memory_mcp_chain_save", template, token));
            Assert.Equal(1, created.GetProperty("Revision").GetInt64());
            Assert.Equal(1, replay.GetProperty("Revision").GetInt64());
            var changed = new Dictionary<string, object?>(template) { ["verification"] = "Check a different output" };
            AssertError(await CallAsync(a, "memory_mcp_chain_save", changed, token), "request_conflict");

            var ordinary = Procedure("Ordinary citation procedure");
            ordinary["requestKey"] = "text_only";
            Data(await CallAsync(a, "memory_shared_procedure_publish", ordinary, token));
            var search = new Dictionary<string, object?>
                { ["query"] = "citation", ["environment"] = "dev", ["library"] = "shared", ["limit"] = 1 };
            var found = Assert.Single(Data(await CallAsync(b, "memory_mcp_chains", search, token)).EnumerateArray());
            Assert.Equal("Recheck a memory citation", found.GetProperty("Goal").GetString());
            Assert.Equal("caller_reported_unverified", found.GetProperty("EvidenceTrust").GetString());
            Assert.Empty(Data(await CallAsync(foreign, "memory_mcp_chains", search, token)).EnumerateArray());
            Assert.Empty(Data(await CallAsync(a, "memory_mcp_chains", new(search) { ["library"] = "local" }, token)).EnumerateArray());

            // Execute the known read-only fixture calls explicitly as the client, with fresh arguments.
            const string fixture = "Synthetic tool sequence receipt";
            await CallAsync(b, "memory_remember", new() { ["content"] = fixture }, token);
            var saved = found.GetProperty("Steps");
            Assert.Equal(contextTool, saved[0].GetProperty("Tool").GetString());
            Assert.Equal("input.query", saved[0].GetProperty("Arguments").GetProperty("query").GetString());
            var firstResult = Data(await CallAsync(b, contextTool, new() { ["query"] = "tool sequence receipt" }, token));
            var citation = Assert.Single(firstResult.GetProperty("Items").EnumerateArray()).GetProperty("CitationRef").GetString();
            Assert.Equal(resolveTool, saved[1].GetProperty("Tool").GetString());
            Assert.Equal(sourceBinding, saved[1].GetProperty("Arguments").GetProperty("citationRef").GetString());
            var secondResult = Data(await CallAsync(b, resolveTool, new() { ["citationRef"] = citation }, token));
            Assert.Equal(fixture, secondResult.GetProperty("Content").GetString());

            var invalid = new Dictionary<string, object?>(template) { ["library"] = "local", ["steps"] = new[] { steps[1], steps[0] } };
            AssertError(await CallAsync(a, "memory_mcp_chain_save", invalid, token), "invalid_argument");
            invalid["steps"] = new[] { steps[0] with { Arguments = new() { ["query"] = "concrete-value" } } };
            AssertError(await CallAsync(a, "memory_mcp_chain_save", invalid, token), "invalid_argument");

            var local = new Dictionary<string, object?>(template) { ["library"] = "local" };
            var localSaved = Data(await CallAsync(a, "memory_mcp_chain_save", local, token));
            var localMatch = Assert.Single(Data(await CallAsync(a, "memory_mcp_chains",
                new(search) { ["library"] = "local" }, token)).EnumerateArray());
            Assert.Equal(1, localMatch.GetProperty("Revision").GetInt64());
            local["procedureRef"] = localSaved.GetProperty("ProcedureRef").GetString();
            local["expectedRevision"] = 1;
            local["requestKey"] = "update_chain";
            Assert.Equal(2, Data(await CallAsync(a, "memory_mcp_chain_save", local, token)).GetProperty("Revision").GetInt64());
            Assert.Empty(Data(await CallAsync(b, "memory_mcp_chains", new(search) { ["library"] = "local" }, token)).EnumerateArray());
            local["library"] = "shared";
            AssertError(await CallAsync(a, "memory_mcp_chain_save", local, token), "invalid_argument");
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }

    private static Dictionary<string, object?> Procedure(string goal) => new()
    {
        ["goal"] = goal, ["aliases"] = Array.Empty<string>(), ["applicability"] = "dev",
        ["preconditions"] = "Read access", ["steps"] = "Read the lag", ["verification"] = "Check lag units",
        ["requestKey"] = "triage"
    };

    private static async Task<JsonElement> DiscoverAsync(McpClient client, string query, CancellationToken token) =>
        Data(await CallAsync(client, "memory_shared_procedure_discovery", new()
        {
            ["query"] = query, ["environment"] = "dev", ["capabilities"] = Array.Empty<string>()
        }, token));

    private static async Task<JsonElement> CallAsync(McpClient client, string name, Dictionary<string, object?> arguments,
        CancellationToken token)
    {
        var response = await client.CallToolAsync(name, arguments, cancellationToken: token);
        var content = Assert.IsType<TextContentBlock>(Assert.Single(response.Content));
        Assert.False(response.IsError is true, $"{name}: {content.Text}");
        using var json = JsonDocument.Parse(content.Text);
        return json.RootElement.Clone();
    }

    private static JsonElement Data(JsonElement response)
    {
        Assert.Equal(JsonValueKind.Null, response.GetProperty("Error").ValueKind);
        return response.GetProperty("Data");
    }

    private static void AssertError(JsonElement response, string code) =>
        Assert.Equal(code, response.GetProperty("Error").GetProperty("Code").GetString());

    /// <summary>Starts an ordinary project client with isolated configuration and activity storage.</summary>
    private static Task<McpClient> ConnectAsync(LocalAgMemoryMcpConfiguration config, CancellationToken token)
    {
        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        environment[LocalAgMemoryMcpConfiguration.StoragePathVariable] = config.StoragePath;
        environment["AGMEMORY_DATA_DIR"] = Path.Combine(config.StoragePath, ".library-activity");
        environment[LocalAgMemoryMcpConfiguration.ActorIdVariable] = config.Actor.Value;
        environment[LocalAgMemoryMcpConfiguration.TenantIdVariable] = config.Scope.TenantId.Value;
        environment[LocalAgMemoryMcpConfiguration.ProjectIdVariable] = config.Scope.ProjectId!.Value.Value;
        if (config.KnowledgeTeamId is { } team) environment[LocalAgMemoryMcpConfiguration.KnowledgeTeamIdVariable] = team;
        var transport = new StdioClientTransport(new()
        {
            Name = "shared-library", Command = "dotnet",
            Arguments = [typeof(LocalAgMemoryMcpRuntime).Assembly.Location],
            InheritEnvironmentVariables = false, EnvironmentVariables = environment
        });
        return McpClient.CreateAsync(transport, cancellationToken: token);
    }
}
