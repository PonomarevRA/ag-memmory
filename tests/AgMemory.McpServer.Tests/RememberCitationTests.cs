using System.Text.Json;
using AgMemory.Contracts;
using AgMemory.McpServer;
using AgMemory.Storage.LanceDb;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace AgMemory.McpServer.Tests;

/// <summary>Exercises the optional write receipt using a fresh synthetic store per test.</summary>
public sealed class RememberCitationTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "agmemory-citation-" + Guid.NewGuid().ToString("N"));
    private const string Content = "Synthetic deployment completed in disposable test.";

    /// <summary>Checks discovery, the legacy response, and direct classification across a real MCP connection.</summary>
    [Fact]
    public async Task StdioReturnsAnOptionalCitationThatMetadataAcceptsWithoutRecall()
    {
        var environment = StdioClientTransportOptions.GetDefaultEnvironmentVariables();
        environment[LocalAgMemoryMcpConfiguration.StoragePathVariable] = _path;
        environment["AGMEMORY_DATA_DIR"] = Path.Combine(_path, ".activity-data");
        environment[LocalAgMemoryMcpConfiguration.ActorIdVariable] = "test-agent";
        environment[LocalAgMemoryMcpConfiguration.TenantIdVariable] = "test-tenant";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var transport = new StdioClientTransport(new()
        {
            Name = "write-citation-test", Command = "dotnet", Arguments = [typeof(LocalAgMemoryMcpRuntime).Assembly.Location],
            InheritEnvironmentVariables = false, EnvironmentVariables = environment
        });
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: deadline.Token);
        var tools = await client.ListToolsAsync(cancellationToken: deadline.Token);
        var schema = Assert.Single(tools, tool => tool.Name == "memory_remember").JsonSchema;
        Assert.True(schema.GetProperty("properties").TryGetProperty("includeCitation", out _));
        var capabilities = await CallAsync(client, "memory_capabilities", new(), deadline.Token);
        Assert.True(capabilities.GetProperty("Data").GetProperty("SupportsRememberCitation").GetBoolean());

        var legacy = await CallAsync(client, "memory_remember", new() { ["content"] = "Legacy receipt." }, deadline.Token);
        Assert.Equal("{\"Outcome\":\"Created\"}", legacy.GetRawText());
        var request = new Dictionary<string, object?>
        {
            ["content"] = Content, ["memoryType"] = "Outcome", ["includeCitation"] = true
        };
        var result = await CallAsync(client, "memory_remember", request, deadline.Token);
        Assert.Equal("Created", result.GetProperty("Outcome").GetString());
        Assert.Equal(1, result.GetProperty("Revision").GetInt64());
        Assert.Equal(3, result.EnumerateObject().Count());
        var metadata = await CallAsync(client, "memory_metadata", new()
        {
            ["citationRef"] = result.GetProperty("CitationRef").GetString(), ["knowledgeClass"] = "Experience",
            ["applicability"] = "Test deployment", ["requestKey"] = "classify_test"
        }, deadline.Token);
        Assert.Equal(JsonValueKind.Null, metadata.GetProperty("Error").ValueKind);
        request["includeCitation"] = false;
        var replay = await CallAsync(client, "memory_remember", request, deadline.Token);
        Assert.Equal("{\"Outcome\":\"IdempotencyReplay\"}", replay.GetRawText());
    }

    /// <summary>Reinforcement invalidates the first citation. Replays may cite only an active current revision.</summary>
    [Fact]
    public async Task ReplayTracksReinforcementButCannotCiteARetractedSource()
    {
        await using var runtime = CreateRuntime();
        var first = await runtime.RememberAsync(Content, "Outcome", .6, .8, null, true, default);
        var second = await runtime.RememberAsync(Content, "Outcome", .7, .8, null, true, default);
        Assert.Equal("Reinforced", second.Outcome);
        Assert.Equal(2, second.Revision);
        var stale = await runtime.KnowledgeMetadataAsync(first.CitationRef!, "Experience", "Test", "stale_test");
        Assert.Equal("reference_unavailable", stale.Error!.Code);

        var replay = await runtime.RememberAsync(Content, "Outcome", .6, .8, null, true, default);
        Assert.Equal("IdempotencyReplay", replay.Outcome);
        Assert.Equal(second.Revision, replay.Revision);
        var resolved = await runtime.AgentResolveAsync(replay.CitationRef!, default);
        Assert.Equal(Content, resolved.Data!.Content);
        var removed = await runtime.AgentCorrectAsync(replay.CitationRef!, replay.Revision!.Value, "retract_test", null, default);
        Assert.Null(removed.Error);
        var retracted = await runtime.RememberAsync(Content, "Outcome", .6, .8, null, true, default);
        Assert.Equal("IdempotencyReplay", retracted.Outcome);
        Assert.Null(retracted.CitationRef);
        Assert.Null(retracted.Revision);
    }

    /// <summary>Another actor cannot use the encrypted receipt even when both share one store and tenant.</summary>
    [Fact]
    public async Task OtherActorCannotUseWriteCitation()
    {
        await using var issuer = CreateRuntime();
        var receipt = await issuer.RememberAsync(Content, "Outcome", .6, .8, null, true, default);
        Assert.NotNull(receipt.CitationRef);
        await using var other = CreateRuntime("foreign-agent");
        var result = await other.KnowledgeMetadataAsync(receipt.CitationRef, "Experience", "Test", "other_test");
        Assert.Equal("reference_unavailable", result.Error!.Code);
    }

    /// <summary>Replaying a successful write after expiry must not revive it or issue a usable token.</summary>
    [Fact]
    public async Task ExpiredReplayKeepsOnlyTheOriginalOutcome()
    {
        await using var runtime = CreateRuntime();
        var first = await runtime.RememberAsync(Content, "Outcome", .6, .8, null, true, default);
        Assert.NotNull(first.CitationRef);
        var scopes = new AuthorizedScopeSet([new ScopeSelector(new MemoryScope(new("test-tenant")))]);
        await using (var store = new LanceDbMemoryStore(new(_path)))
        {
            var source = Assert.Single(await store.ListAsync(scopes, default));
            await using var transaction = await store.BeginTransactionAsync(default);
            var expired = source with { ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1) };
            var write = await transaction.WriteRecordAsync(scopes, expired, source.Version, default);
            Assert.True(write.Applied);
            await transaction.CommitAsync(default);
        }

        var replay = await runtime.RememberAsync(Content, "Outcome", .6, .8, null, true, default);
        Assert.Equal("IdempotencyReplay", replay.Outcome);
        Assert.Null(replay.CitationRef);
        Assert.Null(replay.Revision);
        Assert.Equal(0, (await runtime.GetStatusAsync(default)).ActiveMemoryCount);
    }

    /// <summary>An unreadable reference key must not turn a committed write into an apparent failure.</summary>
    [Fact]
    public async Task MissingCitationPreservesSuccessfulWrite()
    {
        Directory.CreateDirectory(_path);
        await File.WriteAllBytesAsync(Path.Combine(_path, ".agmemory-agent-key"), [1]);
        await using var runtime = CreateRuntime();
        var tools = new AgMemoryTools(runtime);
        var response = await tools.RememberAsync(Content, "Outcome", includeCitation: true);
        Assert.Equal("{\"Outcome\":\"Created\"}", response);
        Assert.Equal(1, (await runtime.GetStatusAsync(default)).ActiveMemoryCount);
    }

    /// <summary>Reads either legacy JSON or a v2 envelope from a successful stdio result.</summary>
    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> arguments,
        CancellationToken token)
    {
        var response = await client.CallToolAsync(tool, arguments, cancellationToken: token);
        Assert.NotEqual(true, response.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(response.Content));
        using var json = JsonDocument.Parse(text.Text);
        return json.RootElement.Clone();
    }

    private LocalAgMemoryMcpRuntime CreateRuntime(string actor = "test-agent") =>
        new(LocalAgMemoryMcpConfiguration.Create(_path, actor, "test-tenant"));

    public void Dispose()
    {
        if (Directory.Exists(_path)) Directory.Delete(_path, recursive: true);
    }
}
