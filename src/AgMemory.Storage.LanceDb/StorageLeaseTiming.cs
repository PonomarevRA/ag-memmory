namespace AgMemory.Storage.LanceDb;

/// <summary>Opt-in stderr samples for local measurement. Only allowlisted gate categories leave storage.</summary>
internal static class StorageLeaseTiming
{
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("AGMEMORY_LEASE_TIMINGS") == "1";

    /// <summary>Maps private lease names to low-cardinality categories and disables tracing by default.</summary>
    public static string? Gate(string leaseName)
    {
        if (!Enabled) return null;
        return leaseName switch
        {
            StorageLeaseGate.RecordsLeaseName => "records",
            ".working.lock" => "working",
            ".knowledge.lock" => "knowledge",
            ".agmemory-audit.lock" => "audit",
            ".annotations.lock" => "annotation",
            _ when leaseName.StartsWith(".agmemory-catalog-", StringComparison.Ordinal) => "catalog",
            _ => "other"
        };
    }

    /// <summary>Writes one completed acquisition after releasing the kernel and local queues.</summary>
    public static void Record(string gate, double waitMs, double holdMs)
    {
        try
        {
            Console.Error.WriteLine(FormattableString.Invariant(
                $"AGMEMORY_LEASE_TIMING {{\"Gate\":\"{gate}\",\"WaitMs\":{waitMs:F6},\"HoldMs\":{holdMs:F6}}}"));
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }
}
