using System.Text.Json;
using AgMemory.Contracts;
using AgMemory.Core;
using AgMemory.Storage.LanceDb;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AgMemory.McpServer.Tests;

/// <summary>Check the actual rejecting resource when several profiles or limits coexist.</summary>
public sealed class KnowledgeQuotaTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "agmemory-quota-" + Guid.NewGuid().ToString("N"));

    private LocalAgMemoryMcpConfiguration Config() =>
        LocalAgMemoryMcpConfiguration.Create(_path, "fixture-actor", "fixture-tenant");

    /// <summary>Filling temporary note profiles must still leave all annotation profile slots available.</summary>
    [Fact]
    public async Task TemporaryNoteAndAnnotationProfilesHaveSeparateLimits()
    {
        var notes = KnowledgeAnnotationStore.ForTemporaryNotes(_path);
        var annotations = new KnowledgeAnnotationStore(_path);
        var actor = new TemporaryNoteParticipant("actor", "client", "chat", "configured", null);
        for (var i = 0; i < 128; i++)
            await new TemporaryNoteService(notes, $"note{i}", TimeProvider.System)
                .CreateAsync("title", "fixture", actor, "create", default);
        await using var runtime = new LocalAgMemoryMcpRuntime(Config());
        var rejected = await runtime.TemporaryNoteCreateAsync("Note", "fixture", "overflow", null, default);
        AssertQuota(rejected.Error, new("note_profiles", "temporary_notes", 128, 128), "wait_for_note_expiry");
        Assert.Empty(Directory.GetFiles(Path.Combine(_path, ".agmemory-annotations"), "*.json"));

        for (var i = 0; i < 128; i++)
            await new KnowledgeClaimService(annotations, $"anno{i}").RecordFacetsAsync(new("proc", 1, "dev", [], [], [], "hash"));
        var reference = await CreateProcedureAsync(runtime);
        var annotation = await runtime.KnowledgeProcedureFacetsAsync(reference, "dev", [], [], [], "new");
        AssertQuota(annotation.Error, new("annotation_profiles", "annotation_namespace", 128, 128), "review_annotation_capacity");
    }

    /// <summary>At a full procedure count an edit can still fail on history or receipts, not on the procedure count.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacementReportsOnlyTheLimitItActuallyCrosses(bool fullHistory)
    {
        var config = Config();
        var store = new KnowledgeJournalStore(_path, false, null, maximumRequests: 2);
        await using var runtime = new LocalAgMemoryMcpRuntime(config, null, store);
        var reference = await CreateProcedureAsync(runtime);
        var profile = KnowledgeProfileIdentity.GetKnowledge(_path, config.Actor, config.Scope, null);
        var state = await store.ReadAsync(profile, default);
        var first = Assert.Single(state.Procedures).Value;
        for (var i = 1; i < 1024; i++)
        {
            var other = first with { Key = $"fixture{i}" };
            state.Procedures.Add(other.Key, other);
            state.ProcedureHistory.Add($"fixture{i}", other);
            state.Occurrences.Add(other.Key, new(other.Key, "family", "problem", "dev", ProblemOccurrenceStatus.Open, first.UpdatedAtUtc));
            state.Applications.Add(other.Key, new(other.Key, first.Key, 1, "dev", ProcedureApplicationOutcome.Partial, "evidence", first.UpdatedAtUtc));
        }
        state.Occurrences.Add("last", new("last", "family", "problem", "dev", ProblemOccurrenceStatus.Open, first.UpdatedAtUtc));
        state.Applications.Add("last", new("last", first.Key, 1, "dev", ProcedureApplicationOutcome.Partial, "evidence", first.UpdatedAtUtc));
        if (fullHistory)
            for (var i = 1024; i < 4096; i++)
                state.ProcedureHistory.Add($"history{i}", first with { Key = "fixture1", Revision = i });
        state.Requests.Add("seed", new("seed", "hash", "fixture", "fixture1", 1, DateTimeOffset.UtcNow));
        Assert.True(await store.CompareExchangeAsync(profile, 1, state with { Version = 2 }, default));

        var create = await runtime.KnowledgeProcedureAsync(null, 0, "new", [], "dev", "ready", "step", "verify", null, "create");
        AssertQuota(create.Error, new("procedures", "profile", 1024, 1024), "review_collection_capacity");
        var replace = await runtime.KnowledgeProcedureAsync(reference, 1, "changed", [], "dev", "ready", "step", "verify", null, "update");
        if (fullHistory)
            AssertQuota(replace.Error, new("procedureHistory", "profile", 4096, 4096), "review_collection_capacity");
        else
            AssertQuota(replace.Error, new("requests", "knowledge_namespace", 2, 2), "expand_receipt_storage");
        var incident = await runtime.KnowledgeOccurrenceAsync("new", "family", "symptom", "dev", "Open", "incident");
        AssertQuota(incident.Error, new("occurrences", "profile", 1024, 1024), "review_collection_capacity");
        var application = await runtime.KnowledgeApplicationAsync("new", reference, "dev", "Partial", "evidence", "application");
        AssertQuota(application.Error, new("applications", "profile", 1024, 1024), "review_collection_capacity");
        Assert.Equal(2, await store.CountRequestsAsync(profile, default));
        Assert.Equal(first.Revision, (await store.ReadAsync(profile, default)).Procedures[first.Key].Revision);
    }

    /// <summary>Record the selected library even when the failing resource is shared across the entire database.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedPublicationPreservesByteAndReceiptScopes(bool fullDevice)
    {
        var store = new KnowledgeJournalStore(_path, false, stage =>
        {
            if (fullDevice && stage == "mutation_before_commit") throw new SqliteException("private fixture", 13);
        }, maximumRequests: 1);
        await using var runtime = new LocalAgMemoryMcpRuntime(Config(), null, store);
        if (!fullDevice) await CreateProcedureAsync(runtime);
        var publish = await runtime.SharedProcedurePublishAsync("one", [], "dev", "ready", "step", "verify", "pub", default);
        var chain = await runtime.SaveMcpChainAsync("two", [], "dev", "ready",
            [new("find", "memory_context", new() { ["query"] = "input.query" })],
            "verify", "chain", "shared", null, 0, default);
        var expected = fullDevice
            ? new CapacityFailure("database_or_device_full", "knowledge_namespace", store.AllocatedBytes, KnowledgeJournalStore.MaximumDatabaseBytes)
            : new CapacityFailure("requests", "knowledge_namespace", 1, 1);
        var action = fullDevice ? "check_disk_and_database_quota" : "expand_receipt_storage";
        AssertQuota(publish.Error, expected with { Library = "shared" }, action);
        AssertQuota(chain.Error, expected with { Library = "shared" }, action);
        Assert.Equal(fullDevice ? 0 : 1, await store.CountNamespaceRequestsAsync("fixture", default));
    }

    /// <summary>Both immutable annotation collections report their own saturated count without a second profile read.</summary>
    [Fact]
    public async Task FullClaimsAndFacetsAreDistinctFromProfilesAndReceipts()
    {
        var config = Config();
        await using var runtime = new LocalAgMemoryMcpRuntime(config);
        var reference = await CreateProcedureAsync(runtime);
        var citation = await runtime.RememberAsync("Synthetic annotation subject.", "Outcome", .6, .8, null, true, default);
        var profile = KnowledgeProfileIdentity.GetKnowledge(_path, config.Actor, config.Scope, null);
        var state = new KnowledgeAnnotationState { Version = 1 };
        for (var i = 0; i < 1024; i++)
        {
            var key = $"entry{i}";
            state.Claims.Add(key, new(key, "hash", "source", 1, "subject", "predicate", "value",
                KnowledgeSourceKind.UserStatement, null, null, null, null, DateTimeOffset.UtcNow, null));
            state.ProcedureFacets.Add(key + ":1", new(key, 1, "dev", [], [], [], "hash"));
        }
        var annotations = new KnowledgeAnnotationStore(_path);
        Assert.True(await annotations.CompareExchangeAsync(profile, 0, state, default));
        var claim = await runtime.KnowledgeClaimAsync(citation.CitationRef!, "subject", "predicate", "value", "UserStatement", "claim");
        AssertQuota(claim.Error, new("claims", "profile", 1024, 1024), "review_annotation_capacity");
        var facets = await runtime.KnowledgeProcedureFacetsAsync(reference, "dev", [], [], [], "facets");
        AssertQuota(facets.Error, new("procedure_facets", "profile", 1024, 1024), "review_annotation_capacity");
        Assert.Equal(1, (await annotations.ReadAsync(profile, default)).Version);
    }

    /// <summary>A nearly full shared aggregate must use its own byte count for both publication tools.</summary>
    [Fact]
    public async Task SharedProcedureSizeIsMeasuredOnTheOwningProfile()
    {
        var config = Config();
        var store = new KnowledgeJournalStore(_path);
        var partition = LocalAgMemoryMcpRuntime.SharedProcedurePartition;
        var scope = new MemoryScope(config.Scope.TenantId, new ScopeId(partition));
        var owner = KnowledgeProfileIdentity.GetKnowledge(_path, config.Actor, scope, partition);
        var state = new KnowledgeState { Version = 1 };
        var text = new string('я', 1000);
        var aliases = Enumerable.Repeat(text, 12).ToArray();
        for (var i = 1; i <= 36; i++)
        {
            var item = new KnowledgeProcedure($"fixture{i}", 1, text, aliases, text, text, new('я', 3000), text, null, DateTimeOffset.UtcNow);
            state.Procedures.Add(item.Key, item);
            state.ProcedureHistory.Add(JsonSerializer.Serialize(new object[] { item.Key, item.Revision }), item);
        }
        var used = JsonSerializer.SerializeToUtf8Bytes(state).Length;
        state.Requests.Add("seed", new("seed", "hash", "fixture", "fixture1", 1, DateTimeOffset.UtcNow));
        Assert.True(await store.CompareExchangeAsync(owner, 0, state, default));

        await using var runtime = new LocalAgMemoryMcpRuntime(config);
        var publish = await runtime.SharedProcedurePublishAsync(text, aliases, "dev", text, "step", text, "pub", default);
        var chain = await runtime.SaveMcpChainAsync(text, aliases, "dev", text,
            [new("find", "memory_context", new() { ["query"] = "input.query" })],
            text, "chain", "shared", null, 0, default);
        var expected = new CapacityFailure("journal_state_bytes", "shared_procedure_profile", used, 8 * 1024 * 1024) { Library = "shared" };
        AssertQuota(publish.Error, expected, "reduce_payload_or_expand_profile_capacity");
        AssertQuota(chain.Error, expected, "reduce_payload_or_expand_profile_capacity");
        Assert.Equal(1, await store.CountRequestsAsync(owner, default));
    }

    /// <summary>Failing to create a profile never masquerades as pending or saved metadata.</summary>
    [Fact]
    public async Task ProfileLimitDoesNotDeferAnUnadmittedClassification()
    {
        var journal = new KnowledgeJournalStore(_path);
        for (var i = 0; i < 128; i++) await journal.MigrateAsync($"fixture{i}");
        await using var runtime = new LocalAgMemoryMcpRuntime(Config());
        var citation = await runtime.RememberAsync("Synthetic profile test.", "Outcome", .6, .8, null, true, default);
        var result = await runtime.KnowledgeMetadataAsync(citation.CitationRef!, "Knowledge", "dev", "new");
        AssertQuota(result.Error, new("knowledge_profiles", "knowledge_namespace", 128, 128), "review_profile_capacity");
        Assert.Equal("reference_unavailable", (await runtime.KnowledgeMetadataRetryAsync("new")).Error!.Code);
    }

    /// <summary>Exhausted recipient and history counters never expose note text or acquire a new receipt.</summary>
    [Fact]
    public async Task NoteRecipientsDeliveriesAndHistoryIdentifyTheirOwnCounters()
    {
        var config = Config();
        var scope = KnowledgeProfileIdentity.GetKnowledge(_path, config.Actor, config.Scope, "agmemory-temporary-notes");
        var store = KnowledgeAnnotationStore.ForTemporaryNotes(_path);
        var state = new KnowledgeAnnotationState { Version = 1, TemporaryNotes = new(), TemporaryNoteGeneration = Guid.NewGuid() };
        var now = DateTimeOffset.UtcNow;
        var recipients = new TemporaryNoteDelivery[32];
        var actor = new TemporaryNoteParticipant(config.Actor.Value, config.OriginClient, "chat0", "caller_reported", null);
        for (var i = 0; i < recipients.Length; i++)
            recipients[i] = new(actor with { ConversationId = $"chat{i}" }, now, now, int.MaxValue);
        var id = Guid.NewGuid().ToString("N");
        state.TemporaryNotes.Add("live", new(id, "hash", "title", "fixture", actor, now, now.AddHours(48), recipients));
        for (var i = 1; i < 256; i++)
            state.TemporaryNotes.Add($"expired{i}", new(Guid.NewGuid().ToString("N"), "", null, null, null,
                now.AddHours(-49), now.AddHours(-1), []));
        Assert.True(await store.CompareExchangeAsync("temporary-notes-v1:" + scope, 0, state, default));

        await using var runtime = new LocalAgMemoryMcpRuntime(config);
        var read = await runtime.TemporaryNoteReadAsync(id, "chat0", default);
        Assert.Null(read.Data);
        AssertQuota(read.Error, new("note_deliveries", "temporary_notes", int.MaxValue, int.MaxValue), "wait_for_note_expiry");
        var other = await runtime.TemporaryNoteReadAsync(id, "chat32", default);
        Assert.Null(other.Data);
        AssertQuota(other.Error, new("note_recipients", "temporary_notes", 32, 32), "wait_for_note_expiry");
        var create = await runtime.TemporaryNoteCreateAsync("Note", "fixture", "new", null, default);
        AssertQuota(create.Error, new("note_history", "temporary_notes", 256, 256), "wait_for_note_expiry");
        Assert.Equal(1, (await store.ReadAsync("temporary-notes-v1:" + scope, default)).Version);
    }

    private static async Task<string> CreateProcedureAsync(LocalAgMemoryMcpRuntime runtime)
    {
        var procedure = await runtime.KnowledgeProcedureAsync(null, 0, "procedure", [], "dev", "ready",
            "look", "verify", null, "new_procedure");
        Assert.Null(procedure.Error);
        return procedure.Data!.ProcedureRef;
    }

    private static void AssertQuota(AgentError? error, CapacityFailure expected, string action)
    {
        Assert.NotNull(error);
        Assert.Equal("capacity_exceeded", error.Code);
        Assert.False(error.Retryable);
        Assert.Equal(action, error.Action);
        Assert.Equal(expected, error.Capacity);
    }

    public void Dispose() { if (Directory.Exists(_path)) Directory.Delete(_path, true); }
}
