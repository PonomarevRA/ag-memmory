using System.Net;
using System.Text.Json;
using AgMemory.Contracts;
using AgMemory.McpServer;
using AgMemory.Storage.LanceDb;
using AgMemory.Web.Features.Knowledge;
using AgMemory.Web.Features.MemoryGraph;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace AgMemory.Web.Tests;

/// <summary>Checks fixed-profile browser projection and denial before storage initialization.</summary>
public sealed class KnowledgeEndpointTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "agmemory-knowledge-web-" + Guid.NewGuid().ToString("N"));

    /// <summary>Denied environments and addresses never initialize a configured storage root.</summary>
    [Theory]
    [InlineData(false, "127.0.0.1")]
    [InlineData(true, "203.0.113.12")]
    public async Task DeniedAccess_DoesNotInitializeStorage(bool development, string address)
    {
        var feature = new LocalKnowledgeFeature(Options(), _path);
        var context = Context(address);
        var result = await KnowledgeEndpoint.HandleAsync(context, new Environment(development), feature, default);
        await result.ExecuteAsync(context);
        Assert.Contains("unavailable", ReadBody(context));
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        Assert.False(Directory.Exists(_path));
    }

    /// <summary>Web imports the exact authority profile and returns only the approved public projection.</summary>
    [Fact]
    public async Task ConfiguredProfile_ReadsProceduresAndAggregatesWithoutIdentifiers()
    {
        var options = Options();
        var config = options.TryCreate(_path)!;
        var profile = KnowledgeProfileIdentity.Get(config.StoragePath, config.Actor, config.Scope);
        var store = new KnowledgeFileStore(config.StoragePath);
        var state = new KnowledgeState { Version = 1 };
        state.Procedures.Add("secret-procedure-key", new("secret-procedure-key", 1, "Download logs", [], "local", "access", "fetch logs", "check checksum", "private-runbook-url", DateTimeOffset.UnixEpoch));
        state.Applications.Add("secret-application", new("secret-application", "secret-procedure-key", 1, "local", ProcedureApplicationOutcome.ReportedSuccess, "reported", DateTimeOffset.UnixEpoch));
        state.Metadata.Add("secret-source", new("secret-source", 1, KnowledgeClass.Procedure, FoundationStatus.None, "local", null));
        Assert.True(await store.CompareExchangeAsync(profile, 0, state, default));
        var context = Context("::1");
        var result = await KnowledgeEndpoint.HandleAsync(context, new Environment(true), new(options, _path), default);
        await result.ExecuteAsync(context);
        var json = ReadBody(context);
        Assert.Contains("Download logs", json);
        Assert.Contains("ReportedSuccess", json);
        Assert.DoesNotContain("secret-", json);
        Assert.DoesNotContain("private-runbook-url", json);
        Assert.DoesNotContain(config.StoragePath, json);
        Assert.DoesNotContain(profile, json);
        Assert.Equal(1, (await new KnowledgeJournalStore(config.StoragePath).ReadStatusAsync(profile))!.Version);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.ReadAsync(profile, default));
        using var body = JsonDocument.Parse(json);
        Assert.Equal("available", body.RootElement.GetProperty("status").GetString());
    }

    /// <summary>Identity is stable across reopened key reads and changes with server authority.</summary>
    [Fact]
    public void SharedProfileIdentity_IsStableAndAuthorityBound()
    {
        var scope = new MemoryScope(new("tenant"), null, null, null, null);
        var first = KnowledgeProfileIdentity.Get(_path, new("actor"), scope);
        var authority = JsonSerializer.Serialize(new { Actor = new ActorId("actor"), Scope = scope, StoragePath = _path });
        var expected = Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(
            KnowledgeProfileIdentity.LoadKey(_path), System.Text.Encoding.UTF8.GetBytes(authority)))[..24];
        Assert.Equal(expected, first);
        Assert.Equal(first, KnowledgeProfileIdentity.Get(_path, new("actor"), scope));
        Assert.NotEqual(first, KnowledgeProfileIdentity.Get(_path, new("another-actor"), scope));
        Assert.NotEqual(first, KnowledgeProfileIdentity.Get(_path, new("actor"), scope with { ProjectId = new("project") }));
    }

    /// <summary>A configured team is independent of actor but never of exact scope, store or team; default identity is unchanged.</summary>
    [Fact]
    public async Task LocalTeamIdentityAndWebProjectionRespectBoundaries()
    {
        var scope = new MemoryScope(new("tenant"));
        var team = KnowledgeProfileIdentity.GetKnowledge(_path, new("codex"), scope, "team");
        Assert.Equal(team, KnowledgeProfileIdentity.GetKnowledge(_path, new("cursor"), scope, "team"));
        Assert.NotEqual(team, KnowledgeProfileIdentity.GetKnowledge(_path, new("codex"), scope, "other"));
        Assert.NotEqual(team, KnowledgeProfileIdentity.GetKnowledge(_path, new("codex"), scope with { ProjectId = new("project") }, "team"));
        Assert.NotEqual(team, KnowledgeProfileIdentity.GetKnowledge(Path.Combine(_path, "other"), new("codex"), scope, "team"));
        Assert.Equal(KnowledgeProfileIdentity.Get(_path, new("codex"), scope), KnowledgeProfileIdentity.GetKnowledge(_path, new("codex"), scope, null));
        var options = new MemoryGraphHostOptions { Enabled = true, ActorId = "browser", KnowledgeTeamId = "team", Scope = new() { TenantId = "tenant" }, StoragePath = _path };
        var state = new KnowledgeState { Version = 1 };
        state.Procedures.Add("procedure", new("procedure", 1, "Team runbook", [], "local", "access", "export", "check", null, DateTimeOffset.UtcNow));
        Assert.True(await new KnowledgeFileStore(_path).CompareExchangeAsync(team, 0, state, default));
        var response = await new LocalKnowledgeFeature(options, _path).ReadAsync(default);
        Assert.Equal("Team runbook", Assert.Single(response.Procedures).Goal);
        Assert.Throws<ArgumentException>(() => KnowledgeProfileIdentity.GetKnowledge(_path, new("actor"), scope, " "));
        Assert.Throws<ArgumentException>(() => KnowledgeProfileIdentity.GetKnowledge(_path, new("actor"), scope, new string('x', 101)));
        var invalid = new MemoryGraphHostOptions { Enabled = true, ActorId = "actor", KnowledgeTeamId = " ", Scope = new() { TenantId = "tenant" } };
        Assert.False(new LocalKnowledgeFeature(invalid, _path).IsConfigured);
    }

    /// <summary>Only current active exact-scope revisions receive utility cards; empty samples remain unknown.</summary>
    [Fact]
    public async Task CurrentSourceCards_RejectStaleExpiredInactiveAndForeignContent_AndKeepWindowsIndependent()
    {
        var now = DateTimeOffset.UtcNow;
        var scope = new MemoryScope(new("tenant"));
        var state = new KnowledgeState();
        var records = new Dictionary<string, MemoryRecord>();
        foreach (var id in new[] { "current", "stale", "expired", "inactive", "foreign", "missing" })
        {
            state.Metadata.Add(id, new(id, 1, KnowledgeClass.Knowledge, FoundationStatus.None, "local", null));
            records.Add(id, new(new(id), scope, MemoryRecordType.Fact, MemoryLifecycleStatus.Active, "safe preview", null,
                .5, .5, 4, now, now, 1, [], new("test", null, null, null, null, null, null, []), null, null, id));
        }
        records["stale"] = records["stale"] with { Version = 2 };
        records["expired"] = records["expired"] with { ExpiresAt = now };
        records["inactive"] = records["inactive"] with { Status = MemoryLifecycleStatus.Invalid };
        records["foreign"] = records["foreign"] with { Scope = new(new("another-tenant")) };
        records.Remove("missing");
        foreach (var id in new[] { "stale", "expired", "inactive", "foreign", "missing" })
        {
            var receipt = "incorrect-" + id;
            state.Presentations.Add(receipt, new(receipt, id, 1, "task", now, now.AddDays(1)));
            state.Feedback.Add(receipt, new(receipt, "task", KnowledgeFeedbackKind.Incorrect, 1, now));
        }
        state.Presentations.Add("recent", new("recent", "current", 1, "task", now.AddDays(-2), now.AddDays(1)));
        state.Feedback.Add("recent", new("recent", "task", KnowledgeFeedbackKind.Helpful, 1, now.AddDays(-2)));
        state.Presentations.Add("old", new("old", "current", 1, "other", now.AddDays(-9), now.AddDays(-8)));
        state.Feedback.Add("old", new("old", "other", KnowledgeFeedbackKind.Harmful, 1, now.AddDays(-9)));
        var cards = LocalKnowledgeFeature.ReadSources(state, scope, records, now);
        var card = Assert.Single(cards);
        Assert.Equal("L11", card.Class);
        Assert.Null(card.Windows[0].Utility);
        Assert.Equal(0, card.Windows[0].RatingSampleSize);
        Assert.Equal(1, card.Windows[1].RatingSampleSize);
        Assert.Equal(2, card.Windows[2].RatingSampleSize);
        Assert.Equal(.5, card.Windows[2].Utility);
        Assert.DoesNotContain("current", JsonSerializer.Serialize(card));
        var store = new KnowledgeFileStore(_path);
        var journal = new KnowledgeJournalStore(_path);
        var current = new Dictionary<string, long> { ["current"] = 1, ["stale"] = 2 };
        Assert.True(await store.CompareExchangeAsync("before", 0, state with { Version = 1 }, default));
        var before = await journal.ReadOverviewAsync("before", current, 0, 50, default);
        Assert.Empty(before.Usage.ReviewReasons);
        Assert.Equal(1, before.Usage.CurrentClassified);
        Assert.Equal(6, before.Usage.StoredMetadata);
        state.Presentations.Add("current-incorrect", new("current-incorrect", "current", 1, "third", now, now.AddDays(1)));
        state.Feedback.Add("current-incorrect", new("current-incorrect", "third", KnowledgeFeedbackKind.Incorrect, 1, now));
        Assert.True(await store.CompareExchangeAsync("after", 0, state with { Version = 1 }, default));
        var after = await journal.ReadOverviewAsync("after", current, 0, 50, default);
        Assert.Equal(1, after.Usage.ReviewReasons["reported_content_issue"]);
    }

    /// <summary>Use one real journal and exact scope for MCP and Web. Review proposals on the final page must count on page one.</summary>
    [Fact]
    public async Task SecondPageAndMcpReviewAgreeAfterAStaleSourceIsSkipped()
    {
        var options = Options();
        var config = options.TryCreate(_path)!;
        var mcpConfig = LocalAgMemoryMcpConfiguration.Create(config.StoragePath, config.Actor.Value, config.Scope.TenantId.Value);
        await using var runtime = new LocalAgMemoryMcpRuntime(mcpConfig);
        var tools = new AgMemoryTools(runtime);
        var citations = new Dictionary<string, string>();
        for (var index = 0; index < 52; index++)
        {
            var content = $"Synthetic catalogue item {index}.";
            using var receipt = JsonDocument.Parse(await tools.RememberAsync(content, "Outcome", includeCitation: true));
            var citation = receipt.RootElement.GetProperty("CitationRef").GetString()!;
            citations.Add(content, citation);
            Assert.Null((await runtime.KnowledgeMetadataAsync(citation, "Experience", "fixture", $"classify_{index}")).Error);
        }
        Assert.Null((await runtime.AgentCorrectAsync(citations.Values.First(), 1, "withdraw", null, default)).Error);
        var feature = new LocalKnowledgeFeature(options, _path);
        var last = await feature.ReadAsync(default, offset: 50);
        var final = Assert.Single(last.Sources);
        var shown = await runtime.KnowledgePresentAsync(citations[final.Preview], "task", "present");
        Assert.Null((await runtime.KnowledgeFeedbackAsync(shown.Data!.ReceiptRef, "Incorrect", 0, "feedback")).Error);
        var first = await feature.ReadAsync(default);
        var overview = (await runtime.KnowledgeCapabilitiesAsync(true)).Data!.Usage!;
        var proposal = Assert.Single((await runtime.KnowledgeReviewAsync()).Data!);
        Assert.Equal(final.Preview, (await runtime.AgentResolveAsync(proposal.CitationRef, default)).Data!.Content);
        Assert.Equal(50, first.Sources.Count);
        Assert.DoesNotContain(first.Sources, source => source.Preview == final.Preview);
        Assert.True(first.HasMore);
        Assert.Equal(52, first.Usage!.StoredMetadata);
        Assert.Equal(51, first.ClassifiedCount);
        Assert.Equal(1, first.ReviewReasons[proposal.Reason]);
        Assert.Equal(JsonSerializer.Serialize(overview), JsonSerializer.Serialize(first.Usage));
        var context = Context("127.0.0.1");
        context.Request.QueryString = new("?page=2");
        var result = await KnowledgeEndpoint.HandleAsync(context, new Environment(true), feature, default);
        await result.ExecuteAsync(context);
        using var body = JsonDocument.Parse(ReadBody(context));
        Assert.Equal(first.SnapshotVersion, body.RootElement.GetProperty("snapshotVersion").GetInt64());
        Assert.Equal(50, body.RootElement.GetProperty("offset").GetInt32());
        Assert.False(body.RootElement.GetProperty("hasMore").GetBoolean());
        var card = Assert.Single(body.RootElement.GetProperty("sources").EnumerateArray());
        Assert.Equal(final.Preview, card.GetProperty("preview").GetString());
        Assert.Equal(4, card.GetProperty("windows").GetArrayLength());
        Assert.Equal(1, card.GetProperty("windows")[3].GetProperty("presented").GetInt32());
        Assert.Equal(1, body.RootElement.GetProperty("reviewReasons").GetProperty(proposal.Reason).GetInt32());
    }

    /// <summary>
    /// An old link follows the new last page after withdrawal. Explicit offsets retain the empty slice.
    /// The historical vote survives withdrawal but cannot produce a review for the removed source.
    /// </summary>
    [Fact]
    public async Task LastPageRecoversAfterWithdrawalAndPreservesHistory()
    {
        var options = Options();
        var config = options.TryCreate(_path)!;
        await using var runtime = new LocalAgMemoryMcpRuntime(
            LocalAgMemoryMcpConfiguration.Create(config.StoragePath, config.Actor.Value, config.Scope.TenantId.Value));
        var tools = new AgMemoryTools(runtime);
        var citations = new Dictionary<string, string>();
        for (var i = 0; i < 5; i++)
        {
            var text = $"Synthetic source {i}.";
            using var saved = JsonDocument.Parse(await tools.RememberAsync(text, "Outcome", includeCitation: true));
            var citation = saved.RootElement.GetProperty("CitationRef").GetString()!;
            citations.Add(text, citation);
            Assert.Null((await runtime.KnowledgeMetadataAsync(citation, "Experience", "fixture", $"label{i}")).Error);
        }
        var last = await ReadPageAsync(options, "?page=3&limit=2");
        var final = Assert.Single(last.Sources);
        var shown = await runtime.KnowledgePresentAsync(citations[final.Preview], "task", "shown");
        Assert.Null((await runtime.KnowledgeFeedbackAsync(shown.Data!.ReceiptRef, "Incorrect", 0, "incorrect")).Error);
        var voted = await ReadPageAsync(options, "?page=3&limit=2");
        Assert.Equal(4, voted.Offset);
        Assert.Equal(final.Preview, Assert.Single(voted.Sources).Preview);
        Assert.Equal(1, voted.ReviewReasons["reported_content_issue"]);
        Assert.True(voted.SnapshotVersion > last.SnapshotVersion);

        Assert.Null((await runtime.AgentCorrectAsync(citations[final.Preview], 1, "withdraw", null, default)).Error);
        var adjusted = await ReadPageAsync(options, "?page=3&limit=2");
        Assert.Equal(2, adjusted.Offset);
        Assert.False(adjusted.HasMore);
        Assert.Equal(2, adjusted.Sources.Count);
        Assert.DoesNotContain(adjusted.Sources, source => source.Preview == final.Preview);
        Assert.Equal(5, adjusted.Usage!.StoredMetadata);
        Assert.Equal(4, adjusted.Usage.CurrentMetadata);
        Assert.Equal(1, adjusted.PresentationCount);
        Assert.Equal(1, adjusted.Feedback["Incorrect"]);
        Assert.Empty(adjusted.ReviewReasons);
        var slice = await ReadPageAsync(options, "?offset=4&limit=2");
        Assert.Equal(4, slice.Offset);
        Assert.Empty(slice.Sources);
    }

    /// <summary>
    /// A vote can be newer than its presentation. Expiry closes voting but preserves both
    /// events and their independent observation windows when the journal is reopened.
    /// </summary>
    [Fact]
    public async Task ExpiredPresentationRetainsItsVoteInTheAppropriateWindows()
    {
        var options = Options();
        var config = options.TryCreate(_path)!;
        var profile = KnowledgeProfileIdentity.Get(config.StoragePath, config.Actor, config.Scope);
        await using var runtime = new LocalAgMemoryMcpRuntime(
            LocalAgMemoryMcpConfiguration.Create(config.StoragePath, config.Actor.Value, config.Scope.TenantId.Value));
        var tools = new AgMemoryTools(runtime);
        await tools.RememberAsync("Synthetic delayed vote.", "Outcome");
        await using var canonical = new LanceDbMemoryStore(new(config.StoragePath));
        var source = Assert.Single(await canonical.ReadKnowledgeRevisionsAsync(config.Scope, default));
        var store = new KnowledgeJournalStore(config.StoragePath);
        var label = new KnowledgeMetadata(source.Key, source.Value, KnowledgeClass.Experience, FoundationStatus.None, "fixture", null);
        var now = DateTimeOffset.UtcNow;
        var eventTime = now.AddDays(-31);
        var service = new AgMemory.Core.KnowledgeService(store, profile, () => eventTime);
        await service.SetMetadataAsync(label, 0, "classify");
        await service.PresentAsync(source.Key, source.Value, "old", "long_ago");
        eventTime = now.AddDays(-7).AddHours(-1);
        var exposure = await service.PresentAsync(source.Key, source.Value, "recent", "show");
        eventTime = now.AddDays(-7).AddHours(1);
        await service.FeedbackAsync(exposure.Receipt, KnowledgeFeedbackKind.Helpful, 0, "helpful");
        eventTime = now;
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.FeedbackAsync(exposure.Receipt, KnowledgeFeedbackKind.Applied, 0, "expired"));
        Assert.Equal("presentation_unavailable", failed.Message);

        var page = await ReadPageAsync(options, "?page=1");
        Assert.Equal(2, page.PresentationCount);
        Assert.Equal(1, page.Feedback["Helpful"]);
        Assert.Equal(now.AddDays(-7).AddHours(1), page.Usage!.LastMutationUtc);
        var windows = Assert.Single(page.Sources).Windows;
        Assert.Equal([1, 7, 30, 0], windows.Select(item => item.Days));
        Assert.Equal([0, 0, 1, 2], windows.Select(item => item.Presented));
        Assert.Equal([0, 1, 1, 1], windows.Select(item => item.RatingSampleSize));
        Assert.All(windows, item => Assert.Equal(0, item.Applied));
    }

    /// <summary>A procedures-only last page must not repeat sources from earlier pages.</summary>
    [Fact]
    public async Task OversizedPageUsesTheLastProcedureEvenWhenThereAreNoClassifications()
    {
        var options = Options();
        var config = options.TryCreate(_path)!;
        var profile = KnowledgeProfileIdentity.Get(config.StoragePath, config.Actor, config.Scope);
        var state = new KnowledgeState { Version = 1 };
        foreach (var key in new[] { "a", "b", "c" })
            state.Procedures.Add(key, new(key, 1, key, [], "local", "access", "fetch", "check", null, DateTimeOffset.UnixEpoch));
        Assert.True(await new KnowledgeFileStore(config.StoragePath).CompareExchangeAsync(profile, 0, state, default));
        var page = await ReadPageAsync(options, "?page=1073741824&limit=2");
        Assert.Equal(2, page.Offset);
        Assert.Equal("c", Assert.Single(page.Procedures).Goal);
        Assert.Empty(page.Sources);
        Assert.False(page.HasMore);
    }

    /// <summary>Exercise query parsing, the configured exact authority and the browser JSON response together.</summary>
    private async Task<KnowledgeApiResponse> ReadPageAsync(MemoryGraphHostOptions options, string query)
    {
        var context = Context("127.0.0.1");
        context.Request.QueryString = new(query);
        var result = await KnowledgeEndpoint.HandleAsync(context, new Environment(true), new(options, _path), default);
        Assert.IsType<KnowledgeJsonResult>(result);
        await result.ExecuteAsync(context);
        var body = JsonSerializer.Deserialize<KnowledgeApiResponse>(ReadBody(context), JsonSerializerOptions.Web)!;
        Assert.Equal("available", body.Status);
        return body;
    }

    /// <summary>Out-of-range paging arguments are rejected before creation of a storage directory.</summary>
    [Theory]
    [InlineData("?page=0")]
    [InlineData("?limit=51")]
    [InlineData("?offset=-1")]
    [InlineData("?page=2147483647")]
    [InlineData("?page=1073741825&limit=2")]
    [InlineData("?page=1&page=2")]
    [InlineData("?offset=1&offset=2")]
    [InlineData("?limit=0")]
    [InlineData("?page=1&offset=0")]
    public async Task RejectsInvalidPage(string query)
    {
        var context = Context("::1");
        context.Request.QueryString = new(query);
        var result = await KnowledgeEndpoint.HandleAsync(context, new Environment(true), new(Options(), _path), default);
        Assert.Equal(400, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.False(Directory.Exists(_path));
    }

    private MemoryGraphHostOptions Options() => new() { Enabled = true, StoragePath = Path.Combine(_path, "store"), ActorId = "private-actor", Scope = new() { TenantId = "private-tenant" } };
    private static DefaultHttpContext Context(string address)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(address);
        context.Response.Body = new MemoryStream();
        return context;
    }
    private static string ReadBody(HttpContext context) => System.Text.Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());

    /// <summary>Removes only the isolated fixture root.</summary>
    public void Dispose() { if (Directory.Exists(_path)) Directory.Delete(_path, true); }

    private sealed class Environment(bool development) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = development ? Environments.Development : Environments.Production;
        public string ApplicationName { get; set; } = "KnowledgeTests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
