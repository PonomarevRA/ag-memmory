using AgMemory.Contracts;
using AgMemory.Storage.LanceDb;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgMemory.Hosting;

/// <summary>Both entry points host the same loop. Neither a tool call nor an HTTP request owns its lifetime.</summary>
internal static class KnowledgeMaintenanceRegistration
{
    /// <summary>Bind exactly the authority used by the host. Disabled maintenance starts no timer.</summary>
    internal static void AddKnowledgeMaintenance(this IServiceCollection services, string path, ActorId actor,
        MemoryScope scope, string? team)
    {
        var store = new KnowledgeJournalStore(path);
        if (!store.AutomaticMaintenance) return;
        services.AddHostedService(provider => new KnowledgeMaintenanceWorker(store,
            () => KnowledgeProfileIdentity.GetExistingKnowledge(path, actor, scope, team),
            provider.GetRequiredService<ILogger<KnowledgeMaintenanceWorker>>()));
    }
}

/// <summary>Run one bounded batch at a time. The storage lease and persisted deadline cover all processes.</summary>
internal sealed class KnowledgeMaintenanceWorker(KnowledgeJournalStore store, Func<string?> owner,
    ILogger<KnowledgeMaintenanceWorker> logger) : BackgroundService
{
    /// <summary>Revisit busy journals promptly, but leave failed or absent stores alone for a minute.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = TimeSpan.FromMinutes(1);
            try
            {
                if (store.AutomaticMaintenance && owner() is { } profile)
                    delay = store.TryRunScheduledMaintenance(profile, stoppingToken) ?? TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Optional maintenance must not stop the host or leak a profile, payload or path into the log.
                logger.LogWarning("Knowledge maintenance postponed after {ErrorType}", error.GetType().Name);
            }
            await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
        }
    }
}
