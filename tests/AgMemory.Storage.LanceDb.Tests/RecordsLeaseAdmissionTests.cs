using Xunit;

namespace AgMemory.Storage.LanceDb.Tests;

/// <summary>Tests records admission and cancellation through the public transaction entry point.</summary>
public sealed class RecordsLeaseAdmissionTests : IDisposable
{
    private const string RecordsLease = ".agmemory-store.lock";
    private const string AdmissionLease = ".agmemory-catalog-records-admission.lock";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
    private readonly string _path = Path.Combine(OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath(),
        "agmemory-records-admission-" + Guid.NewGuid().ToString("N"));

    /// <summary>A writer waiting behind the legacy kernel lock owns admission and releases it when cancelled.</summary>
    [Fact]
    public async Task CancellationBehindLegacyHolderReleasesAdmission()
    {
        Directory.CreateDirectory(_path);
        await using var store = new LanceDbMemoryStore(new(_path));
        using (var legacyHolder = HoldLease(RecordsLease))
        {
            using var cancellation = new CancellationTokenSource();
            var pending = store.BeginTransactionAsync(cancellation.Token);
            try
            {
                // The uncontended admission open is synchronous. The wait is now blocked by the legacy kernel handle.
                Assert.False(pending.IsCompleted);
                Assert.ThrowsAny<IOException>(() =>
                {
                    using var contender = HoldLease(AdmissionLease);
                });
            }
            finally { cancellation.Cancel(); }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Deadline));

            // The legacy holder remains live while the successor proves the cancelled writer released admission.
            using var successor = HoldLease(AdmissionLease);
        }

        using var deadline = new CancellationTokenSource(Deadline);
        await using var next = await store.BeginTransactionAsync(deadline.Token);
    }

    /// <summary>A caller waiting for admission has not acquired the canonical file and leaves the local queue usable on cancellation.</summary>
    [Fact]
    public async Task CancellationBehindAdmissionHolderLeavesCanonicalLeaseFree()
    {
        Directory.CreateDirectory(_path);
        await using var store = new LanceDbMemoryStore(new(_path));
        using (var holder = HoldLease(AdmissionLease))
        {
            using var cancellation = new CancellationTokenSource();
            var pending = store.BeginTransactionAsync(cancellation.Token);
            try
            {
                Assert.False(pending.IsCompleted);
                using var legacyHolder = HoldLease(RecordsLease);
            }
            finally { cancellation.Cancel(); }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Deadline));
        }

        using var deadline = new CancellationTokenSource(Deadline);
        await using var next = await store.BeginTransactionAsync(deadline.Token);
    }

    /// <summary>The active writer still excludes legacy contenders and leaves admission available for a successor.</summary>
    [Fact]
    public async Task ActiveTransactionHoldsCanonicalLeaseAndReleasesAdmission()
    {
        Directory.CreateDirectory(_path);
        await using var store = new LanceDbMemoryStore(new(_path));
        using var deadline = new CancellationTokenSource(Deadline);
        await using var active = await store.BeginTransactionAsync(deadline.Token);
        using var successor = HoldLease(AdmissionLease);
        Assert.ThrowsAny<IOException>(() =>
        {
            using var legacyHolder = HoldLease(RecordsLease);
        });
    }

    /// <summary>Uses the same exclusive handle mode as a real owner without entering the store's in-process queue.</summary>
    private FileStream HoldLease(string name) =>
        new(Path.Combine(_path, name), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    /// <summary>Removes the isolated fixture after all handles are disposed.</summary>
    public void Dispose()
    {
        if (Directory.Exists(_path)) Directory.Delete(_path, recursive: true);
    }
}
