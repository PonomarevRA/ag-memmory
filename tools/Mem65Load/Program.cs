using System.Runtime.InteropServices;
using System.Text.Json;
using Mem65Load;

// Bounded settings keep sampled sources disjoint even for the smallest fixture.
if (args.Length is < 2 or > 3 || !int.TryParse(args[0], out int rows) ||
    rows is not (1024 or 10000 or 100000) || !int.TryParse(args[1], out int samples) ||
    samples is < 100 or > 250 || (args.Length == 3 && args[2] is not ("reverse" or "paired")))
    throw new ArgumentException("Expected 1024|10000|100000 samples(100..250) [reverse|paired].");
var corpus = new Corpus(rows, DateTimeOffset.UtcNow);
var reports = new List<object>();
#if BASELINE
if (rows != 1024 || args.Length != 2) throw new ArgumentException("Legacy service requires 1024 rows and one mode.");
bool[] modes = [false];
const string build = "legacy";
#else
const string build = "indexed";
bool[] modes = args.Length == 3 ? [true, false] : [false, true];
if (args.Length == 3 && args[2] == "paired")
{
    modes = [];
    reports.Add(await Paired.RunAsync(corpus, samples));
}
#endif
foreach (bool automatic in modes)
{
    var directory = Directory.CreateTempSubdirectory("agmemory-mem65-");
    try
    {
        var workload = new Workload(directory.FullName, corpus, samples, automatic);
        reports.Add(await workload.RunAsync());
    }
    finally { directory.Delete(recursive: true); }
}
var result = new
{
    build, rows, samples, corpus.Now, runtime = RuntimeInformation.FrameworkDescription,
    storageModule = typeof(AgMemory.Storage.LanceDb.KnowledgeJournalStore).Module.ModuleVersionId,
    coreModule = typeof(AgMemory.Core.KnowledgeService).Module.ModuleVersionId,
    architecture = RuntimeInformation.ProcessArchitecture.ToString(), reports
};
Console.WriteLine(JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
