using System.Text.Json;
using AgMemory.Storage.LanceDb;

namespace AgMemory.McpServer;

/// <summary>Operator-only commands shipped with the standalone MCP binary. No migration operation is exposed as an agent tool.</summary>
public static class KnowledgeMaintenanceCommand
{
    public static bool IsCommand(string[] args) => args.Length > 0 && args[0].StartsWith("--knowledge-", StringComparison.Ordinal);

    /// <summary>Uses exact configured authority; rollback is rejected after journal mutations and errors disclose no private paths.</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 1 || args[0] is not ("--knowledge-migrate" or "--knowledge-rollback-before-writes" or "--knowledge-status"))
        {
            Console.Error.WriteLine("Use --knowledge-migrate, --knowledge-rollback-before-writes or --knowledge-status with the configured MCP environment.");
            return 2;
        }
        try
        {
            var configuration = LocalAgMemoryMcpConfiguration.FromEnvironment();
            var profile = KnowledgeProfileIdentity.GetKnowledge(configuration.StoragePath, configuration.Actor,
                configuration.Scope, configuration.KnowledgeTeamId);
            var journal = new KnowledgeJournalStore(configuration.StoragePath);
            if (args[0] == "--knowledge-migrate") await journal.MigrateAsync(profile);
            else if (args[0] == "--knowledge-rollback-before-writes")
            {
                await journal.RollbackBeforeWritesAsync(profile);
                Console.WriteLine("Legacy generation restored; use the previous release to keep writing that format.");
                return 0;
            }
            var status = await journal.ReadStatusAsync(profile);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Schema = "knowledge-journal/v2",
                Status = status is null ? "migration_pending" : "active",
                Version = status?.Version,
                ProfileReceipts = status?.ProfileReceipts,
                NamespaceReceipts = status?.NamespaceReceipts,
                MaximumNamespaceReceipts = journal.MaximumRequests,
                MaximumDatabaseBytes = KnowledgeJournalStore.MaximumDatabaseBytes,
                ByteLimitScope = "SQLite database only; rollback journal and preserved v1 files are separate"
            }));
            return 0;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or Microsoft.Data.Sqlite.SqliteException)
        {
            Console.Error.WriteLine("knowledge_maintenance_failed: check configured authority, migration/fence state, capacity and rollback-before-writes precondition.");
            return 1;
        }
    }
}
