using System.Text.Json;
using AgMemory.Core;
using AgMemory.Storage.LanceDb;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AgMemory.McpServer.Tests;

/// <summary>Exercise both real byte limits over stdio using valid multibyte procedure fields.</summary>
public sealed class KnowledgeDocumentCapacityTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "agmemory-doc-" + Guid.NewGuid().ToString("N"));
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromMinutes(3));
    private static readonly string LongField = new('я', 1000);
    private static readonly string[] LongLines = Enumerable.Repeat(LongField, 12).ToArray();

    /// <summary>Reject an oversized aggregate without changing either the last receipt or the visible profile.</summary>
    [Fact]
    public async Task JournalStateLimitPreservesLastReceiptAndReadableProcedures()
    {
        await using var client = await StartAsync();
        var profile = await ProfileAsync(client);
        for (var i = 1; i <= 36; i++) Assert.Null((await ProcedureAsync(client, i, true)).Error);
        var journal = new KnowledgeJournalStore(_path);
        var receipt = await journal.ReadRequestAsync(profile, "p36", _deadline.Token);
        Assert.NotNull(receipt);
        var used = CommittedStateBytes(profile);
        var result = await ProcedureAsync(client, 37, true);
        AssertCapacity(result, new("journal_state_bytes", "knowledge_profile", used, 8 * 1024 * 1024),
            "reduce_payload_or_expand_profile_capacity");

        Assert.Equal(used, CommittedStateBytes(profile));
        Assert.Null(await journal.ReadRequestAsync(profile, "p37", _deadline.Token));
        Assert.Equal(36, (await journal.ReadProjectionAsync(profile, [], _deadline.Token)).Procedures.Count);
        Assert.NotNull((await ProcedureAsync(client, 36, true)).Data);
        Assert.Equal(receipt, await journal.ReadRequestAsync(profile, "p36", _deadline.Token));
        Assert.Equal(new KnowledgeJournalStatus(36, 36, 36), await journal.ReadStatusAsync(profile, _deadline.Token));
    }

    /// <summary>A refused sidecar replacement has no temporary file, partial data or new version.</summary>
    [Fact]
    public async Task AnnotationLimitPreservesLastDocumentAndFacetReplay()
    {
        await using var client = await StartAsync();
        var profile = await ProfileAsync(client);
        var references = new List<string>();
        for (var i = 1; i <= 30; i++)
            references.Add((await ProcedureAsync(client, i, false)).Data!.ProcedureRef);
        for (var i = 0; i < 29; i++) Assert.Null((await FacetsAsync(client, references[i], i)).Error);
        var directory = Path.Combine(_path, ".agmemory-annotations");
        var path = Assert.Single(Directory.GetFiles(directory, "*.json"));
        var before = await File.ReadAllBytesAsync(path, _deadline.Token);
        var result = await FacetsAsync(client, references[29], 29);
        AssertCapacity(result, new("annotation_bytes", "annotation_profile", before.LongLength, 4 * 1024 * 1024),
            "reduce_payload_or_expand_annotation_capacity");

        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        Assert.Equal(before, await File.ReadAllBytesAsync(path, _deadline.Token));
        var state = await new KnowledgeAnnotationStore(_path).ReadAsync(profile, _deadline.Token);
        Assert.Equal(29, state.Version);
        Assert.Equal(29, state.ProcedureFacets.Count);
        Assert.NotNull((await FacetsAsync(client, references[28], 28)).Data);
        Assert.Equal(before, await File.ReadAllBytesAsync(path, _deadline.Token));
    }

    /// <summary>Both publication tools must name the full shared library while the caller's profile stays empty.</summary>
    [Fact]
    public async Task SharedPublicationsDoNotReportCallerOrReceiptCapacity()
    {
        await using var client = await StartAsync();
        var arguments = new Dictionary<string, object?>
        {
            ["goal"] = "test", ["aliases"] = Array.Empty<string>(), ["applicability"] = "dev",
            ["preconditions"] = "ready", ["steps"] = "look", ["verification"] = "done"
        };
        for (var i = 1; i <= 1024; i++)
        {
            arguments["requestKey"] = $"pub{i}";
            Assert.Null((await CallAsync<KnowledgeProcedureView>(client, "memory_shared_procedure_publish", arguments)).Error);
        }
        var expected = new CapacityFailure("procedures", "shared_procedure_profile", 1024, 1024) { Library = "shared" };
        arguments["requestKey"] = "pub1025";
        AssertCapacity(await CallAsync<KnowledgeProcedureView>(client, "memory_shared_procedure_publish", arguments),
            expected, "review_collection_capacity");
        arguments["requestKey"] = "pub1024";
        Assert.NotNull((await CallAsync<KnowledgeProcedureView>(client, "memory_shared_procedure_publish", arguments)).Data);
        arguments["steps"] = new McpChainStep[] { new("find", "memory_context", new() { ["query"] = "input.query" }) };
        arguments["requestKey"] = "new_chain";
        arguments["library"] = "shared";
        AssertCapacity(await CallAsync<McpChainView>(client, "memory_mcp_chain_save", arguments),
            expected, "review_collection_capacity");

        var journal = new KnowledgeJournalStore(_path);
        var profile = await ProfileAsync(client);
        Assert.Empty((await journal.ReadProjectionAsync(profile, [], _deadline.Token)).Procedures);
        Assert.Equal(1024, await journal.CountNamespaceRequestsAsync(profile, _deadline.Token));
        arguments["library"] = "local";
        Assert.NotNull((await CallAsync<McpChainView>(client, "memory_mcp_chain_save", arguments)).Data);
    }

    /// <summary>Compare error counts against committed UTF-8 bytes rather than input characters or temporary data.</summary>
    private long CommittedStateBytes(string profile)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_path, ".agmemory-knowledge", "knowledge-v2.sqlite"),
            Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT length(CAST(json AS BLOB)) FROM states WHERE profile=$profile";
        command.Parameters.AddWithValue("$profile", profile);
        return Assert.IsType<long>(command.ExecuteScalar());
    }

    private static void AssertCapacity<T>(AgentResponse<T> result, CapacityFailure failure, string action)
    {
        Assert.Null(result.Data);
        Assert.Equal("capacity_exceeded", result.Error!.Code);
        Assert.False(result.Error.Retryable);
        Assert.Equal(failure, result.Error.Capacity);
        Assert.Equal(action, result.Error.Action);
    }

    private async Task<string> ProfileAsync(McpClient client) =>
        (await CallAsync<JsonElement>(client, "knowledge_capabilities", new())).Data.GetProperty("KnowledgeProfileRef").GetString()!;

    private Task<AgentResponse<KnowledgeProcedureView>> ProcedureAsync(McpClient client, int index, bool large)
    {
        var text = large ? LongField : "test";
        return CallAsync<KnowledgeProcedureView>(client, "memory_procedure", new()
        {
            ["procedureRef"] = null, ["expectedRevision"] = 0, ["goal"] = text, ["applicability"] = text,
            ["preconditions"] = text, ["verification"] = text, ["steps"] = large ? new string('я', 3000) : text,
            ["aliases"] = large ? LongLines : Array.Empty<string>(), ["runbookRef"] = null, ["requestKey"] = $"p{index}"
        });
    }

    private Task<AgentResponse<KnowledgeProcedureDiscoveryView>> FacetsAsync(McpClient client, string reference, int index) =>
        CallAsync<KnowledgeProcedureDiscoveryView>(client, "memory_procedure_facets", new()
        {
            ["procedureRef"] = reference, ["environmentFamily"] = "local", ["requiredCapabilities"] = Array.Empty<string>(),
            ["preconditions"] = LongLines, ["transferWarnings"] = LongLines, ["requestKey"] = $"f{index}"
        });

    /// <summary>Call the wire tool and inspect its structured error separately from MCP transport failures.</summary>
    private async Task<AgentResponse<T>> CallAsync<T>(McpClient client, string name, Dictionary<string, object?> arguments)
    {
        var response = await client.CallToolAsync(name, arguments, cancellationToken: _deadline.Token);
        Assert.NotEqual(true, response.IsError);
        var content = Assert.IsType<TextContentBlock>(Assert.Single(response.Content));
        return JsonSerializer.Deserialize<AgentResponse<T>>(content.Text!)!;
    }

    /// <summary>Keep both knowledge and activity data under this test's disposable private directory.</summary>
    private async Task<McpClient> StartAsync()
    {
        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        environment[LocalAgMemoryMcpConfiguration.StoragePathVariable] = _path;
        environment["AGMEMORY_DATA_DIR"] = Path.Combine(_path, ".activity-data");
        environment[LocalAgMemoryMcpConfiguration.ActorIdVariable] = "capacity-actor";
        environment[LocalAgMemoryMcpConfiguration.TenantIdVariable] = "capacity-tenant";
        var transport = new StdioClientTransport(new()
        {
            Name = "knowledge-document", Command = "dotnet", Arguments = [typeof(LocalAgMemoryMcpRuntime).Assembly.Location],
            InheritEnvironmentVariables = false, EnvironmentVariables = environment
        });
        return await McpClient.CreateAsync(transport, cancellationToken: _deadline.Token);
    }

    public void Dispose()
    {
        _deadline.Dispose();
        if (Directory.Exists(_path)) Directory.Delete(_path, recursive: true);
    }
}
