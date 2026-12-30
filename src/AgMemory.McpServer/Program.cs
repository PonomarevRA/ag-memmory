using AgMemory.McpServer;
using AgMemory.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

if (KnowledgeMaintenanceCommand.IsCommand(args))
{
    Environment.ExitCode = await KnowledgeMaintenanceCommand.RunAsync(args);
    return;
}

var builder = Host.CreateApplicationBuilder(args);
// MCP uses stdout as a protocol channel. Diagnostics must never corrupt that stream.
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
var configuration = LocalAgMemoryMcpConfiguration.FromEnvironment();
builder.Services.AddSingleton(new LocalAgMemoryMcpRuntime(configuration));
builder.Services.AddKnowledgeMaintenance(configuration.StoragePath, configuration.Actor,
    configuration.Scope, configuration.KnowledgeTeamId);
builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithTools<AgMemoryTools>()
    .WithTools<AgentMemoryTools>()
    .WithTools<AgentSkillTools>()
    .WithTools<KnowledgeMemoryTools>()
    .WithTools<ClaimMemoryTools>()
    .WithTools<McpChainMemoryTools>()
    .WithTools<SharedProcedureMemoryTools>()
    .WithTools<TemporaryNoteMemoryTools>();

await builder.Build().RunAsync();
